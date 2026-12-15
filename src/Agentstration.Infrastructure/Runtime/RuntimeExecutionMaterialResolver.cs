using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Microsoft.Extensions.Options;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeExecutionMaterialResolver(
    IRuntimeRunStore runtimeRuns,
    IFlowRepository flowRuns,
    IRuntimeRunExecutionScope runtimeScopes,
    IFlowRunExecutionScope flowScopes,
    IRuntimeAgentResolver agents,
    AgentManagementService agentManagement,
    IToolCatalog tools,
    IOptions<FlowRunExecutionOptions> flowOptions,
    Agentstration.DataSources.DataSourceDatasetAcquisitionService? datasetAcquisitions = null,
    IEnumerable<IRuntimeAgentPresentationEnricher>? presentationEnrichers = null,
    IRuntimeDeferredPayloadProtector? deferredPayloads = null,
    IResourceStore? resources = null, IRuntimeKnowledgeAdmission? knowledge = null) : IRuntimeExecutionMaterialResolver
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private async Task ValidateDatasetAsync(FlowRun run, CancellationToken cancellationToken)
    {
        if (run.DefinitionSnapshot.Metadata.GetValueOrDefault(FlowMetadataKeys.Contract)
            != Agentstration.DataSources.DataSourceDatasetCompositionService.FlowContract) return;
        if (datasetAcquisitions is null)
            throw new RuntimeExecutionMaterialException("operation_adapter_unavailable", "Dataset execution is unavailable.");
        try { await datasetAcquisitions.ValidateInvocationAsync(run.Id, run.Input, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { throw new RuntimeExecutionMaterialException("operation_acquisition_refused", "The accepted operation acquisition is no longer authorized or available."); }
    }

    public async Task<RuntimeExecutionMaterial> ResolveAsync(
        RuntimeWorkerAssignment assignment,
        CancellationToken cancellationToken) => assignment.TargetKind switch
        {
            RuntimeAssignmentTargetKind.RuntimeRun => await ResolveRuntimeRunAsync(assignment, cancellationToken),
            RuntimeAssignmentTargetKind.FlowRun => await ResolveFlowRunAsync(assignment, assignment.TargetRunId, cancellationToken),
            _ => throw new RuntimeExecutionMaterialException("execution_target_unsupported", "The assignment target is unsupported.")
        };

    public async Task<RuntimeFlowStepMaterial> ResolveStepAsync(
        RuntimeWorkerAssignment assignment,
        string flowRunId,
        string flowVersion,
        string flowDefinitionHash,
        string stepDefinitionId,
        CancellationToken cancellationToken)
    {
        if (assignment.TargetKind != RuntimeAssignmentTargetKind.FlowRun)
            throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The Flow Run does not belong to this assignment.");
        var stored = await flowRuns.GetRunExactAsync(assignment.ExecutionScopeRef, flowRunId, cancellationToken)
            ?? throw new RuntimeExecutionMaterialException("execution_run_not_found", "The assigned Flow Run was not found.");
        var run = stored.Value;
        if (assignment.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.V1
            && run.DefinitionSnapshot.Graph?.Steps.Any(step => step is ForeachFlowStepDefinition
                || step is ForeachArtifactsFlowStepDefinition { MaximumConcurrency: > 1 }) == true)
            throw new RuntimeExecutionMaterialException("execution_material_version_unsupported",
                "This process requires execution material 1.1. Start a new run with an updated Runtime Worker.");
        if (run.TransientPayloads && !run.TransientPayloadsAvailable)
            throw new RuntimeExecutionMaterialException("direct_content_unavailable", "The ephemeral execution payload is no longer available.");
        if (run.TransientPayloads && run.DefinitionSnapshot.Graph?.Steps.Any(step => step.ArtifactOutput is not null) == true)
            throw new RuntimeExecutionMaterialException("direct_intermediate_storage_refused", "Direct content cannot be captured into an intermediate Artifact.");
        if (!BelongsToAssignment(assignment, run))
            throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The Flow Run does not belong to this root assignment.");
        var operating = run.Scope with { Delegation = run.VerifiedOrigin?.Delegation };
        await flowScopes.ValidateAsync(operating, cancellationToken);
        using var scope = flowScopes.Enter(operating);
        await ValidateDatasetAsync(run, cancellationToken);
        if (!string.Equals(run.FlowVersion, flowVersion, StringComparison.Ordinal)
            || !string.Equals(DefinitionHash(run), flowDefinitionHash, StringComparison.Ordinal))
            throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The step does not reference the pinned Flow version and hash.");
        var steps = ExecutionSteps(run.DefinitionSnapshot);
        var position = -1;
        for (var index = 0; index < steps.Count; index++)
        {
            if (string.Equals(steps[index].Name, stepDefinitionId, StringComparison.Ordinal))
            {
                position = index;
                break;
            }
        }
        if (position < 0)
            throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The StepDefinitionId is not present in the pinned Flow definition.");
        var step = steps[position];
        return new RuntimeFlowStepMaterial(run.Id, run.FlowVersion, DefinitionHash(run), stepDefinitionId,
            step.DisplayName, step.Type, position);
    }

    private async Task<RuntimeExecutionMaterial> ResolveRuntimeRunAsync(
        RuntimeWorkerAssignment assignment,
        CancellationToken cancellationToken)
    {
        var stored = await runtimeRuns.GetExactAsync(assignment.ExecutionScopeRef, assignment.TargetRunId, cancellationToken)
            ?? throw new RuntimeExecutionMaterialException("execution_run_not_found", "The assigned Runtime Run was not found.");
        var origin = stored.Value.Properties.VerifiedOrigin;
        if (origin is not { IsValid: true } || AwpRunIdentityProof.Runtime(stored.Value) != assignment.ExecutionMaterialDigest)
            throw new RuntimeExecutionMaterialException("execution_origin_mismatch", "The protected execution origin differs from the assignment.");
        var operating = stored.Value.Scope with { Delegation = origin?.Delegation };
        await runtimeScopes.ValidateAsync(operating, cancellationToken);
        using var scope = runtimeScopes.Enter(operating);
        var agent = await ResolveAgentAsync("agent", stored.Value.Properties.Agent, cancellationToken);
        if (knowledge is not null)
            agent = await knowledge.ResolveAsync(assignment, stored.Value.Id, operating.AccessScopeRef, agent, origin, cancellationToken);
        var directOutput = FlowDataContracts.AgentOutput(null, agent.ParticipantId, assignment.TargetRunId,
            $"agent:{agent.AgentNamespace}/{agent.AgentName}@{agent.Generation}/output", agent.OutputSchema, agent.OutputContract, null, agent.InputSchema);
        agent = agent with { Instructions = FlowDataContracts.AgentInstructions(agent.Instructions, agent.InputSchema, directOutput, null) };
        var material = new RuntimeDirectAgentExecutionMaterial(
            assignment.ExecutionMaterialId,
            assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest,
            assignment.WorkspaceId,
            stored.Value.Scope.TenantId,
            stored.Value.Scope.PrincipalId,
            assignment.TargetRunId,
            stored.Value.Properties.Input,
            stored.Value.Properties.Execution,
            agent)
        {
            ScopeRef = stored.Value.ExecutionScopeRef,
            VerifiedOrigin = origin,
            RunDeadline = assignment.RunDeadline ?? stored.Value.Status.CreatedAt.AddSeconds(stored.Value.Properties.Execution.TimeoutSeconds),
            LogicalScopeRef = stored.Value.Scope.LogicalScopeRef
        };
        if (assignment.ExecutionMaterialVersion == RuntimeDeferredToolProtocol.MaterialVersion)
            return ResolveDeferredTools(assignment, material, stored.Value.Properties.DeferredTools);
        if (agent.Tools.Any(tool => tool.Execution?.Deferred == true))
            throw new RuntimeExecutionMaterialException("deferred_tool_unavailable",
                "The assigned worker material does not support a published deferred Tool.");
        return material;
    }

    public async Task<RuntimeRootFlowExecutionMaterial> ResolveFlowRunAsync(
        RuntimeWorkerAssignment assignment,
        string flowRunId,
        CancellationToken cancellationToken)
    {
        if (assignment.TargetKind != RuntimeAssignmentTargetKind.FlowRun)
            throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "Only a Flow assignment can resolve Flow material.");
        var stored = await flowRuns.GetRunExactAsync(assignment.ExecutionScopeRef, flowRunId, cancellationToken)
            ?? throw new RuntimeExecutionMaterialException("execution_run_not_found", "The assigned Flow Run was not found.");
        var run = stored.Value;
        if (assignment.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.V1
            && run.DefinitionSnapshot.Graph?.Steps.Any(step => step is ForeachFlowStepDefinition
                || step is ForeachArtifactsFlowStepDefinition { MaximumConcurrency: > 1 }) == true)
            throw new RuntimeExecutionMaterialException("execution_material_version_unsupported",
                "This process requires execution material 1.1. Start a new run with an updated Runtime Worker.");
        if (run.TransientPayloads && !run.TransientPayloadsAvailable)
            throw new RuntimeExecutionMaterialException("direct_content_unavailable", "The ephemeral execution payload is no longer available.");
        if (run.TransientPayloads && run.DefinitionSnapshot.Graph?.Steps.Any(step => step.ArtifactOutput is not null) == true)
            throw new RuntimeExecutionMaterialException("direct_intermediate_storage_refused", "Direct content cannot be captured into an intermediate Artifact.");
        if (!BelongsToAssignment(assignment, run))
            throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The Flow Run does not belong to this root assignment.");
        var root = run.Id == assignment.TargetRunId ? run : (await flowRuns.GetRunExactAsync(
            assignment.ExecutionScopeRef, assignment.TargetRunId, cancellationToken))?.Value;
        if (run.VerifiedOrigin is not { IsValid: true } origin || root?.VerifiedOrigin is not { IsValid: true } admitted
            || admitted.Identity != origin.Identity || admitted.Occurrence != origin.Occurrence
            || AwpRunIdentityProof.Flow(root) != assignment.ExecutionMaterialDigest)
            throw new RuntimeExecutionMaterialException("execution_origin_mismatch", "The protected execution origin differs from its root assignment.");
        var operating = run.Scope with { Delegation = run.VerifiedOrigin?.Delegation };
        await flowScopes.ValidateAsync(operating, cancellationToken);
        using var scope = flowScopes.Enter(operating);
        await ValidateDatasetAsync(run, cancellationToken);
        if (!string.Equals(run.FlowVersion, run.DefinitionSnapshot.Version, StringComparison.Ordinal)
            || run.DefinitionHash is not null
            && !string.Equals(run.DefinitionHash, run.DefinitionSnapshot.DefinitionHash, StringComparison.Ordinal)
            || run.DefinitionScopeRef is { } definitionScopeRef
            && definitionScopeRef != run.DefinitionSnapshot.ScopeRef)
            throw new RuntimeExecutionMaterialException("execution_material_drift", "The Flow Run snapshot no longer matches its immutable version and hash pins.");

        var deferredWorkflow = assignment.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DeferredSequentialFlow;
        if (deferredWorkflow && (run.Id != assignment.TargetRunId || run.DefinitionSnapshot.Graph is not null
            || run.DefinitionSnapshot.Definition is not OrchestrationFlowDefinition { Pattern: SequentialOrchestrationPattern { IncludeFullHistory: false } }
            || run.RuntimeState is not null || run.TransientPayloads || run.SecretInputs.Count > 0 || run.ArtifactProcessing is not null
            || deferredPayloads is null))
            throw new RuntimeExecutionMaterialException("deferred_workflow_shape_unsupported",
                "Durable Tool batches support a standalone sequential workflow passing the previous participant output.");

        var references = ExecutionAgentReferences(run.DefinitionSnapshot);
        if (deferredWorkflow && references.Any(reference => reference.Target is not { ScopeRef: not null, ResourceUid: not null, RevisionUid: not null, DefinitionHash: not null, Version: not null }))
            throw new RuntimeExecutionMaterialException("deferred_workflow_pins_required", "Deferred workflow participants require exact published Agent revisions.");
        var resolvedAgents = new List<RuntimeExecutionAgentMaterial>(references.Count);
        foreach (var reference in references)
        {
            var binding = run.RuntimeBindings.SingleOrDefault(value =>
                string.Equals(value.ParticipantId, reference.ParticipantId, StringComparison.Ordinal));
            var material = binding is null
                ? await ResolveAgentAsync(reference.ParticipantId, reference.Target, cancellationToken)
                : await ResolveAgentAsync(reference.ParticipantId,
                    new RuntimeAgentReference(binding.AgentResourceId, binding.AgentGeneration)
                    {
                        Namespace = binding.AgentNamespace,
                        ScopeRef = binding.AgentScopeRef,
                        ResourceUid = binding.AgentUid,
                        RevisionUid = binding.RevisionUid,
                        DefinitionHash = binding.DefinitionHash
                    },
                    cancellationToken);
            if (binding is not null && (!string.Equals(material.RevisionId, binding.RevisionId, StringComparison.Ordinal)
                || binding.AgentUid != Guid.Empty && material.AgentId != binding.AgentUid
                || binding.RevisionUid != Guid.Empty && material.RevisionUid != binding.RevisionUid
                || binding.DefinitionHash is not null && !string.Equals(material.DefinitionHash, binding.DefinitionHash, StringComparison.Ordinal)))
                throw new RuntimeExecutionMaterialException("execution_material_drift", $"Participant '{binding.ParticipantId}' no longer resolves to its pinned revision.");
            if (run.ArtifactProcessing is { ContentAccess: true })
            {
                var scopedTools = RuntimeArtifactProcessingTools.Create();
                if (material.Tools.Any(tool => scopedTools.Any(scoped => scoped.Id == tool.Id || scoped.Name == tool.Name)))
                    throw new RuntimeExecutionMaterialException("artifact_processing_tool_collision", "An Agent Tool conflicts with an execution-bound content Tool.");
                material = material with { Tools = [.. material.Tools, .. scopedTools] };
            }
            if (knowledge is not null)
                material = await knowledge.ResolveAsync(assignment, run.Id, operating.AccessScopeRef, material, run.VerifiedOrigin, cancellationToken);
            ResolvedDataContract? responseContract = null;
            try
            {
                responseContract = FlowDataContracts.AgentOutput(run.DefinitionSnapshot.Graph, reference.ParticipantId, run.Id,
                $"agent:{material.AgentNamespace}/{material.AgentName}@{material.Generation}/output", material.OutputSchema, material.OutputContract, run.ContractContext, material.InputSchema);
            }
            catch (DataContractException exception) when (exception.Code == "data_contract_unresolved")
            { /* Resolve/fail at the selected Agent step, not while loading inactive branches. */ }
            material = material with { Instructions = FlowDataContracts.AgentInstructions(material.Instructions, material.InputSchema, responseContract, run.ContractContext) };
            resolvedAgents.Add(material);
        }

        if (deferredWorkflow && (resolvedAgents.Any(agent => agent.Tools.Any(tool => tool.RequiresApproval))
            || !resolvedAgents.Any(agent => agent.Tools.Any(tool => tool.Execution?.Deferred == true))))
            throw new RuntimeExecutionMaterialException("deferred_workflow_tools_unsupported",
                "A deferred sequential workflow requires a deferred Tool and does not accept external approval or input.");
        if (deferredWorkflow) await ValidateWorkflowToolPublicationsAsync(resolvedAgents, cancellationToken);
        else if (resolvedAgents.Any(agent => agent.Tools.Any(tool => tool.Execution?.Deferred == true)))
            throw new RuntimeExecutionMaterialException("deferred_flow_execution_unsupported",
                "The assigned Flow includes an Agent with a deferred Tool. Use a supported durable sequential orchestration.");
        RuntimeFlowResumeMaterial? resume = null;
        if (run.RuntimeState is not null)
        {
            var answered = (await flowRuns.ListInputRequestsExactAsync(run.ExecutionScopeRef, run.Id,
                InputRequestStatus.Answered, cancellationToken)).LastOrDefault();
            if (answered?.Value.Response is { } response)
                resume = new(run.RuntimeState.RuntimeType, run.RuntimeState.StateId,
                    answered.Value.Id, answered.Value.RuntimeRequestId, answered.Value.Prompt,
                    answered.Value.Type.ToString(), answered.Value.Options, answered.Value.Source,
                    response.Value.Clone(), response.ReceivedAt, response.PrincipalId);
        }

        return new RuntimeRootFlowExecutionMaterial(
            string.Equals(run.Id, assignment.TargetRunId, StringComparison.Ordinal)
                ? assignment.ExecutionMaterialId : $"{assignment.ExecutionMaterialId}:child:{run.Id}",
            assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest,
            assignment.WorkspaceId,
            run.Scope.TenantId,
            run.Scope.PrincipalId,
            run.Id,
            run.FlowId.Value,
            run.FlowId.Namespace.ToString(),
            run.FlowVersion,
            DefinitionHash(run),
            run.Input.Clone(),
            JsonSerializer.SerializeToElement(run.DefinitionSnapshot, JsonOptions),
            resolvedAgents,
            resume,
            run.RootFlowRunId ?? run.Id,
            run.ParentFlowRunId,
            run.CorrelationId,
            flowOptions.Value.OrchestrationTimeout)
        {
            ScopeRef = run.ExecutionScopeRef,
            VerifiedOrigin = run.VerifiedOrigin,
            LogicalScopeRef = run.Scope.LogicalScopeRef,
            CompletedGraphSteps = assignment.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DurableGraph
                ? JsonSerializer.SerializeToElement(run.Steps.Where(step => step.Status == FlowStepRunStatus.Succeeded), JsonOptions) : null,
            ContextParticipants = ContextParticipants(run, resolvedAgents),
            FlowScopeRef = (run.DefinitionScopeRef ?? run.DefinitionSnapshot.ScopeRef).Value,
            DeferredResume = deferredWorkflow ? ReadDeferredToolResume(assignment) : null,
            DeferredWorkflowDeadline = deferredWorkflow
                ? assignment.RunDeadline ?? run.CreatedAt + flowOptions.Value.OrchestrationTimeout : null,
            RunDeadline = assignment.RunDeadline,
            ProcessOrigin = run.ProcessOrigin is null ? null : JsonSerializer.SerializeToElement(run.ProcessOrigin, JsonOptions),
            ContractContext = run.ContractContext,
            PersistToolArguments = run.PersistToolArguments,
            PersistToolResponses = run.PersistToolResponses,
            PersistModelPrompt = run.PersistModelPrompt,
            HasSecretInputs = run.SecretInputs.Count > 0
        };
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> ContextParticipants(FlowRun run,
        IReadOnlyList<RuntimeExecutionAgentMaterial> agents)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (run.DefinitionSnapshot.Graph is { } graph)
        {
            foreach (var step in graph.Steps.OfType<AgentFlowStepDefinition>())
            {
                result[step.Name] = agents.Where(agent => agent.ParticipantId == step.Name
                    || agent.AgentName == step.Agent.ResourceId && (step.Agent.Namespace is null || agent.AgentNamespace == step.Agent.Namespace)
                    && (step.Agent.ResourceUid is null || agent.AgentId == step.Agent.ResourceUid))
                    .Select(agent => agent.ParticipantId).ToArray();
            }
        }
        else if (run.DefinitionSnapshot.Definition is RoutingFlowDefinition)
        {
            var selected = run.Steps.SingleOrDefault(step => step.StepName == "Router")?.SelectedTransition;
            if (selected is not null)
                result["Agent"] = agents.Where(agent => agent.AgentName == selected).Select(agent => agent.ParticipantId).ToArray();
        }
        else
        {
            foreach (var agent in agents)
                result[agent.ParticipantId] = [agent.ParticipantId];
        }
        return result;
    }

    private static bool BelongsToAssignment(RuntimeWorkerAssignment assignment, FlowRun run) =>
        string.Equals(run.Id, assignment.TargetRunId, StringComparison.Ordinal)
        || string.Equals(run.RootFlowRunId, assignment.TargetRunId, StringComparison.Ordinal);

    internal static IReadOnlyList<(string ParticipantId, FlowTargetReference Target)> ExecutionAgentReferences(FlowVersion version)
    {
        IEnumerable<(string ParticipantId, FlowTargetReference Target)> references = version.Graph is not null
            ? GraphAgentReferences(version.Graph)
            : version.Definition switch
            {
                DirectFlowDefinition direct => [("Agent", direct.Target)],
                RoutingFlowDefinition routing => routing.Destinations
                    .Append(routing.Fallback)
                    .Where(value => value is not null)
                    .Select((value, index) => ($"Agent:{index}", value!)),
                OrchestrationFlowDefinition orchestration => orchestration.Participants
                    .Concat(orchestration.Pattern is MagenticOrchestrationPattern magentic ? [magentic.Manager] : [])
                    .Select(value => (value.Id, value)),
                _ => []
            };
        return references
            .Where(value => value.Target.Kind == FlowTargetKind.Agent)
            .GroupBy(value => value.ParticipantId, StringComparer.Ordinal)
            .Select(group => group.First())
            .Select(value => (value.ParticipantId, value.Target with
            {
                Namespace = value.Target.Namespace ?? version.FlowId.Namespace
            }))
            .ToArray();
    }

    private static IEnumerable<(string ParticipantId, FlowTargetReference Target)> GraphAgentReferences(
        FlowGraphDefinition graph)
    {
        var staticAgents = graph.Steps.OfType<AgentFlowStepDefinition>()
            .Where(step => !step.Agent.ResourceId.StartsWith("${", StringComparison.Ordinal))
            .Select(step => (step.Name, new FlowTargetReference(FlowTargetKind.Agent,
                step.Agent.ResourceId,
                step.Agent.Version?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                step.Agent.Namespace,
                step.Agent.ScopeRef,
                step.Agent.ResourceUid,
                step.Agent.RevisionUid,
                step.Agent.DefinitionHash)));
        var routedAgents = graph.Steps.OfType<RouterFlowStepDefinition>()
            .SelectMany(router => router.Candidates.Select(candidate => candidate.Agent)
                .Append(router.Fallback).Where(target => target is not null).Cast<FlowResourceReference>())
            .Select(target => ($"Agent:{target.ResourceId}", new FlowTargetReference(
                FlowTargetKind.Agent, target.ResourceId,
                target.Version?.ToString(System.Globalization.CultureInfo.InvariantCulture), target.Namespace, target.ScopeRef,
                target.ResourceUid, target.RevisionUid, target.DefinitionHash)));
        return staticAgents.Concat(routedAgents)
            .GroupBy(value => new { value.Item2.Id, value.Item2.Version, value.Item2.Namespace, value.Item2.ScopeRef })
            .Select(group => group.First());
    }

    private static IReadOnlyList<(string Name, string DisplayName, string Type)> ExecutionSteps(FlowVersion version)
    {
        if (version.Graph is not null)
            return version.Graph.Steps.Select(step => (step.Name, step.DisplayName ?? step.Name, step.Type())).ToArray();
        var steps = new List<(string, string, string)> { ("Input", "Input", "input") };
        if (version.Definition is RoutingFlowDefinition) steps.Add(("Router", "Router", "router"));
        if (version.Definition is OrchestrationFlowDefinition orchestration)
        {
            steps.AddRange(orchestration.Participants.Select(value => (value.Id, value.Id, "agent")));
            if (orchestration.Pattern is MagenticOrchestrationPattern magentic
                && steps.All(value => !string.Equals(value.Item1, magentic.Manager.Id, StringComparison.Ordinal)))
                steps.Add((magentic.Manager.Id, magentic.Manager.Id, "agent"));
        }
        else
            steps.Add(("Agent", "Agent", "agent"));
        steps.Add(("Output", "Output", "output"));
        return steps;
    }

    private static string DefinitionHash(FlowRun run) => run.DefinitionHash
        ?? $"sha256:{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(run.DefinitionSnapshot, JsonOptions))))}";

    private async Task<RuntimeExecutionAgentMaterial> ResolveAgentAsync(
        string participantId,
        RuntimeAgentReference reference,
        CancellationToken cancellationToken)
    {
        _ = await agentManagement.EnsureExecutionRevisionAsync(
            reference.Namespace, reference.ResourceId, reference.ScopeRef, reference.Version, cancellationToken);
        var resolved = await ResolveRuntimeAgentAsync(reference, cancellationToken);
        return await CreateAgentMaterialAsync(participantId, resolved, cancellationToken);
    }

    private async Task<RuntimeExecutionAgentMaterial> ResolveAgentAsync(
        string participantId,
        FlowTargetReference reference,
        CancellationToken cancellationToken)
    {
        var @namespace = reference.Namespace ?? ResourceNamespace.Default;
        var agent = await agentManagement.GetAgentAsync(@namespace, reference.Id, reference.ScopeRef, cancellationToken)
            ?? throw new RuntimeExecutionMaterialException("agent_not_found",
                $"Agent '{@namespace}/{reference.Id}' was not found.");
        var generation = agent.Value.Generation;
        if (!string.IsNullOrWhiteSpace(reference.Version)
            && (!long.TryParse(reference.Version, out generation) || generation < 1))
            throw new RuntimeExecutionMaterialException("agent_version_invalid",
                $"Agent version '{reference.Version}' is not a positive generation number.");
        var revision = await agentManagement.EnsureExecutionRevisionAsync(
            @namespace, agent.Value.Metadata.Name, agent.Value.ScopeRef, generation, cancellationToken);
        if (reference.ResourceUid is { } resourceUid && agent.Value.Uid != resourceUid
            || reference.RevisionUid is { } revisionUid && revision.Value.Uid != revisionUid
            || reference.DefinitionHash is { } definitionHash
                && !string.Equals(revision.Value.DefinitionHash, definitionHash, StringComparison.Ordinal))
            throw new RuntimeExecutionMaterialException("agent_reference_stale",
                $"Agent reference '{@namespace}/{reference.Id}' no longer matches its published identity.");
        var resolved = await ResolveRuntimeAgentAsync(new RuntimeAgentReference(reference.Id, generation)
        {
            Namespace = @namespace,
            ScopeRef = agent.Value.ScopeRef,
            ResourceUid = reference.ResourceUid,
            RevisionUid = reference.RevisionUid,
            DefinitionHash = reference.DefinitionHash
        }, cancellationToken);
        return await CreateAgentMaterialAsync(participantId, resolved, cancellationToken);
    }

    private async Task<ResolvedRuntimeAgent> ResolveRuntimeAgentAsync(
        RuntimeAgentReference reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await agents.ResolveAsync(reference, cancellationToken);
        }
        catch (RuntimeAgentResolutionException exception)
        {
            throw new RuntimeExecutionMaterialException(exception.Code, exception.Message);
        }
    }

    private async Task<RuntimeExecutionAgentMaterial> CreateAgentMaterialAsync(
        string participantId,
        ResolvedRuntimeAgent resolved,
        CancellationToken cancellationToken)
    {
        if (!resolved.Ready)
            throw new RuntimeExecutionMaterialException("agent_not_ready", resolved.Error ?? $"Agent '{resolved.AgentName}' is not ready.");
        var resolvedTools = resolved.Definition.ToolReferences.Count > 0
            ? await tools.ResolveAsync(resolved.Definition.ToolReferences, cancellationToken)
            : await tools.ResolveAsync(resolved.Definition.EffectiveToolNames, cancellationToken);
        var enrichers = (presentationEnrichers ?? []).ToArray();
        System.Diagnostics.Activity.Current?.SetTag("agentstration.runtime.presentation.enricher_count", enrichers.Length);
        var presented = await RuntimeAgentPresentation.CreateAsync(resolved.Definition.EffectiveInstructions, resolvedTools, enrichers, cancellationToken);
        var toolMaterials = presented.Tools.Select(tool => new RuntimeExecutionToolMaterial(
            tool.Id,
            tool.Namespace ?? default,
            tool.Name,
            tool.Description,
            tool.InputSchema.Clone(),
            tool.OutputSchema?.Clone(),
            tool.RequiresApproval,
            tool.ProviderId,
            tool.ProviderNamespace,
            tool.ExternalId)
        {
            ScopeRef = tool.ScopeRef,
            Uid = tool.Uid,
            Generation = tool.Generation,
            ProviderScopeRef = tool.ProviderScopeRef,
            ProviderUid = tool.ProviderUid,
            ProviderGeneration = tool.ProviderGeneration,
            Execution = tool.Execution
        }).ToArray();
        return new RuntimeExecutionAgentMaterial(
            $"agent:{resolved.AgentId:N}:{resolved.Generation}",
            participantId,
            resolved.AgentId,
            resolved.AgentName,
            resolved.Generation,
            resolved.RevisionId,
            resolved.Definition.DefinitionHash,
            resolved.Definition.Handler,
            resolved.Definition.DisplayName,
            resolved.Definition.Description,
            presented.Instructions,
            resolved.ModelProfileName,
            resolved.ModelProfileNamespace,
            toolMaterials)
        {
            AgentNamespace = resolved.AgentNamespace,
            AgentScopeRef = resolved.AgentScopeRef,
            ModelProfileScopeRef = resolved.ModelProfileScopeRef,
            RevisionUid = resolved.RevisionUid,
            HasInformationBindings = resolved.Definition.KnowledgeRequirements.Count > 0 || resolved.Definition.HasPrivateStores,
            InputSchema = resolved.Definition.InputSchema,
            OutputSchema = resolved.Definition.OutputSchema,
            OutputContract = resolved.Definition.OutputContract,
            RuntimeProfileName = resolved.RuntimeProfileName,
            RuntimeProfileNamespace = resolved.RuntimeProfileNamespace
        };
    }
}
