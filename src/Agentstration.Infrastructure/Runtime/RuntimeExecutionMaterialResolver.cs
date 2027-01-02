using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Tools;
using Microsoft.Extensions.Options;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeExecutionMaterialResolver(
    IRuntimeRunStore runtimeRuns,
    IFlowRepository flowRuns,
    IRuntimeRunExecutionScope runtimeScopes,
    IFlowRunExecutionScope flowScopes,
    IRuntimeAgentResolver agents,
    IRuntimeAgentAccessValidator agentAccess,
    AgentManagementService agentManagement,
    IToolCatalog tools,
    IOptions<FlowRunExecutionOptions> flowOptions,
    Agentstration.DataSources.DataSourceDatasetAcquisitionService? datasetAcquisitions = null,
    IEnumerable<IRuntimeAgentPresentationEnricher>? presentationEnrichers = null,
    IRuntimeDeferredPayloadProtector? deferredPayloads = null,
    IResourceStore? resources = null, IRuntimeKnowledgeAdmission? knowledge = null,
    ToolDefinitionService? toolDefinitions = null) : IRuntimeExecutionMaterialResolver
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

    internal async Task<IReadOnlyDictionary<string, ResolvedRuntimeAgent>> ReadObservedAgentsAsync(
        RuntimeWorkerAssignment assignment, string runId, IReadOnlySet<string> participants, CancellationToken cancellationToken)
    {
        var observed = new Dictionary<string, ResolvedRuntimeAgent>(StringComparer.Ordinal);
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            if (runId != assignment.TargetRunId || !participants.Contains("agent")) return observed;
            var (stored, operating) = await AuthorizeRuntimeRunAsync(assignment, cancellationToken);
            using var scope = runtimeScopes.Enter(operating);
            observed.Add("agent", await ResolveAdmittedAgentAsync(stored.Value.Properties.Agent, operating.AccessScopeRef, cancellationToken));
            return observed;
        }

        var (run, flowScope) = await AuthorizeFlowRunAsync(assignment, runId, cancellationToken);
        using var activeScope = flowScopes.Enter(flowScope);
        foreach (var reference in ExecutionAgentReferences(run.DefinitionSnapshot).Where(reference => participants.Contains(reference.ParticipantId)))
        {
            var binding = run.RuntimeBindings.SingleOrDefault(value => value.ParticipantId == reference.ParticipantId);
            try
            {
                var resolved = binding is null
                    ? await ResolveAgentAsync(reference.Target, cancellationToken, ensureRevision: false)
                    : await ResolveRuntimeAgentAsync(AgentReference(binding), cancellationToken);
                await ValidateAgentUseAsync(resolved, flowScope.AccessScopeRef, cancellationToken);
                observed.Add(reference.ParticipantId, resolved);
            }
            catch (RuntimeExecutionMaterialException error) when (IsObservedAgentUnavailable(error)) { }
        }
        return observed;
    }

    internal static bool IsObservedAgentUnavailable(RuntimeExecutionMaterialException error) => error.Code is
        "agent_not_found" or "agent_version_not_found" or "agent_reference_stale" or "agent_revision_scope_mismatch"
        or "runtime_agent_identity_unavailable" or "agent_model_profile_unavailable" or "agent_dependency_stale"
        or "agent_access_denied";

    public async Task<RuntimeFlowStepMaterial> ResolveStepAsync(
        RuntimeWorkerAssignment assignment,
        string flowRunId,
        string flowVersion,
        string flowDefinitionHash,
        string stepDefinitionId,
        CancellationToken cancellationToken)
    {
        var (run, operating) = await AuthorizeFlowRunAsync(assignment, flowRunId, cancellationToken);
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

    public async Task ValidateAccessAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken)
    {
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            var (stored, operatingScope) = await AuthorizeRuntimeRunAsync(assignment, cancellationToken);
            using var execution = runtimeScopes.Enter(operatingScope);
            var agent = await ResolveAdmittedAgentAsync(stored.Value.Properties.Agent, operatingScope.AccessScopeRef, cancellationToken);
            if (knowledge is not null)
                await knowledge.ValidateRetainedAsync(assignment, stored.Value.Id, operatingScope.AccessScopeRef, "agent", agent, cancellationToken);
            return;
        }

        var pending = new Queue<(string RunId, string? ParentId)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue((assignment.TargetRunId, null));
        while (pending.TryDequeue(out var coordinate))
        {
            var (run, operating) = await AuthorizeFlowRunAsync(assignment, coordinate.RunId, cancellationToken);
            if (coordinate.ParentId is { } parent && run.ParentFlowRunId != parent)
                throw new RuntimeExecutionMaterialException("execution_coordinate_invalid", "The Flow Run does not belong to this parent.");
            if (!visited.Add(run.Id)) continue;
            using var scope = flowScopes.Enter(operating);
            await ValidateDatasetAsync(run, cancellationToken);
            foreach (var binding in run.RuntimeBindings)
            {
                var agent = await ResolveAdmittedAgentAsync(AgentReference(binding), operating.AccessScopeRef, cancellationToken);
                if (knowledge is not null)
                    await knowledge.ValidateRetainedAsync(assignment, run.Id, operating.AccessScopeRef, binding.ParticipantId, agent, cancellationToken);
            }
            foreach (var reference in ExecutionAgentReferences(run.DefinitionSnapshot)
                         .Where(reference => run.RuntimeBindings.All(binding => binding.ParticipantId != reference.ParticipantId)))
            {
                var resolved = await ResolveAgentAsync(reference.Target, cancellationToken, ensureRevision: false);
                await ValidateAgentUseAsync(resolved, operating.AccessScopeRef, cancellationToken);
                if (knowledge is not null)
                    await knowledge.ValidateRetainedAsync(assignment, run.Id, operating.AccessScopeRef, reference.ParticipantId, resolved, cancellationToken);
            }
            foreach (var child in run.Steps.SelectMany(step => step.ChildFlowRunIds).Distinct(StringComparer.Ordinal))
                pending.Enqueue((child, run.Id));
        }
    }

    private async Task<(StoredRuntimeRun Stored, RuntimeRunScope Scope)> AuthorizeRuntimeRunAsync(
        RuntimeWorkerAssignment assignment, CancellationToken cancellationToken)
    {
        var stored = await runtimeRuns.GetExactAsync(assignment.ExecutionScopeRef, assignment.TargetRunId, cancellationToken)
            ?? throw new RuntimeExecutionMaterialException("execution_run_not_found", "The assigned Runtime Run was not found.");
        var origin = stored.Value.Properties.VerifiedOrigin;
        if (origin is not { IsValid: true } || AwpRunIdentityProof.Runtime(stored.Value) != assignment.ExecutionMaterialDigest)
            throw new RuntimeExecutionMaterialException("execution_origin_mismatch", "The protected execution origin differs from the assignment.");
        if (!stored.Value.Properties.Agent.HasExactIdentity)
            throw new RuntimeExecutionMaterialException("runtime_agent_identity_unavailable", "The assigned Runtime Run has no exact Agent revision.");
        var operating = stored.Value.Scope with { Delegation = origin?.Delegation };
        await runtimeScopes.ValidateAsync(operating, cancellationToken);
        return (stored, operating);
    }

    private async Task<RuntimeExecutionMaterial> ResolveRuntimeRunAsync(
        RuntimeWorkerAssignment assignment,
        CancellationToken cancellationToken)
    {
        var (stored, operating) = await AuthorizeRuntimeRunAsync(assignment, cancellationToken);
        var origin = stored.Value.Properties.VerifiedOrigin;
        using var scope = runtimeScopes.Enter(operating);
        var resolved = await ResolveAdmittedAgentAsync(stored.Value.Properties.Agent, operating.AccessScopeRef, cancellationToken);
        var agent = await CreateAgentMaterialAsync("agent", resolved, cancellationToken);
        agent = await ResolveKnowledgeAsync(assignment, stored.Value.Id, operating.AccessScopeRef, agent, origin, cancellationToken);
        var directOutput = ResolveOutputContract(agent, null, agent.ParticipantId, assignment.TargetRunId, null);
        agent = agent with
        {
            Instructions = FlowDataContracts.AgentInstructions(agent.Instructions, agent.InputSchema, directOutput, null),
            ModelOutputContract = new(directOutput)
        };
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
            RunDeadline = assignment.GetRunDeadline(DateTimeOffset.MaxValue) ?? stored.Value.Status.CreatedAt.AddSeconds(stored.Value.Properties.Execution.TimeoutSeconds),
            LogicalScopeRef = stored.Value.Scope.LogicalScopeRef
        };
        if (assignment.ExecutionMaterialVersion == RuntimeDeferredToolProtocol.MaterialVersion)
            return ResolveDeferredTools(assignment, material, stored.Value.Properties.DeferredTools);
        if (agent.Tools.Any(tool => tool.Execution?.Deferred == true))
            throw new RuntimeExecutionMaterialException("deferred_tool_unavailable",
                "The assigned worker material does not support a published deferred Tool.");
        return material;
    }

    private async Task<(FlowRun Run, FlowRunScope Scope)> AuthorizeFlowRunAsync(
        RuntimeWorkerAssignment assignment, string flowRunId, CancellationToken cancellationToken)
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
        try
        {
            await flowScopes.ValidateAsync(operating, cancellationToken);
        }
        catch (FlowValidationException exception) when (exception.Code == "flow_run_authorization_denied")
        {
            throw new RuntimeRunValidationException("runtime_run_authorization_denied", exception.Message);
        }
        return (run, operating);
    }

    public async Task<RuntimeRootFlowExecutionMaterial> ResolveFlowRunAsync(
        RuntimeWorkerAssignment assignment,
        string flowRunId,
        CancellationToken cancellationToken)
    {
        var (run, operating) = await AuthorizeFlowRunAsync(assignment, flowRunId, cancellationToken);
        using var scope = flowScopes.Enter(operating);
        await ValidateDatasetAsync(run, cancellationToken);
        if (!string.Equals(run.FlowVersion, run.DefinitionSnapshot.Version, StringComparison.Ordinal)
            || run.DefinitionHash is not null
            && !string.Equals(run.DefinitionHash, run.DefinitionSnapshot.DefinitionHash, StringComparison.Ordinal)
            || run.DefinitionScopeRef is { } definitionScopeRef
            && definitionScopeRef != run.DefinitionSnapshot.ScopeRef)
            throw new RuntimeExecutionMaterialException("execution_material_drift", "The Flow Run snapshot no longer matches its immutable version and hash pins.");

        if (run.DefinitionSnapshot.Graph.HasAgentConstraints()
            && (!RuntimeExecutionMaterialVersions.SupportsAgentConstraints(assignment.ExecutionMaterialVersion)
                || run.DefinitionSnapshot.Graph.HasOutputContractConstraint() && assignment.ExecutionMaterialVersion != RuntimeExecutionMaterialVersions.OutputContractConstraints
                || run.TransientPayloads || run.SecretInputs.Count > 0))
            throw new RuntimeExecutionMaterialException("agent_constraint_requires_durable_input",
                "Agent constraints require compatible Worker material and durable invocation state.");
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
            var resolved = binding is null
                ? await ResolveAgentAsync(reference.Target, cancellationToken)
                : await ResolveAgentAsync(AgentReference(binding), cancellationToken);
            await ValidateAgentUseAsync(resolved, operating.AccessScopeRef, cancellationToken);
            if (resolved.Definition.KnowledgeRequirements.Any(requirement => requirement.ContextProviders is { Count: > 0 }))
                RequireResumableContext(assignment, run);
            var material = await CreateAgentMaterialAsync(reference.ParticipantId, resolved, cancellationToken);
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
            resolvedAgents.Add(material);
        }

        var participants = ContextParticipants(run, resolvedAgents);
        // Check every participant's ability to resume before provisioning the first information binding.
        for (var index = 0; index < resolvedAgents.Count; index++)
        {
            var material = resolvedAgents[index];
            material = await ResolveKnowledgeAsync(assignment, run.Id, operating.AccessScopeRef, material, run.VerifiedOrigin, cancellationToken);
            resolvedAgents[index] = WithFlowInstructions(run, material, participants);
        }

        if (deferredWorkflow && (resolvedAgents.Any(agent => agent.Tools.Any(tool =>
                tool.RequiresApproval && !tool.RequiresBoundApproval && tool.Execution?.Deferred != true))
            || !resolvedAgents.Any(agent => agent.Tools.Any(tool => tool.Execution?.Deferred == true || tool.RequiresBoundApproval))))
            throw new RuntimeExecutionMaterialException("deferred_workflow_tools_unsupported",
                "A deferred sequential workflow requires a deferred Tool or bound Tool approval and does not accept independent immediate Tool approvals.");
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
            CompletedGraphSteps = CompletedGraphSteps(assignment, run),
            ContextParticipants = participants,
            FlowScopeRef = (run.DefinitionScopeRef ?? run.DefinitionSnapshot.ScopeRef).Value,
            DeferredResume = deferredWorkflow ? ReadDeferredToolResume(assignment) : null,
            DeferredWorkflowDeadline = deferredWorkflow
                ? assignment.GetRunDeadline(DateTimeOffset.MaxValue) ?? run.CreatedAt + flowOptions.Value.OrchestrationTimeout : null,
            RunDeadline = assignment.GetRunDeadline(DateTimeOffset.MaxValue),
            ProcessOrigin = run.ProcessOrigin is null ? null : JsonSerializer.SerializeToElement(run.ProcessOrigin, JsonOptions),
            ContractContext = run.ContractContext,
            UpstreamAgentInstructions = UpstreamAgentInstructions(run.DefinitionSnapshot.Graph),
            RequiresGraphEvidence = run.DefinitionSnapshot.Graph is { } graph
                && (run.Id != assignment.TargetRunId || graph.Steps.Any(step =>
                    step is FlowCallStepDefinition or RepeatFlowStepDefinition or ToolFlowStepDefinition or ToolRouteFlowStepDefinition)),
            StepRequiredToolCalls = (run.DefinitionSnapshot.Graph?.Steps.OfType<AgentFlowStepDefinition>() ?? [])
                .Where(step => step.RequiredToolCalls is { Count: > 0 })
                .ToDictionary(step => step.Name, step => step.RequiredToolCalls!, StringComparer.Ordinal),
            PersistToolArguments = run.PersistToolArguments,
            PersistToolResponses = run.PersistToolResponses,
            PersistModelPrompt = run.PersistModelPrompt,
            HasSecretInputs = run.SecretInputs.Count > 0
        };
    }

    internal static RuntimeExecutionAgentMaterial WithFlowInstructions(FlowRun run, RuntimeExecutionAgentMaterial material,
        IReadOnlyDictionary<string, IReadOnlyList<string>> participants)
    {
        var graph = run.DefinitionSnapshot.Graph;
        var context = run.ContractContext;
        if (graph is null && run.DefinitionSnapshot.Definition is OrchestrationFlowDefinition && context is not null)
            context = context with { FinalResultMapped = true };

        (string Instructions, RuntimeModelOutputContract Output) Resolve(string stepName)
        {
            RuntimeModelOutputContract output;
            try
            {
                output = new(ResolveOutputContract(material, graph, stepName, run.Id, context));
            }
            catch (DataContractException exception) when (exception.Code == "data_contract_unresolved")
            {
                output = new(null, exception.Failure);
            }
            return (FlowDataContracts.AgentInstructions(material.Instructions, material.InputSchema, output.Contract, context), output);
        }

        if (graph is not null && material.ParticipantId.StartsWith("Agent:", StringComparison.Ordinal))
        {
            var steps = participants.Where(pair => pair.Value.Contains(material.ParticipantId, StringComparer.Ordinal))
                .ToDictionary(pair => pair.Key, pair => Resolve(pair.Key), StringComparer.Ordinal);
            return material with
            {
                RoutedStepInstructions = steps.ToDictionary(pair => pair.Key, pair => pair.Value.Instructions, StringComparer.Ordinal),
                RoutedModelOutputContracts = steps.ToDictionary(pair => pair.Key, pair => pair.Value.Output, StringComparer.Ordinal)
            };
        }

        var resolved = Resolve(material.ParticipantId);
        return material with
        {
            Instructions = resolved.Instructions,
            ModelOutputContract = resolved.Output,
            IsOrchestrationParticipant = graph is null && run.DefinitionSnapshot.Definition is OrchestrationFlowDefinition
        };
    }

    private static ResolvedDataContract? ResolveOutputContract(RuntimeExecutionAgentMaterial agent,
        FlowGraphDefinition? graph, string step, string runId, InvocationDataContracts? context)
    {
        var value = FlowDataContracts.AgentOutput(graph, step, runId,
            $"agent:{agent.AgentNamespace}/{agent.AgentName}@{agent.Generation}/output", agent.OutputSchema,
            agent.OutputContract, context, agent.InputSchema);
        if (value is null || value.SchemaEvidence is not null) return value;
        if (agent.PublishedOutputSchema is { } output && value.DeclaredMode == DataContractMode.Fixed)
            return value with { SchemaEvidence = output };
        if (agent.PublishedInputSchema is { } input && value.DeclaredMode == DataContractMode.Dynamic && agent.OutputContract?.Source == "input")
            return value with { SchemaEvidence = input };
        return value;
    }

    internal static IReadOnlyDictionary<string, string> UpstreamAgentInstructions(FlowGraphDefinition? graph) =>
        graph is null ? new Dictionary<string, string>(StringComparer.Ordinal) : graph.Steps.OfType<AgentFlowStepDefinition>()
            .Select(step => (step.Name, Instructions: FlowDataContracts.UpstreamAgentInstructions(graph, step.Name)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Instructions))
            .ToDictionary(item => item.Name, item => item.Instructions!, StringComparer.Ordinal);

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
                    .Select((value, index) => (FlowRoutingRules.ParticipantId(index), value!)),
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
        return staticAgents.Concat(routedAgents);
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

    private async Task<ResolvedRuntimeAgent> ResolveAgentAsync(
        RuntimeAgentReference reference,
        CancellationToken cancellationToken)
    {
        _ = await agentManagement.EnsureExecutionRevisionAsync(
            reference.Namespace, reference.ResourceId, reference.ScopeRef, reference.Version, cancellationToken);
        return await ResolveRuntimeAgentAsync(reference, cancellationToken);
    }

    private async Task<ResolvedRuntimeAgent> ResolveAgentAsync(
        FlowTargetReference reference,
        CancellationToken cancellationToken,
        bool ensureRevision = true)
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
        if (ensureRevision)
        {
            var revision = await agentManagement.EnsureExecutionRevisionAsync(
                @namespace, agent.Value.Metadata.Name, agent.Value.ScopeRef, generation, cancellationToken);
            if (reference.ResourceUid is { } resourceUid && agent.Value.Uid != resourceUid
                || reference.RevisionUid is { } revisionUid && revision.Value.Uid != revisionUid
                || reference.DefinitionHash is { } definitionHash
                    && !string.Equals(revision.Value.DefinitionHash, definitionHash, StringComparison.Ordinal))
                throw new RuntimeExecutionMaterialException("agent_reference_stale",
                    $"Agent reference '{@namespace}/{reference.Id}' no longer matches its published identity.");
        }
        return await ResolveRuntimeAgentAsync(new RuntimeAgentReference(reference.Id, generation)
        {
            Namespace = @namespace,
            ScopeRef = agent.Value.ScopeRef,
            ResourceUid = reference.ResourceUid,
            RevisionUid = reference.RevisionUid,
            DefinitionHash = reference.DefinitionHash
        }, cancellationToken);
    }

    private static RuntimeAgentReference AgentReference(RuntimeExecutionBinding binding) =>
        new(binding.AgentResourceId, binding.AgentGeneration)
        {
            Namespace = binding.AgentNamespace,
            ScopeRef = binding.AgentScopeRef,
            ResourceUid = binding.AgentUid,
            RevisionUid = binding.RevisionUid,
            DefinitionHash = binding.DefinitionHash
        };

    private async Task<ResolvedRuntimeAgent> ResolveAdmittedAgentAsync(RuntimeAgentReference reference,
        ResourceScopeRef consumer, CancellationToken cancellationToken)
    {
        var resolved = await ResolveRuntimeAgentAsync(reference, cancellationToken);
        await ValidateAgentUseAsync(resolved, consumer, cancellationToken);
        return resolved;
    }

    private async Task ValidateAgentUseAsync(ResolvedRuntimeAgent resolved, ResourceScopeRef consumer, CancellationToken cancellationToken)
    {
        try { await agentAccess.ValidateUseAsync(resolved, consumer, cancellationToken); }
        catch (RuntimeAgentResolutionException exception)
        { throw new RuntimeExecutionMaterialException(exception.Code, exception.Message); }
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

    private async Task<RuntimeExecutionAgentMaterial> ResolveKnowledgeAsync(RuntimeWorkerAssignment assignment, string runId,
        ResourceScopeRef consumer, RuntimeExecutionAgentMaterial agent, ExecutionOriginEvidence? origin, CancellationToken cancellationToken)
    {
        if (knowledge is null) return agent;
        try
        {
            return await knowledge.ResolveAsync(assignment, runId, consumer, agent, origin, cancellationToken);
        }
        catch (DataSourceAcquisitionException exception) when (exception.Code == "data_source_context_required")
        {
            throw new RuntimeExecutionMaterialException(exception.Code,
                "The agent cannot prepare its data source because this execution has no operational workspace.");
        }
        catch (AgentDefinitionValidationException exception)
        {
            throw new RuntimeExecutionMaterialException(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is AuthorizationDeniedException or ResourceScopeAccessDeniedException)
        {
            throw new RuntimeRunValidationException("runtime_run_authorization_denied",
                "The principal is no longer authorized to access the information required by this execution.");
        }
    }

    private async Task<ToolDefinitionVersionResource?> ResolveContinuationPublicationAsync(IAgentTool tool, CancellationToken ct)
    {
        if (toolDefinitions is null || resources is null || tool.ProviderId != AgentstrationToolProvider.Name
            || tool is not { ScopeRef: { } scope, ExternalId: { } name, Namespace: { } ns, Uid: { } uid, Generation: { } generation })
            return null;

        var publication = (await toolDefinitions.GetPublicationAsync(name, ns, scope, ct))?.Value;
        if (publication?.Definition.Continuation is not { } descriptor) return null;

        var address = new ScopedResourceAddress(scope, ns, ToolResourceKinds.Tool, AgentstrationToolProvider.ToolResourceName(name));
        var materialized = (await resources.GetExactAsync<ToolResource>(address, ct))?.Value;
        if (materialized?.Uid != uid || materialized.Generation != generation
            || !materialized.Definition.Metadata.TryGetValue("agentstration.toolPublicationUid", out var stamp)
            || stamp.ValueKind != JsonValueKind.String || !stamp.TryGetGuid(out var publicationUid) || publication.Uid != publicationUid)
            throw new RuntimeExecutionMaterialException("execution_tool_stale", "The published Tool continuation is unavailable.");
        ToolContinuationContract.Validate(descriptor, tool.InputSchema, tool.OutputSchema);
        return publication;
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
        var toolMaterials = new List<RuntimeExecutionToolMaterial>(presented.Tools.Count);
        foreach (var tool in presented.Tools)
        {
            var publication = await ResolveContinuationPublicationAsync(tool, cancellationToken);
            toolMaterials.Add(new RuntimeExecutionToolMaterial(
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
                Execution = tool.Execution,
                Continuation = publication?.Definition.Continuation,
                ContinuationPublicationUid = publication?.Uid
            });
        }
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
            PublishedInputSchema = resolved.Definition.PublishedInputSchema,
            PublishedOutputSchema = resolved.Definition.PublishedOutputSchema,
            ToolCallPolicies = resolved.Definition.ToolCallPolicies,
            RuntimeProfileName = resolved.RuntimeProfileName,
            RuntimeProfileNamespace = resolved.RuntimeProfileNamespace
        };
    }
}
