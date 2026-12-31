using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Flows;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeExecutionMaterialResolver
{
    internal async Task<RuntimeGraphAdmission?> PlanDeferredGraphAsync(FlowRun run, CancellationToken ct)
    {
        if (run.DefinitionSnapshot.Graph is not { } graph || resources is null
            || !graph.Steps.Any(step => step is AgentFlowStepDefinition or ToolFlowStepDefinition))
            return null;

        var operating = run.Scope with { Delegation = run.VerifiedOrigin?.Delegation };
        var revisions = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var agentTools = new Dictionary<string, IReadOnlyList<RuntimeToolReference>>(StringComparer.Ordinal);
        var agents = new Dictionary<string, ResolvedRuntimeAgent>(StringComparer.Ordinal);
        var pins = new List<RuntimeGraphToolPin>();
        string? requiresDispatch = null;
        string? missing = null;
        try
        {
            await flowScopes.ValidateAsync(operating, ct);
            using var scope = flowScopes.Enter(operating);
            foreach (var (participant, target) in ExecutionAgentReferences(run.DefinitionSnapshot))
            {
                var binding = run.RuntimeBindings.SingleOrDefault(value => value.ParticipantId == participant);
                var resolved = binding is null ? await ResolveAgentAsync(target, ct)
                    : await ResolveAgentAsync(AgentReference(binding), ct);
                await ValidateAgentUseAsync(resolved, operating.AccessScopeRef, ct);
                agents.Add(participant, resolved);
                revisions.Add(participant, resolved.RevisionUid);
                agentTools[participant] = await ResolveDeferredToolsAsync(resolved, ct);
                if (agentTools[participant].Count > 0)
                    requiresDispatch ??= participant;
            }
            foreach (var step in graph.Steps.OfType<ToolFlowStepDefinition>())
            {
                if (await GraphToolPinAsync(run, step, ct) is not { } pin)
                {
                    missing ??= step.Name;
                    continue;
                }
                pins.Add(pin);
                if (pin.Policy.Deferred) requiresDispatch ??= step.Name;
            }
        }
        catch (Exception e) when (e is RuntimeExecutionMaterialException or FlowValidationException
            or AgentDefinitionValidationException or RuntimeRunValidationException)
        {
            // The worker material resolver reports the original admission error on the Run.
            return null;
        }
        if (requiresDispatch is null) return null;
        var unsupported = UnsupportedGraphStep(graph) ?? missing;
        if (run.TransientPayloads || run.SecretInputs.Count != 0 || run.RuntimeState is not null
            || run.ArtifactProcessing is not null || run.ToolInvocationOwner is not null)
            unsupported ??= requiresDispatch;
        var publications = new Dictionary<string, IReadOnlyList<RuntimeGraphAgentToolPin>>(StringComparer.Ordinal);
        using var admission = flowScopes.Enter(operating);
        foreach (var (participant, agent) in agents)
        {
            // Pin Immediate siblings too. A Tool revision alone does not pin its provider.
            var offers = new List<RuntimeGraphAgentToolPin>();
            foreach (var reference in agent.Definition.ToolReferences.DistinctBy(value => value.Uid))
            {
                var tool = await resources.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(reference.ScopeRef,
                    reference.Namespace, ToolResourceKinds.Tool, ToolResourceIdentity.ParseCatalogId(reference.Id).Name), ct);
                if (tool?.Value is not { Definition.Provider: { } source } exact || exact.Uid != reference.Uid
                    || exact.Generation != reference.Generation) break;
                var ns = source.Namespace ?? exact.Namespace;
                var provider = source.ScopeRef is { } scope
                    ? await resources.GetExactAsync<ToolProviderResource>(
                        ScopedResourceAddress.Create(scope, ns, ToolResourceKinds.ToolProvider, source.Name), ct)
                    : await resources.GetAsync<ToolProviderResource>(new ResourceKey(ToolResourceKinds.ToolProvider, source.Name, ns), ct);
                if (provider?.Value.ScopeRef is not { } providerScope) break;
                offers.Add(new(exact.Uid, exact.Generation, providerScope, provider.Value.Uid, provider.Value.Generation));
            }
            if (offers.Count != agent.Definition.ToolReferences.DistinctBy(value => value.Uid).Count())
                unsupported ??= participant;
            publications.Add(participant, offers);
        }
        return new(revisions, pins, unsupported)
        {
            AgentTools = agentTools,
            AgentPublications = publications,
            OutputCorrectionSteps = GraphOutputCorrectionSteps(graph)
        };
    }

    private static string[] GraphOutputCorrectionSteps(FlowGraphDefinition graph) => graph.Steps
        .OfType<AgentFlowStepDefinition>()
        .Where(step => step.Constraints is [FlowOutputContractConstraint])
        .Select(step => step.Name)
        .ToArray();

    internal static string? UnsupportedGraphStep(FlowGraphDefinition graph) =>
        graph.Steps.FirstOrDefault(step => step.ArtifactOutput is not null
            || step is not (InputFlowStepDefinition or OutputFlowStepDefinition or TransformFlowStepDefinition
                or ConditionFlowStepDefinition or AgentFlowStepDefinition or ToolFlowStepDefinition)
            || step is AgentFlowStepDefinition agent && (agent.Constraints is { Count: > 0 } and not [FlowOutputContractConstraint]
                || agent.Agent.ResourceId.StartsWith("${", StringComparison.Ordinal))
            || step is ToolFlowStepDefinition tool && tool.Tool.ResourceId.StartsWith("${", StringComparison.Ordinal))?.Name;

    private async Task<RuntimeGraphToolPin?> GraphToolPinAsync(FlowRun run, ToolFlowStepDefinition step, CancellationToken ct)
    {
        var reference = step.Tool;
        var scope = reference.ScopeRef ?? run.DefinitionScopeRef ?? run.ExecutionScopeRef;
        var ns = reference.ResolveNamespace(run.FlowId.Namespace);
        StoredResource<ToolResource>? stored;
        using (ManagedFlowToolExecutor.ExactResolutionScope(scope, run.Scope, graphRequestScopes))
            stored = await resources!.GetExactAsync<ToolResource>(
                ScopedResourceAddress.Create(scope, ns, ToolResourceKinds.Tool, reference.ResourceId), ct);
        if (stored?.Value is not { } tool || tool.Definition.Provider is not { } provider) return null;
        using var providerScope = ManagedFlowToolExecutor.ExactResolutionScope(provider.ScopeRef ?? scope, run.Scope, graphRequestScopes);
        var source = await resources.GetExactAsync<ToolProviderResource>(
            ScopedResourceAddress.Create(provider.ScopeRef ?? scope, provider.Namespace ?? ns, ToolResourceKinds.ToolProvider, provider.Name), ct);
        if (source is null) return null;
        var policy = tool.Definition.Execution;
        return new(step.Name, tool.Metadata.Name, tool.Uid, tool.Generation, source.Value.Uid, source.Value.Generation,
            new(policy.Mode == ToolExecutionMode.Deferred, policy.AttemptTimeout, policy.TotalTimeout), tool.Definition.RequiresApproval);
    }

    private async Task ValidateGraphAsync(RuntimeWorkerAssignment assignment, FlowRun run,
        IReadOnlyList<RuntimeExecutionAgentMaterial> participants, CancellationToken ct)
    {
        if (assignment.GraphAdmission is not { UnsupportedStep: null } plan || run.Id != assignment.TargetRunId
            || run.DefinitionSnapshot.Graph is not { } graph || UnsupportedGraphStep(graph) is not null
            || run.TransientPayloads || run.SecretInputs.Count != 0 || deferredPayloads is null)
            throw new RuntimeExecutionMaterialException("deferred_flow_execution_unsupported",
                "The graph cannot suspend for a Tool at the selected step.");
        var outputSteps = GraphOutputCorrectionSteps(graph);
        if (!outputSteps.SequenceEqual(plan.OutputCorrectionSteps, StringComparer.Ordinal)
            || (outputSteps.Length != 0) != RuntimeExecutionMaterialVersions.SupportsOutputCorrection(assignment.ExecutionMaterialVersion))
            throw InvalidSelection();
        if (participants.Count != plan.AgentRevisions.Count || participants.Any(agent =>
            !plan.AgentRevisions.TryGetValue(agent.ParticipantId, out var revision) || revision != agent.RevisionUid))
            throw InvalidSelection();
        foreach (var agent in participants)
        {
            if (!plan.AgentTools.TryGetValue(agent.ParticipantId, out var pins)) throw InvalidSelection();
            var ids = ResolvePinnedToolIds(agent, pins);
            if (agent.Tools.Any(tool => tool.Execution?.Deferred == true && !ids.Contains(tool.Id, StringComparer.Ordinal)))
                throw InvalidSelection();
        }
        foreach (var step in graph.Steps.OfType<ToolFlowStepDefinition>())
            if (await GraphToolPinAsync(run, step, ct) is not { } pin || !plan.Tools.Contains(pin))
                throw InvalidSelection();
        await ValidateWorkflowToolPublicationsAsync(participants, ct);
    }
}
