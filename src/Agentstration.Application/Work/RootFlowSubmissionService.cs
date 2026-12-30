using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;

namespace Agentstration.Application.Work;

public sealed record ResolvedRootFlowTarget(FlowReference Reference);

public interface IRootFlowTargetResolver
{
    Task<ResolvedRootFlowTarget> ResolveAsync(FlowRunScope scope, FlowReference target, JsonElement input,
        IReadOnlyList<SecretInputReference> secretInputs, CancellationToken cancellationToken) =>
        ResolveAsync(scope, target, input, cancellationToken);

    Task<ResolvedRootFlowTarget> ResolveAsync(
        FlowRunScope scope,
        FlowReference target,
        JsonElement input,
        CancellationToken cancellationToken);
}

public sealed record RootFlowRunRequest(
    string RunId,
    FlowReference Target,
    FlowRunTrigger Trigger,
    FlowInvocationOrigin Origin,
    string CallerId,
    string? CausationId,
    string? IdempotencyKey,
    string CorrelationId,
    JsonElement Input,
    WorkItemId WorkItemId,
    bool ResolvedFromActiveReference,
    string? ParentFlowRunId,
    string? InteractionId,
    string? WorkTaskId,
    string? TriggerMessageId,
    FlowRunScope Scope)
{
    public ExecutionOriginEvidence? VerifiedOrigin { get; init; }
    public ToolInvocationOwner? ToolInvocationOwner { get; init; }
    public DateTimeOffset? ToolExecutionDeadline { get; init; }
    public bool? PersistToolArguments { get; init; }
    public bool? PersistToolResponses { get; init; }
    public bool PersistModelPrompt { get; init; }
    public bool PersistModelInputBeforeReplacement { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ModelInputOverrides? ModelInputOverrides { get; init; }
    public IReadOnlyList<SecretInputReference> SecretInputs { get; init; } = [];
}

public sealed record RootFlowRunResult(FlowRun Run, string ETag);

public interface IRootFlowRunGateway
{
    Task<RootFlowRunResult> EnsureAsync(RootFlowRunRequest request, CancellationToken cancellationToken);
}

public interface IRootFlowSubmissionAuthorizer
{
    Task AuthorizeAsync(FlowRunScope scope, CancellationToken cancellationToken);
}

public sealed record SubmitRootFlowCommand(
    WorkspaceId WorkspaceId,
    FlowReference Target,
    JsonElement Input,
    FlowInvocationOrigin Origin,
    string CallerId,
    FlowRunTrigger Trigger,
    string? IdempotencyKey = null,
    string? CausationId = null,
    string? CorrelationId = null,
    string? Type = null,
    string? Instruction = null,
    string? Title = null,
    string? Description = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    IReadOnlyList<WorkInput>? WorkInputs = null,
    IReadOnlyList<WorkAttachment>? Attachments = null,
    string? InteractionId = null,
    string? WorkTaskId = null,
    string? TriggerMessageId = null,
    WorkItemId? WorkItemId = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public ExecutionOriginEvidence? VerifiedOrigin { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public WorkItemId? WorkAnchor { get; init; }
    public ResourceScopeRef? ExecutionScopeRef { get; init; }
    public ToolInvocationOwner? ToolInvocationOwner { get; init; }
    public DateTimeOffset? ToolExecutionDeadline { get; init; }
    public bool? PersistToolArguments { get; init; }
    public bool? PersistToolResponses { get; init; }
    public bool PersistModelPrompt { get; init; }
    public bool PersistModelInputBeforeReplacement { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ModelInputOverrides? ModelInputOverrides { get; init; }
    public IReadOnlyList<SecretInputReference> SecretInputs { get; init; } = [];
}

public sealed record RootFlowSubmission(StoredWorkItem WorkItem, RootFlowRunResult FlowRun, bool Recovered);

public sealed class RootFlowSubmissionService(
    WorkItemService workItems,
    IWorkItemRepository repository,
    IRootFlowTargetResolver targets,
    IRootFlowRunGateway runs,
    IRootFlowSubmissionAuthorizer authorizer,
    IEnumerable<IWorkExecutionScopeAccessor> executionScopeAccessors,
    IModelInputOverrideAdmission? overrideAdmission = null)
{
    public const string RootRunIdMetadata = "flowInvocation.rootRunId";
    public const string OriginMetadata = "flowInvocation.origin";
    public const string TriggerMetadata = "flowInvocation.trigger";
    public const string CallerMetadata = "flowInvocation.caller";
    public const string CausationMetadata = "flowInvocation.causationId";
    public const string IdempotencyMetadata = "flowInvocation.idempotencyKey";
    public const string InputHashMetadata = "flowInvocation.inputHash";
    private const string PersistToolArgumentsMetadata = "flowInvocation.persistToolArguments";
    private const string PersistToolResponsesMetadata = "flowInvocation.persistToolResponses";
    private const string PersistModelPromptMetadata = "flowInvocation.persistModelPrompt";

    internal const string ModelInputOverridesMetadata = "flowInvocation.modelInputOverrides";

    internal const string PersistModelInputBeforeReplacementMetadata = "flowInvocation.persistModelInputBeforeReplacement";

    private static bool ReadBeforeReplacementRetention(IReadOnlyDictionary<string, string> metadata) =>
        bool.TryParse(metadata.GetValueOrDefault(PersistModelInputBeforeReplacementMetadata), out var retain) && retain;

    public static bool ReadModelPromptRetention(IReadOnlyDictionary<string, string> metadata) =>
        bool.TryParse(metadata.GetValueOrDefault(PersistModelPromptMetadata), out var retain) && retain;
    public const string ActiveReferenceMetadata = "flowInvocation.resolvedFromActiveReference";

    public static bool? ReadToolArgumentRetention(IReadOnlyDictionary<string, string> metadata) =>
        bool.TryParse(metadata.GetValueOrDefault(PersistToolArgumentsMetadata), out var retain) ? retain : null;

    public static bool? ReadToolResponseRetention(IReadOnlyDictionary<string, string> metadata) =>
        bool.TryParse(metadata.GetValueOrDefault(PersistToolResponsesMetadata), out var retain) ? retain : null;

    public Task<RootFlowSubmission> SubmitAsync(SubmitRootFlowCommand command, CancellationToken cancellationToken) =>
        SubmitCoreAsync(command, null, null, cancellationToken);

    internal Task<RootFlowSubmission> SubmitAsync(
        SubmitRootFlowCommand command,
        Func<StoredWorkItem, CancellationToken, Task>? beforeExecutionConfirmed,
        CancellationToken cancellationToken) =>
        SubmitCoreAsync(command, null, beforeExecutionConfirmed, cancellationToken);

    internal Task<RootFlowSubmission> SubmitAsync(
        SubmitRootFlowCommand command,
        Guid expectedOwnerPrincipalId,
        CancellationToken cancellationToken) =>
        SubmitCoreAsync(command, expectedOwnerPrincipalId, null, cancellationToken);

    internal Task<RootFlowSubmission> SubmitAsync(
        SubmitRootFlowCommand command,
        Guid expectedOwnerPrincipalId,
        Func<StoredWorkItem, CancellationToken, Task>? beforeExecutionConfirmed,
        CancellationToken cancellationToken) =>
        SubmitCoreAsync(command, expectedOwnerPrincipalId, beforeExecutionConfirmed, cancellationToken);

    private async Task<RootFlowSubmission> SubmitCoreAsync(
        SubmitRootFlowCommand command,
        Guid? expectedOwnerPrincipalId,
        Func<StoredWorkItem, CancellationToken, Task>? beforeExecutionConfirmed,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.CallerId))
            throw new WorkValidationException("flow_invocation_caller_required", "A root Flow invocation requires a caller identity.");
        var scope = WorkExecutionScopeSelection.Select(executionScopeAccessors)
            ?? throw new WorkValidationException("work_execution_scope_required", "Root Flow submission requires an authenticated execution scope.");
        var requestedScopeRef = command.ExecutionScopeRef ?? (command.WorkspaceId.Value == Guid.Empty
            ? scope.ScopeRef
            : ResourceScopeRef.Workspace(command.WorkspaceId.Value));
        if (scope.ScopeRef != requestedScopeRef)
            throw new WorkValidationException("flow_invocation_scope_mismatch", "The root Flow invocation must use the authenticated exact execution scope.");
        if (expectedOwnerPrincipalId is not null && scope.PrincipalId != expectedOwnerPrincipalId.Value)
            throw new WorkValidationException("work_owner_mismatch", "Conversation work must retain the conversation owner.");
        await authorizer.AuthorizeAsync(scope, cancellationToken);
        ModelInputOverrides? overrides = null;
        if (command.ModelInputOverrides?.HasExclusions == true)
        {
            if (overrideAdmission is null)
                throw new ModelInputOverrideException("model_input_override_denied", "Processor overrides are unavailable.");
            overrides = await overrideAdmission.AdmitAsync(command.ModelInputOverrides, scope.Exact,
                scope.AccessScopeRef, scope.Delegation is not null, cancellationToken);
        }
        command = command with { ModelInputOverrides = overrides };

        var workItemId = command.WorkItemId ?? (string.IsNullOrWhiteSpace(command.IdempotencyKey)
            ? Agentstration.Work.WorkItemId.New()
            : DeterministicWorkItemId(scope, command.Origin, command.IdempotencyKey));
        var runId = RunIdFor(workItemId);
        var inputHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(command.Input.GetRawText()))).ToLowerInvariant();
        var existing = await repository.GetExactAsync(scope.ScopeRef, scope.PrincipalId, workItemId, cancellationToken);
        if (existing is not null)
        {
            ValidateExisting(existing.Value, command, runId, inputHash);
            var recoveredRun = await EnsureRunAsync(existing.Value, command, scope, runId, command.Target.UseActiveVersion, cancellationToken);
            return new(existing, recoveredRun, true);
        }

        var resolved = await targets.ResolveAsync(scope, command.Target, command.Input, command.SecretInputs, cancellationToken);
        var verified = command.VerifiedOrigin ?? (ExecutionOriginEvidence.User(scope.PrincipalId, runId, LogicalContextKind.FlowRun)
            with
        { Delegation = scope.Delegation });
        if (!verified.IsValid || command.Origin == FlowInvocationOrigin.Trigger && verified.Identity.Kind != InitiatorKind.Trigger)
            throw new WorkValidationException("work_origin_invalid", "The execution requires a verified origin.");
        verified = verified.WithCurrentContext(LogicalContextKind.FlowRun, runId)
            .WithContext(LogicalContextKind.Interaction, command.InteractionId);
        if (command.WorkAnchor is not null || !verified.Contexts.Any(context => context.Kind == LogicalContextKind.Work))
            verified = verified.WithContext(LogicalContextKind.Work, (command.WorkAnchor ?? workItemId).ToString());
        var correlation = string.IsNullOrWhiteSpace(command.CorrelationId)
            ? $"flow:{workItemId.Value:N}"
            : command.CorrelationId;
        var metadata = command.Metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(command.Metadata, StringComparer.Ordinal);
        metadata.Remove("flowInvocation.secretInputs"); // Request metadata never grants Secret resolution authority.
        if (command.SecretInputs.Count > 0)
            metadata["flowInvocation.secretInputs"] = JsonSerializer.Serialize(command.SecretInputs);
        metadata.Remove(PersistToolArgumentsMetadata);
        if (command.PersistToolArguments is { } retainArguments)
            metadata[PersistToolArgumentsMetadata] = retainArguments.ToString();
        metadata.Remove(PersistToolResponsesMetadata);
        if (command.PersistToolResponses is { } retainResponses)
            metadata[PersistToolResponsesMetadata] = retainResponses.ToString();
        metadata.Remove(PersistModelPromptMetadata);
        if (command.PersistModelPrompt)
            metadata[PersistModelPromptMetadata] = bool.TrueString;
        metadata[OriginMetadata] = command.Origin.ToString();
        metadata[TriggerMetadata] = command.Trigger.ToString();
        metadata[CallerMetadata] = command.CallerId;
        metadata[InputHashMetadata] = inputHash;
        metadata[ActiveReferenceMetadata] = command.Target.UseActiveVersion.ToString();
        if (!string.IsNullOrWhiteSpace(command.CausationId)) metadata[CausationMetadata] = command.CausationId;
        if (!string.IsNullOrWhiteSpace(command.IdempotencyKey)) metadata[IdempotencyMetadata] = command.IdempotencyKey;

        var submit = new SubmitWorkItemCommand(
            command.WorkspaceId,
            command.Type ?? "flow",
            command.Instruction ?? $"Execute Flow '{resolved.Reference.FlowId}'.",
            command.Title,
            command.Description,
            command.CallerId,
            new WorkCorrelationId(correlation),
            Metadata: metadata,
            Inputs: command.WorkInputs is null
                ? [new WorkInput(Structured: command.Input.Clone())]
                : [new WorkInput(Structured: command.Input.Clone()), .. command.WorkInputs],
            Attachments: command.Attachments,
            Flow: resolved.Reference,
            Id: workItemId)
        {
            ExecutionScopeRef = scope.ScopeRef,
            RootToolInvocationOwner = command.ToolInvocationOwner,
            RootToolExecutionDeadline = command.ToolExecutionDeadline,
            ModelInputOverrides = command.ModelInputOverrides,
            AdmittedRootFlowRunId = runId,
            PersistModelInputBeforeReplacement = command.PersistModelInputBeforeReplacement,
            VerifiedOrigin = verified
        };

        StoredWorkItem stored;
        try
        {
            stored = await workItems.SubmitAsync(submit, beforeExecutionConfirmed, cancellationToken);
        }
        catch (WorkItemConcurrencyException)
        {
            var recovered = await repository.GetExactAsync(scope.ScopeRef, scope.PrincipalId, workItemId, cancellationToken);
            if (recovered is null) throw;
            stored = recovered;
            ValidateExisting(stored.Value, command, runId, inputHash);
        }

        var rootRun = await EnsureRunAsync(stored.Value, command with { Target = resolved.Reference, CorrelationId = correlation }, scope, runId, command.Target.UseActiveVersion, cancellationToken);
        return new(stored, rootRun, false);
    }

    public Task<RootFlowRunResult> EnsureQueuedRunAsync(WorkExecutionRequest request, string rootRunId, JsonElement input,
        CancellationToken cancellationToken)
    {
        var scope = request.ExecutionScope
            ?? throw new WorkValidationException("work_execution_scope_required", "Work execution requires a durable exact scope.");
        if (request.AdmittedRootFlowRunId is not { } admitted || admitted != rootRunId)
            throw new WorkValidationException("flow_invocation_target_missing", "The WorkItem has no admitted root Flow target.");
        var flow = request.Flow
            ?? throw new WorkValidationException("flow_invocation_target_missing", "The WorkItem has no root Flow target.");
        var origin = Enum.TryParse<FlowInvocationOrigin>(request.Metadata.GetValueOrDefault(OriginMetadata), out var parsedOrigin)
            ? parsedOrigin
            : FlowInvocationOrigin.Api;
        var trigger = Enum.TryParse<FlowRunTrigger>(request.Metadata.GetValueOrDefault(TriggerMetadata), out var parsedTrigger)
            ? parsedTrigger
            : TriggerFor(origin);
        return runs.EnsureAsync(new RootFlowRunRequest(
            rootRunId,
            flow,
            trigger,
            origin,
            request.Metadata.GetValueOrDefault(CallerMetadata) ?? request.RequestedAgentId ?? "local-user",
            request.Metadata.GetValueOrDefault(CausationMetadata),
            request.Metadata.GetValueOrDefault(IdempotencyMetadata),
            request.CorrelationId.Value,
            input,
            request.WorkItemId,
            bool.TryParse(request.Metadata.GetValueOrDefault(ActiveReferenceMetadata), out var resolvedFromActiveReference)
                && resolvedFromActiveReference,
            request.Metadata.GetValueOrDefault("workplace.parentFlowRunId"),
            request.Metadata.GetValueOrDefault("workplace.interactionId"),
            request.Metadata.GetValueOrDefault("workplace.taskId") ?? request.WorkItemId.Value.ToString("D"),
            request.Metadata.GetValueOrDefault("workplace.triggerMessageId"),
            scope)
        {
            ToolInvocationOwner = request.RootToolInvocationOwner,
            VerifiedOrigin = request.VerifiedOrigin,
            ToolExecutionDeadline = request.RootToolExecutionDeadline,
            PersistToolArguments = ReadToolArgumentRetention(request.Metadata),
            PersistToolResponses = ReadToolResponseRetention(request.Metadata),
            PersistModelPrompt = ReadModelPromptRetention(request.Metadata),
            ModelInputOverrides = request.ModelInputOverrides,
            PersistModelInputBeforeReplacement = request.PersistModelInputBeforeReplacement
        }, cancellationToken);
    }

    private static FlowRunTrigger TriggerFor(FlowInvocationOrigin origin) => origin switch
    {
        FlowInvocationOrigin.Trigger => FlowRunTrigger.Schedule,
        FlowInvocationOrigin.Api or FlowInvocationOrigin.Console or FlowInvocationOrigin.Mcp or FlowInvocationOrigin.Agent => FlowRunTrigger.Api,
        _ => FlowRunTrigger.WorkItem
    };

    private async Task<RootFlowRunResult> EnsureRunAsync(
        WorkItem item,
        SubmitRootFlowCommand command,
        FlowRunScope scope,
        string runId,
        bool resolvedFromActiveReference,
        CancellationToken cancellationToken)
    {
        var target = item.Flow ?? throw new WorkValidationException("flow_invocation_target_missing", "The WorkItem has no root Flow target.");
        return await runs.EnsureAsync(new RootFlowRunRequest(
            runId,
            target,
            command.Trigger,
            command.Origin,
            command.CallerId,
            command.CausationId,
            command.IdempotencyKey,
            command.CorrelationId ?? item.CorrelationId.Value,
            command.Input,
            item.Id,
            resolvedFromActiveReference,
            item.Metadata.GetValueOrDefault("workplace.parentFlowRunId"),
            command.InteractionId ?? item.Metadata.GetValueOrDefault("workplace.interactionId"),
            command.WorkTaskId ?? item.Metadata.GetValueOrDefault("workplace.taskId") ?? item.Id.Value.ToString("D"),
            command.TriggerMessageId ?? item.Metadata.GetValueOrDefault("workplace.triggerMessageId"),
            scope)
        {
            SecretInputs = command.SecretInputs,
            VerifiedOrigin = item.VerifiedOrigin,
            ToolInvocationOwner = command.ToolInvocationOwner,
            ToolExecutionDeadline = command.ToolExecutionDeadline,
            PersistToolArguments = ReadToolArgumentRetention(item.Metadata),
            PersistToolResponses = ReadToolResponseRetention(item.Metadata),
            PersistModelPrompt = ReadModelPromptRetention(item.Metadata),
            ModelInputOverrides = command.ModelInputOverrides,
            PersistModelInputBeforeReplacement = ReadBeforeReplacementRetention(item.Metadata)
        }, cancellationToken);
    }

    private static void ValidateExisting(WorkItem item, SubmitRootFlowCommand command, string runId, string inputHash)
    {
        if (item.Flow is null
            || item.Flow.FlowId != command.Target.Resolve(command.Target.FlowId.Namespace)
            || !VersionMatches(item.Flow, command.Target)
            || !item.Metadata.TryGetValue(RootRunIdMetadata, out var storedRunId)
            || !string.Equals(storedRunId, runId, StringComparison.Ordinal)
            || !item.Metadata.TryGetValue(OriginMetadata, out var origin)
            || !string.Equals(origin, command.Origin.ToString(), StringComparison.Ordinal)
            || !item.Metadata.TryGetValue(TriggerMetadata, out var trigger)
            || !string.Equals(trigger, command.Trigger.ToString(), StringComparison.Ordinal)
            || !item.Metadata.TryGetValue(CallerMetadata, out var caller)
            || !string.Equals(caller, command.CallerId, StringComparison.Ordinal)
            || !item.Metadata.TryGetValue(InputHashMetadata, out var storedInputHash)
            || !string.Equals(storedInputHash, inputHash, StringComparison.Ordinal)
            || !Matches(item.Metadata, PersistToolArgumentsMetadata, command.PersistToolArguments?.ToString())
            || !Matches(item.Metadata, PersistToolResponsesMetadata, command.PersistToolResponses?.ToString())
            || ReadModelPromptRetention(item.Metadata) != command.PersistModelPrompt
            || ReadBeforeReplacementRetention(item.Metadata) != command.PersistModelInputBeforeReplacement
            || !Matches(item.Metadata, ModelInputOverridesMetadata,
                command.ModelInputOverrides is null ? null : JsonSerializer.Serialize(command.ModelInputOverrides))
            || !Matches(item.Metadata, CausationMetadata, command.CausationId)
            || !Matches(item.Metadata, IdempotencyMetadata, command.IdempotencyKey))
            throw new WorkValidationException("flow_invocation_idempotency_conflict", "The idempotency key is already bound to another root Flow invocation.");
    }

    private static bool Matches(IReadOnlyDictionary<string, string> metadata, string key, string? value) =>
        metadata.TryGetValue(key, out var stored) ? string.Equals(stored, value, StringComparison.Ordinal) : string.IsNullOrWhiteSpace(value);

    private static bool VersionMatches(FlowReference stored, FlowReference requested) =>
        requested.UseActiveVersion || string.Equals(stored.Version, requested.Version, StringComparison.Ordinal);

    public static string RunIdFor(WorkItemId workItemId) => $"flowrun-root-{workItemId.Value:N}";

    private static WorkItemId DeterministicWorkItemId(FlowRunScope scope, FlowInvocationOrigin origin, string key)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{scope.ScopeRef.Value}\n{origin}\n{key.Trim()}"));
        return new WorkItemId(new Guid(bytes.AsSpan(0, 16)));
    }
}
