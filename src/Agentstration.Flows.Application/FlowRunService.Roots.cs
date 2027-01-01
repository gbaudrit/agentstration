using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;

namespace Agentstration.Flows.Application;

public sealed record EnsureRootFlowRunCommand(
    string RunId,
    FlowId FlowId,
    string? Version,
    string? DeploymentResourceId,
    FlowRunTrigger Trigger,
    FlowInvocationOrigin Origin,
    string CallerId,
    string? CausationId,
    string? IdempotencyKey,
    string CorrelationId,
    JsonElement Input,
    string WorkItemResourceId,
    bool ResolvedFromActiveReference,
    string? ParentFlowRunId,
    string? InteractionId,
    string? WorkTaskId,
    string? TriggerMessageId,
    FlowRunScope Scope)
{
    [System.Text.Json.Serialization.JsonIgnore] public ExecutionOriginEvidence? VerifiedOrigin { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AuthorityCoordinated { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ResourceAddress? ProtectedPayloadOwner { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CausalParentStepName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ToolInvocationOwner? ToolInvocationOwner { get; init; }
    public DateTimeOffset? ToolExecutionDeadline { get; init; }
    public bool TransientPayloads { get; init; }
    public bool? PersistToolArguments { get; init; }
    public bool? PersistToolResponses { get; init; }
    public bool PersistModelPrompt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PersistModelInputBeforeReplacement { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ModelInputOverrides? ModelInputOverrides { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AcceptedCompositionSchemas { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<FlowCompositionCall>> Compositions { get; init; } = new Dictionary<string, IReadOnlyList<FlowCompositionCall>>();
    public ResourceScopeRef? DefinitionScopeRef { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ResourceScopeRef? DefinitionUseScopeRef { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, ResourceScopeRef> CompositionDefinitionUseScopes { get; init; } = new Dictionary<string, ResourceScopeRef>();
    public IReadOnlyList<SecretInputReference> SecretInputs { get; init; } = [];
}

public sealed partial class FlowRunService
{
    public async Task<StoredFlowRun> EnsureRootAsync(
        EnsureRootFlowRunCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var existing = await repository.GetRunExactAsync(command.Scope.ScopeRef, command.RunId, cancellationToken);
        if (existing is not null)
        {
            ValidateRootIdentity(existing.Value, command);
            await EnsureCoordinatedChildQueuedAsync(existing.Value, command, cancellationToken);
            return existing;
        }

        if ((command.DefinitionUseScopeRef is not null || command.CompositionDefinitionUseScopes.Count != 0) && !command.AcceptedCompositionSchemas)
            throw new FlowValidationException("flow_definition_authorization_invalid", "Owner-side definition authorization requires an accepted internal composition.");
        var definitionUseScope = command.DefinitionUseScopeRef ?? command.Scope.AccessScopeRef;
        var resolved = await ResolveVersionAsync(definitionUseScope, command.FlowId, command.Version, command.DefinitionScopeRef, cancellationToken);
        if (command.AuthorityCoordinated != (resolved.Metadata.GetValueOrDefault(FlowMetadataKeys.AuthorityCoordinated) == "true"))
            throw new FlowValidationException("flow_authority_coordinator_required", "This Flow requires its owning operation to start it.");
        await ValidateCoordinatedParentAsync(command, cancellationToken);
        var composed = flowDefinitions is null || command.AuthorityCoordinated ? new CompiledFlowComposition(resolved, null)
            : await new FlowCompositionService(flowDefinitions, contentOptions).ResolveAsync(resolved, command.Compositions,
                command.CompositionDefinitionUseScopes.Count == 0 ? definitionUseScope : command.Scope.AccessScopeRef,
                cancellationToken, command.AcceptedCompositionSchemas, ownedPointUseScopes: command.CompositionDefinitionUseScopes);
        resolved = composed.Definition;
        ValidateInput(resolved.Graph?.ResolveInputSchema(), command.Input, command.SecretInputs);
        var verified = command.VerifiedOrigin ?? (ExecutionOriginEvidence.User(command.Scope.PrincipalId, command.RunId, LogicalContextKind.FlowRun)
            with
        { Delegation = command.Scope.Delegation });
        if (!verified.IsValid || command.Origin == FlowInvocationOrigin.Trigger && verified.Identity.Kind != InitiatorKind.Trigger)
            throw new FlowValidationException("flow_origin_invalid", "The execution requires a verified origin.");
        var now = timeProvider.GetUtcNow();
        var run = new FlowRun
        {
            FullResponseProcessorIds = outputPresentation?.FullResponseProcessorIds,
            VerifiedOrigin = verified.WithCurrentContext(LogicalContextKind.FlowRun, command.RunId),
            ProtectedPayloadOwner = command.ProtectedPayloadOwner,
            ProtectedPayloadFlowRunId = command.ProtectedPayloadOwner is null ? null : command.RunId,
            CompositionDefinitionUseScopes = command.CompositionDefinitionUseScopes.Count == 0 ? null
                : command.CompositionDefinitionUseScopes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            Composition = composed.Receipt,
            TransientPayloads = command.TransientPayloads,
            ToolInvocationOwner = command.ToolInvocationOwner,
            ToolExecutionDeadline = command.ToolExecutionDeadline,
            PersistToolArguments = command.PersistToolArguments,
            PersistToolResponses = command.PersistToolResponses,
            PersistModelPrompt = command.PersistModelPrompt,
            PersistModelInputBeforeReplacement = command.PersistModelInputBeforeReplacement,
            ModelInputOverrides = command.ModelInputOverrides,
            WorkspaceId = command.Scope.WorkspaceId,
            Id = command.RunId,
            FlowId = command.FlowId,
            FlowVersion = resolved.Version,
            DeploymentResourceId = string.IsNullOrWhiteSpace(command.DeploymentResourceId) ? "local" : command.DeploymentResourceId,
            Trigger = command.Trigger,
            StartedBy = command.CallerId,
            InvocationOrigin = command.Origin,
            CallerId = command.CallerId,
            CausationId = command.CausationId,
            IdempotencyKey = command.IdempotencyKey,
            CorrelationId = command.CorrelationId,
            WorkItemResourceId = command.WorkItemResourceId,
            ResolvedFromActiveReference = command.ResolvedFromActiveReference,
            ParentFlowRunId = command.ParentFlowRunId,
            CausalParentStepName = command.CausalParentStepName,
            AuthorityCoordinated = command.AuthorityCoordinated,
            InteractionId = command.InteractionId,
            WorkTaskId = command.WorkTaskId,
            TriggerMessageId = command.TriggerMessageId,
            Scope = command.Scope with { Delegation = null },
            Input = command.Input.Clone(),
            SecretInputs = command.SecretInputs.ToArray(),
            CreatedAt = now,
            DefinitionSnapshot = resolved,
            DefinitionHash = resolved.DefinitionHash,
            DefinitionScopeRef = resolved.ScopeRef,
            DefinitionState = FlowDefinitionState.Published,
            DefinitionSnapshotId = DefinitionSnapshotIdentity(resolved),
            Steps = CreateSteps(resolved, command.Input)
        };

        StoredFlowRun stored;
        try
        {
            stored = await repository.CreateRunAsync(run, cancellationToken);
        }
        catch (FlowConcurrencyException)
        {
            var recovered = await repository.GetRunExactAsync(command.Scope.ScopeRef, command.RunId, cancellationToken);
            if (recovered is null) throw;
            stored = recovered;
            ValidateRootIdentity(stored.Value, command);
            await EnsureCoordinatedChildQueuedAsync(stored.Value, command, cancellationToken);
            return stored;
        }

        RunsCreated.Add(1, new KeyValuePair<string, object?>("flow.definition.state", run.DefinitionState.ToString()));
        await EmitAsync(run.Scope.ScopeRef, run.Id, FlowRunEventType.FlowRunCreated, null,
            JsonSerializer.SerializeToElement(new { run.Status, run.DefinitionState, run.InvocationOrigin, run.CausationId }), cancellationToken);
        await AttachCoordinatedChildAsync(command, cancellationToken);
        if (!run.AuthorityCoordinated) await queue.EnqueueAsync(new(run.Id, run.Scope), cancellationToken);
        return stored;
    }

    private async Task EnsureCoordinatedChildQueuedAsync(FlowRun run, EnsureRootFlowRunCommand command, CancellationToken token)
    {
        if (command.CausalParentStepName is null) return;
        await AttachCoordinatedChildAsync(command, token);
        if (run.Status == FlowRunStatus.Pending) await queue.EnqueueAsync(new(run.Id, run.Scope), token);
    }

    private static void ValidateRootIdentity(FlowRun run, EnsureRootFlowRunCommand command)
    {
        if ((run.CompositionDefinitionUseScopes?.Count ?? 0) != command.CompositionDefinitionUseScopes.Count
            || command.CompositionDefinitionUseScopes.Any(pair => run.CompositionDefinitionUseScopes?.GetValueOrDefault(pair.Key) != pair.Value))
            throw new FlowValidationException("flow_root_composition_conflict", "The accepted definition authority cannot change.");
        if (run.TransientPayloads && !run.TransientPayloadsAvailable)
            throw new FlowValidationException("direct_content_unavailable", "The ephemeral execution payload is no longer available.");
        if (run.ProtectedPayloadOwner != command.ProtectedPayloadOwner
            || run.AuthorityCoordinated != command.AuthorityCoordinated || run.CausalParentStepName != command.CausalParentStepName
            || run.TransientPayloads != command.TransientPayloads || run.Scope != (command.Scope with { Delegation = null })
            || command.VerifiedOrigin is { } origin && (run.VerifiedOrigin?.Identity != origin.Identity
                || run.VerifiedOrigin?.Occurrence != origin.Occurrence)
            || run.PersistToolArguments != command.PersistToolArguments
            || run.PersistToolResponses != command.PersistToolResponses
            || run.PersistModelPrompt != command.PersistModelPrompt
            || run.PersistModelInputBeforeReplacement != command.PersistModelInputBeforeReplacement
            || !(run.ModelInputOverrides?.DisabledProcessors ?? []).SequenceEqual(command.ModelInputOverrides?.DisabledProcessors ?? [], StringComparer.Ordinal)
            || !(run.ModelInputOverrides?.DisabledRules ?? []).SequenceEqual(command.ModelInputOverrides?.DisabledRules ?? [], StringComparer.Ordinal)
            || run.FlowId != command.FlowId
            || run.RootFlowRunId is not null
            || run.NestingDepth != 0
            || run.Trigger != command.Trigger
            || !string.Equals(run.WorkItemResourceId, command.WorkItemResourceId, StringComparison.Ordinal)
            || run.ToolInvocationOwner != command.ToolInvocationOwner
            || run.ResolvedFromActiveReference != command.ResolvedFromActiveReference
            || !string.Equals(run.ParentFlowRunId, command.ParentFlowRunId, StringComparison.Ordinal)
            || run.InvocationOrigin != command.Origin
            || !string.Equals(run.CallerId, command.CallerId, StringComparison.Ordinal)
            || !string.Equals(run.CausationId, command.CausationId, StringComparison.Ordinal)
            || !string.Equals(run.IdempotencyKey, command.IdempotencyKey, StringComparison.Ordinal)
            || !string.Equals(run.CorrelationId, command.CorrelationId, StringComparison.Ordinal)
            || !string.Equals(run.InteractionId, command.InteractionId, StringComparison.Ordinal)
            || !string.Equals(run.WorkTaskId, command.WorkTaskId, StringComparison.Ordinal)
            || !string.Equals(run.TriggerMessageId, command.TriggerMessageId, StringComparison.Ordinal)
            || !JsonElement.DeepEquals(run.Input, command.Input))
            throw new FlowValidationException("flow_root_identity_conflict", "The root Flow Run identity is already bound to another invocation.");

        var accepted = run.Composition?.Bindings ?? new Dictionary<string, IReadOnlyList<FlowCompositionCall>>();
        foreach (var point in command.Compositions)
        {
            if (!accepted.TryGetValue(point.Key, out var calls) || calls.Count != point.Value.Count)
                throw new FlowValidationException("flow_root_composition_conflict", "The root Flow Run already has another composition.");
            for (var index = 0; index < calls.Count; index++)
            {
                var requested = point.Value[index]; var pinned = calls[index];
                if (requested.Function is not null || pinned.Function is not null)
                {
                    if (requested.Flow is not null || pinned.Flow is not null || requested.Function is not { } requestedFunction || pinned.Function is not { } pinnedFunction
                        || requestedFunction.Name != pinnedFunction.Name || requestedFunction.Version != pinnedFunction.Version
                        || requestedFunction.ScopeRef is { } functionScope && functionScope != pinnedFunction.ScopeRef
                        || requestedFunction.Namespace is { } functionNamespace && functionNamespace != pinnedFunction.Namespace
                        || requestedFunction.Uid is { } functionUid && functionUid != pinnedFunction.Uid
                        || requestedFunction.Digest is { } functionDigest && functionDigest != pinnedFunction.Digest)
                        throw new FlowValidationException("flow_root_composition_conflict", "The root Flow Run already has another function composition.");
                }
                else if (requested.Flow is not { } requestedFlow || pinned.Flow is not { } pinnedFlow
                    || requestedFlow.ResourceId != pinnedFlow.ResourceId
                    || requestedFlow.Namespace is { } ns && ns != pinnedFlow.Namespace
                    || requestedFlow.ScopeRef is { } scope && scope != pinnedFlow.ScopeRef
                    || requestedFlow.VersionStrategy == FlowCallVersionStrategy.Exact && requestedFlow.Version != pinnedFlow.Version
                    || requestedFlow.ResourceUid is { } uid && uid != pinnedFlow.ResourceUid
                    || requestedFlow.DefinitionHash is { } hash && hash != pinnedFlow.DefinitionHash)
                    throw new FlowValidationException("flow_root_composition_conflict", "The root Flow Run already has another composition.");
                if (requested.PassInputDirectly != pinned.PassInputDirectly || !JsonElement.DeepEquals(requested.Parameters, pinned.Parameters))
                    throw new FlowValidationException("flow_root_composition_conflict", "The root Flow Run already has another composition.");
            }
        }
        if (accepted.Any(point => point.Value.Count > 0 && !command.Compositions.ContainsKey(point.Key)))
            throw new FlowValidationException("flow_root_composition_conflict", "The root Flow Run already has another composition.");

        if (!string.IsNullOrWhiteSpace(command.Version)
            && !string.Equals(run.FlowVersion, command.Version, StringComparison.Ordinal))
            throw new FlowValidationException("flow_root_version_conflict", "The root Flow Run is already bound to another Flow version.");
    }
}
