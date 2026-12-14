using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Abstractions;

public static class RuntimeResourceTypes
{
    public const string Runs = "Agentstration.Runtime/runs";
}

[JsonConverter(typeof(JsonStringEnumConverter<RuntimeRunState>))]
public enum RuntimeRunState { Pending, Running, Succeeded, Failed, Cancelled, TimedOut, WaitingForTool }
[JsonConverter(typeof(JsonStringEnumConverter<RuntimeExecutionMode>))]
public enum RuntimeExecutionMode { Interactive }
[JsonConverter(typeof(JsonStringEnumConverter<RuntimeRunOrigin>))]
public enum RuntimeRunOrigin { Console, Api, WorkItem, Flow }
[JsonConverter(typeof(JsonStringEnumConverter<RuntimeMessageRole>))]
public enum RuntimeMessageRole { System, Developer, User, Assistant, Tool }
[JsonConverter(typeof(JsonStringEnumConverter<RuntimeRunEventKind>))]
public enum RuntimeRunEventKind { RunCreated, StatusChanged, StepStarted, StepCompleted, ResponseDelta, ToolCallStarted, ToolCallGovernanceEvaluated, ToolCallCompleted, ToolCallFailed, Metrics, Error, RunCompleted, ModelCallCompleted }

public sealed record RuntimeAgentReference(string ResourceId, long Version)
{
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ScopeRef { get; init; }
    public Guid? ResourceUid { get; init; }
    public Guid? RevisionUid { get; init; }
    public string? DefinitionHash { get; init; }
}
public sealed record RuntimeRunMessage(RuntimeMessageRole Role, string Content);
public sealed record RuntimeRunScope(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid TenantId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] WorkspaceId WorkspaceId,
    Guid PrincipalId)
{
    public ResourceScopeRef? LogicalScopeRef { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DelegatingCredentialId { get; init; }
    public ResourceScopeRef ScopeRef => WorkspaceId.Value != Guid.Empty
        ? ResourceScopeRef.Workspace(WorkspaceId.Value)
        : TenantId != Guid.Empty
            ? ResourceScopeRef.Tenant(TenantId)
            : ResourceScopeRef.Instance;
    [JsonIgnore]
    public ResourceScopeRef AccessScopeRef => LogicalScopeRef ?? ScopeRef;
    [JsonIgnore]
    public ExactExecutionScope Exact => ExactExecutionScope.Create(
        ScopeRef,
        PrincipalId,
        TenantId == Guid.Empty ? null : TenantId,
        WorkspaceId.Value == Guid.Empty ? null : WorkspaceId.Value);
    public static RuntimeRunScope Instance(Guid principalId) =>
        new(Guid.Empty, default, principalId);
    public static RuntimeRunScope Tenant(Guid tenantId, Guid principalId) =>
        new(tenantId, default, principalId);
    public static RuntimeRunScope Workspace(Guid tenantId, WorkspaceId workspaceId, Guid principalId) =>
        new(tenantId, workspaceId, principalId);
}
public readonly record struct RuntimeRunKey(ResourceScopeRef ScopeRef, string RunId)
{
    public RuntimeRunKey(WorkspaceId workspaceId, string runId) : this(ResourceScopeRef.Workspace(workspaceId.Value), runId) { }
    [JsonIgnore]
    public WorkspaceId WorkspaceId => ScopeRef.Kind == ResourceScopeKind.Workspace
        ? new WorkspaceId(ScopeRef.TargetId!.Value)
        : default;
}
public sealed record RuntimeRunQueueItem(RuntimeRunScope Scope, string RunId);

public sealed record RuntimeRunInput
{
    public required IReadOnlyList<RuntimeRunMessage> Messages { get; init; }
    public string? Context { get; init; }
}

public sealed record RuntimeExecutionOptions
{
    public RuntimeExecutionMode Mode { get; init; } = RuntimeExecutionMode.Interactive;
    public int TimeoutSeconds { get; init; } = 120;
    public RuntimeStreamingMode Streaming { get; init; } = RuntimeStreamingMode.Automatic;
    public bool? PersistToolArguments { get; init; }
    public bool? PersistToolResponses { get; init; }
    public bool PersistModelPrompt { get; init; }
    public IReadOnlyDictionary<string, JsonElement> Parameters { get; init; } = new Dictionary<string, JsonElement>();
}

public sealed record RuntimeRunProperties
{
    public required RuntimeAgentReference Agent { get; init; }
    public required RuntimeRunInput Input { get; init; }
    public required RuntimeExecutionOptions Execution { get; init; }
    public IReadOnlyList<RuntimeToolReference> DeferredTools { get; init; } = [];
    public RuntimeRunOrigin Origin { get; init; } = RuntimeRunOrigin.Api;
    public string Initiator { get; init; } = "local-user";
    public string? RetryOfRunId { get; init; }
    public RuntimeRunScope? Scope { get; init; }
}

public sealed record RuntimeToolCall
{
    public required string Id { get; init; }
    public required string InvocationId { get; init; }
    public required string ToolId { get; init; }
    public required string Name { get; init; }
    public required RuntimeRunState State { get; init; }
    public int Attempt { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public double? DurationMilliseconds { get; init; }
    public string? ProviderId { get; init; }
    public string? ExternalToolId { get; init; }
    public string? AgentName { get; init; }
    public int? EstimatedResultTokens { get; init; }
    public bool HasResponse { get; init; }
    public RuntimeToolCall WithoutPayload() => Arguments is null && Result is null
        ? this : this with { Arguments = null, Result = null };
    public string? Arguments { get; init; }
    public string? Result { get; init; }
    public string? Error { get; init; }
    public ToolExecutionFailureKind? FailureKind { get; init; }
    public string? ErrorCode { get; init; }
    public string? CorrelationId { get; init; }
    public IReadOnlyList<ToolExecutionHookEvaluation> Governance { get; init; } = [];
}

public sealed record RuntimeRunStatus
{
    public RuntimeRunState State { get; init; } = RuntimeRunState.Pending;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public string? Response { get; init; }
    public string? Error { get; init; }
    public string? ErrorCode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataContractFailure? ContractFailure { get; init; }
    public string Runtime { get; init; } = "Local";
    public string? ModelProfile { get; init; }
    public string? ResolvedModel { get; init; }
    public string? ModelProvider { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public int? TotalTokens { get; init; }
    public float? EffectiveTemperature { get; init; }
    public int? EffectiveMaxOutputTokens { get; init; }
    public IReadOnlyList<RuntimeToolCall> ToolCalls { get; init; } = [];
}

public sealed record RuntimeRun
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorkspaceId WorkspaceId { get; init; }
    public required RuntimeRunScope Scope { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Type { get; init; } = RuntimeResourceTypes.Runs;
    public string ApiVersion
    {
        get => ResourceApiVersions.CoreV1;
        init
        {
            if (!string.Equals(value, ResourceApiVersions.CoreV1, StringComparison.Ordinal))
                throw new RuntimeRunValidationException("api_version_not_supported", $"Only apiVersion={ResourceApiVersions.CoreV1} is supported.");
        }
    }
    public required RuntimeRunProperties Properties { get; init; }
    public required RuntimeRunStatus Status { get; init; }
    public string? ETag { get; init; }
    public ResourceScopeRef ExecutionScopeRef => Scope.ScopeRef;

    public RuntimeRun WithoutToolPayloads() => this with
    {
        Status = Status with { ToolCalls = Status.ToolCalls.Select(call => call.WithoutPayload()).ToArray() }
    };
}

public sealed record RuntimeDeferredToolObservation(Guid BatchId, int AssignmentAttempt, int CallCount,
    int? CallNumber = null, string? ToolId = null, string? ErrorCode = null);

public sealed record RuntimeRunEvent
{
    public required ResourceScopeRef ScopeRef { get; init; }
    [JsonIgnore]
    public WorkspaceId WorkspaceId => ScopeRef.Kind == ResourceScopeKind.Workspace
        ? new WorkspaceId(ScopeRef.TargetId!.Value)
        : default;
    public long Sequence { get; init; }
    public required Guid EventId { get; init; }
    public required string RunId { get; init; }
    public required RuntimeRunEventKind Kind { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public string? Step { get; init; }
    public string? Message { get; init; }
    public string? Content { get; init; }
    public RuntimeRunState? State { get; init; }
    public RuntimeToolCall? ToolCall { get; init; }
    public RuntimeModelCall? ModelCall { get; init; }
    public RuntimeDeferredToolObservation? DeferredTool { get; init; }

    public RuntimeRunEvent WithoutToolPayload() => ToolCall is null ? this : this with { ToolCall = ToolCall.WithoutPayload() };
}

public sealed record StoredRuntimeRun(RuntimeRun Value, string ETag, DateTimeOffset UpdatedAt);

public interface IRuntimeRunStore
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<StoredRuntimeRun> CreateAsync(RuntimeRun run, CancellationToken cancellationToken);
    Task<StoredRuntimeRun?> GetAsync(WorkspaceId workspaceId, string runId, CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredRuntimeRun>> ListAsync(WorkspaceId workspaceId, string? agentResourceId, int skip, int take, CancellationToken cancellationToken);
    Task<IReadOnlyList<RuntimeRunKey>> ListRecoverableAsync(int skip, int take, CancellationToken cancellationToken);
    Task<StoredRuntimeRun> UpdateAsync(RuntimeRun run, string expectedETag, CancellationToken cancellationToken);
    Task DeleteAsync(WorkspaceId workspaceId, string runId, string expectedETag, CancellationToken cancellationToken);
    Task<RuntimeRunEvent> AppendEventAsync(RuntimeRunEvent runEvent, CancellationToken cancellationToken);
    Task<IReadOnlyList<RuntimeRunEvent>> ListEventsAsync(WorkspaceId workspaceId, string runId, long afterSequence, CancellationToken cancellationToken);
    Task<StoredRuntimeRun?> GetExactAsync(ResourceScopeRef scopeRef, string runId, CancellationToken cancellationToken) =>
        GetAsync(RequiredWorkspace(scopeRef), runId, cancellationToken);
    /// <summary>Reads only the stored execution scope for trusted system and runtime processing.</summary>
    Task<RuntimeRunScope?> GetScopeExactAsync(ResourceScopeRef scopeRef, string runId, CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredRuntimeRun>> ListExactAsync(ResourceScopeRef scopeRef, string? agentResourceId, int skip, int take, CancellationToken cancellationToken) =>
        ListAsync(RequiredWorkspace(scopeRef), agentResourceId, skip, take, cancellationToken);
    Task DeleteExactAsync(ResourceScopeRef scopeRef, string runId, string expectedETag, CancellationToken cancellationToken) =>
        DeleteAsync(RequiredWorkspace(scopeRef), runId, expectedETag, cancellationToken);
    Task<IReadOnlyList<RuntimeRunEvent>> ListEventsExactAsync(ResourceScopeRef scopeRef, string runId, long afterSequence, CancellationToken cancellationToken) =>
        ListEventsAsync(RequiredWorkspace(scopeRef), runId, afterSequence, cancellationToken);

    private static WorkspaceId RequiredWorkspace(ResourceScopeRef scopeRef) =>
        scopeRef.Kind == ResourceScopeKind.Workspace && scopeRef.TargetId is { } workspaceId
            ? new WorkspaceId(workspaceId)
            : throw new RuntimeRunValidationException("execution_scope_not_supported", $"Execution scope '{scopeRef}' is not supported by this store.");
}

public sealed record RuntimeExecutionState(
    ResourceScopeRef ScopeRef,
    string RunId,
    string RuntimeType,
    string StateId,
    JsonElement Payload,
    DateTimeOffset CreatedAt,
    string? ParentStateId = null)
{
    public RuntimeExecutionState(
        WorkspaceId workspaceId,
        string runId,
        string runtimeType,
        string stateId,
        JsonElement payload,
        DateTimeOffset createdAt,
        string? parentStateId = null)
        : this(ResourceScopeRef.Workspace(workspaceId.Value), runId, runtimeType, stateId, payload, createdAt, parentStateId) { }

    [JsonIgnore]
    public WorkspaceId WorkspaceId => ScopeRef.Kind == ResourceScopeKind.Workspace
        ? new WorkspaceId(ScopeRef.TargetId!.Value)
        : default;
}

public interface IRuntimeExecutionStateStore
{
    Task StoreAsync(RuntimeExecutionState state, CancellationToken cancellationToken);
    Task<RuntimeExecutionState?> GetAsync(WorkspaceId workspaceId, string runId, string runtimeType, string stateId, CancellationToken cancellationToken);
    Task<IReadOnlyList<RuntimeExecutionState>> ListAsync(WorkspaceId workspaceId, string runId, string runtimeType, string? parentStateId, CancellationToken cancellationToken);
    Task DeleteAsync(WorkspaceId workspaceId, string runId, string? runtimeType, CancellationToken cancellationToken);
    Task<RuntimeExecutionState?> GetExactAsync(ResourceScopeRef scopeRef, string runId, string runtimeType, string stateId, CancellationToken cancellationToken) =>
        GetAsync(RequiredWorkspace(scopeRef), runId, runtimeType, stateId, cancellationToken);
    Task<IReadOnlyList<RuntimeExecutionState>> ListExactAsync(ResourceScopeRef scopeRef, string runId, string runtimeType, string? parentStateId, CancellationToken cancellationToken) =>
        ListAsync(RequiredWorkspace(scopeRef), runId, runtimeType, parentStateId, cancellationToken);
    Task DeleteExactAsync(ResourceScopeRef scopeRef, string runId, string? runtimeType, CancellationToken cancellationToken) =>
        DeleteAsync(RequiredWorkspace(scopeRef), runId, runtimeType, cancellationToken);

    private static WorkspaceId RequiredWorkspace(ResourceScopeRef scopeRef) =>
        scopeRef.Kind == ResourceScopeKind.Workspace && scopeRef.TargetId is { } workspaceId
            ? new WorkspaceId(workspaceId)
            : throw new RuntimeRunValidationException("execution_scope_not_supported", $"Execution scope '{scopeRef}' is not supported by this store.");
}

public interface IRuntimeRunQueue
{
    ValueTask EnqueueAsync(RuntimeRunQueueItem item, CancellationToken cancellationToken);
    IAsyncEnumerable<RuntimeRunQueueItem> ReadAllAsync(CancellationToken cancellationToken);
    ValueTask RequestCancellationAsync(RuntimeRunQueueItem item, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

public interface IRuntimeRunExecutionScope
{
    ValueTask ValidateAsync(RuntimeRunScope scope, CancellationToken cancellationToken);
    ValueTask ValidatePromptCaptureAsync(RuntimeRunScope scope, CancellationToken cancellationToken) =>
        throw new RuntimeRunValidationException("runtime_prompt_capture_denied", "Prompt capture requires a diagnostic permission.");
    ValueTask ValidateReadAsync(RuntimeRunScope scope, CancellationToken cancellationToken) =>
        ValidateAsync(scope, cancellationToken);
    ValueTask ValidateDeleteAsync(RuntimeRunScope scope, CancellationToken cancellationToken);
    ValueTask ValidateToolInputReadAsync(RuntimeRunScope scope, CancellationToken cancellationToken) =>
        throw new RuntimeRunValidationException("runtime_tool_input_authorization_denied", "Tool input access requires a dedicated permission.");
    ValueTask ValidateToolInputResponseAsync(RuntimeRunScope scope, CancellationToken cancellationToken) =>
        throw new RuntimeRunValidationException("runtime_tool_input_authorization_denied", "Tool input access requires a dedicated permission.");
    IDisposable Enter(RuntimeRunScope scope);
}

public sealed class RuntimeRunNotFoundException(string runId) : Exception($"Runtime run '{runId}' was not found.");
public sealed class RuntimeRunConcurrencyException(string message) : Exception(message);
public sealed class RuntimeRunValidationException(string code, string message) : Exception(message) { public string Code { get; } = code; }
public sealed class RuntimeRunNotTerminalException(string runId, RuntimeRunState state)
    : Exception($"Runtime run '{runId}' is '{state}' and cannot be deleted until it reaches a terminal state.");

public static class RuntimeRunStateExtensions
{
    public static bool IsTerminal(this RuntimeRunState state) => state is RuntimeRunState.Succeeded or RuntimeRunState.Failed or RuntimeRunState.Cancelled or RuntimeRunState.TimedOut;
}
