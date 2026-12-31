using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Secrets.Abstractions;

namespace Agentstration.Runtime.Abstractions;

public enum RuntimeStreamingMode { Automatic, Enabled, Disabled }

public sealed record ModelExecutionOptions(
    float? Temperature = null,
    int? MaxOutputTokens = null,
    double? TopP = null,
    int? TopK = null,
    int? Seed = null,
    IReadOnlyList<string>? StopSequences = null,
    RuntimeStreamingMode Streaming = RuntimeStreamingMode.Automatic);
public sealed record AgentExecutionOptions
{
    public RuntimeStreamingMode Streaming { get; init; } = RuntimeStreamingMode.Automatic;
}
public sealed record AgentExecutionRequest(
    string Input,
    string? SessionId = null,
    ModelExecutionOptions? Options = null,
    AgentExecutionOptions? Execution = null,
    ToolExecutionScope? ToolExecution = null)
{
    public AgentDeferredToolSession? DeferredTool { get; init; }
    public AgentConstraintSession? ConstraintSession { get; init; }
    public Func<CancellationToken, Task<string?>>? ReviewRequiredTools { get; init; }
}

public sealed record AgentConstraintSession(FlowAgentConstraintReview State,
    Func<string, JsonElement, CancellationToken, Task<FlowAgentConstraintReview>> Review);

public sealed record AgentExecutionResult(
    string Output,
    string? SessionId = null,
    string? ProviderType = null,
    string? ModelName = null,
    ModelExecutionOptions? EffectiveOptions = null,
    AgentExecutionUsage? Usage = null)
{
    public AgentDeferredToolSuspension? Suspension { get; init; }
}

public sealed record AgentExecutionUsage(int? InputTokens = null, int? OutputTokens = null, int? TotalTokens = null);
public sealed record AgentExecutionError(string Code, string Message, bool Retryable = false);

public abstract record AgentExecutionEvent;
public sealed record ExecutionStarted(string ExecutionId) : AgentExecutionEvent;
public sealed record ContentDelta(string Content) : AgentExecutionEvent;
public sealed record ReasoningDelta(string Content) : AgentExecutionEvent;
public sealed record ToolCallStarted(string CallId, string ToolName, JsonElement? Arguments) : AgentExecutionEvent;
public sealed record ToolCallCompleted(string CallId, JsonElement? Result) : AgentExecutionEvent;
public sealed record UsageUpdated(AgentExecutionUsage Usage) : AgentExecutionEvent;
public sealed record ExecutionCompleted(AgentExecutionResult Result) : AgentExecutionEvent;
public sealed record ExecutionFailed(AgentExecutionError Error) : AgentExecutionEvent;

public enum CapabilitySupport { Unsupported, Native, Emulated, Partial }

public sealed record FeatureCapability(CapabilitySupport Support = CapabilitySupport.Unsupported);

public sealed record ReasoningCapability
{
    public CapabilitySupport Support { get; init; }
    public IReadOnlySet<string> SupportedEfforts { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

public sealed record AgentRuntimeCapabilities
{
    public FeatureCapability Streaming { get; init; } = new();
    public FeatureCapability Sessions { get; init; } = new();
    public FeatureCapability Tools { get; init; } = new();
    public FeatureCapability StructuredOutput { get; init; } = new();
    public ReasoningCapability Reasoning { get; init; } = new();
}

public sealed record EffectiveCapabilities(
    FeatureCapability Streaming,
    FeatureCapability Sessions,
    FeatureCapability Tools,
    FeatureCapability StructuredOutput,
    ReasoningCapability Reasoning);

public static class EffectiveCapabilityResolver
{
    public static EffectiveCapabilities Intersect(params AgentRuntimeCapabilities[] levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        if (levels.Length == 0) throw new ArgumentException("At least one capability level is required.", nameof(levels));
        return new EffectiveCapabilities(
            IntersectFeature(levels.Select(level => level.Streaming)),
            IntersectFeature(levels.Select(level => level.Sessions)),
            IntersectFeature(levels.Select(level => level.Tools)),
            IntersectFeature(levels.Select(level => level.StructuredOutput)),
            IntersectReasoning(levels.Select(level => level.Reasoning)));
    }

    private static FeatureCapability IntersectFeature(IEnumerable<FeatureCapability> capabilities)
    {
        var values = capabilities.Select(capability => capability.Support).ToArray();
        if (values.Contains(CapabilitySupport.Unsupported)) return new();
        if (values.Contains(CapabilitySupport.Partial)) return new(CapabilitySupport.Partial);
        if (values.Contains(CapabilitySupport.Emulated)) return new(CapabilitySupport.Emulated);
        return new(CapabilitySupport.Native);
    }

    private static ReasoningCapability IntersectReasoning(IEnumerable<ReasoningCapability> capabilities)
    {
        var values = capabilities.ToArray();
        var feature = IntersectFeature(values.Select(value => new FeatureCapability(value.Support)));
        if (feature.Support == CapabilitySupport.Unsupported) return new();
        var efforts = values.Select(value => value.SupportedEfforts)
            .Aggregate((IEnumerable<string>?)null, (current, next) => current is null ? next : current.Intersect(next, StringComparer.OrdinalIgnoreCase))
            ?.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var support = values.Any(value => value.SupportedEfforts.Count > 0) && efforts.Count == 0
            ? CapabilitySupport.Partial
            : feature.Support;
        return new ReasoningCapability { Support = support, SupportedEfforts = efforts };
    }
}
public sealed record AgentRuntimeContext
{
    public AgentRuntimeContext(IToolCatalog tools) => Tools = tools;
    public AgentRuntimeContext(IToolCatalog tools, IToolExecutionPipeline toolExecution)
    {
        Tools = tools;
        ToolExecution = toolExecution;
    }

    public IToolCatalog Tools { get; }
    public IToolExecutionPipeline ToolExecution { get; } = UnavailableToolExecutionPipeline.Instance;
}
public sealed record RuntimeToolFieldPresentation(string ToolId, string Path, string Preference);

public sealed record ExecutableAgentDefinition
{
    public required Guid AgentId { get; init; }
    public required string AgentKey { get; init; }
    public required string DisplayName { get; init; }
    public required string Description { get; init; }
    public required long AgentVersion { get; init; }
    public required string EffectiveInstructions { get; init; }
    public required string ModelProfileName { get; init; }
    public ResourceNamespace ModelProfileNamespace { get; init; } = ResourceNamespace.Default;
    public required string RuntimeProfileName { get; init; }
    public ResourceNamespace RuntimeProfileNamespace { get; init; } = ResourceNamespace.Default;
    public required IReadOnlyCollection<string> EffectiveToolNames { get; init; }
    public IReadOnlyList<RuntimeToolFieldPresentation> ToolPresentations { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, bool>? ToolCallPolicies { get; init; }
    public IReadOnlyCollection<RuntimeToolReference> ToolReferences { get; init; } = [];
    public required IReadOnlyCollection<string> MiddlewareIds { get; init; }
    public required IReadOnlyCollection<string> ContextProviderIds { get; init; }
    public IReadOnlyList<RuntimeKnowledgeRequirement> KnowledgeRequirements { get; init; } = [];
    public bool HasPrivateStores { get; init; }
    public required IReadOnlyCollection<string> Capabilities { get; init; }
    public required string Handler { get; init; }
    public required string DefinitionHash { get; init; }
    public JsonElement? InputSchema { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public DataContractDefinition? OutputContract { get; init; }
}

public sealed record ResolvedRuntimeAgent(
    Guid AgentId,
    string AgentName,
    long Generation,
    string DeploymentId,
    string RevisionId,
    string RuntimeProfileName,
    string ModelProfileName,
    ExecutableAgentDefinition Definition,
    bool Ready,
    string State,
    string? Error)
{
    public ResourceNamespace AgentNamespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? AgentScopeRef { get; init; }
    public Guid RevisionUid { get; init; }
    public RuntimeDeploymentReference? Deployment { get; init; }
    public string? DefinitionHash { get; init; }
    public ResourceNamespace RuntimeProfileNamespace { get; init; } = ResourceNamespace.Default;
    public ResourceNamespace ModelProfileNamespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ModelProfileScopeRef { get; init; }
}

public interface IRuntimeAgentResolver
{
    Task<ResolvedRuntimeAgent> ResolveAsync(RuntimeAgentReference reference, CancellationToken cancellationToken);

    Task<ResolvedRuntimeAgent> ResolveLatestAsync(string resourceId, CancellationToken cancellationToken) =>
        throw new RuntimeAgentResolutionException("latest_agent_resolution_unsupported", $"Latest-version resolution is not supported for agent '{resourceId}'.");

    Task<ResolvedRuntimeAgent> ResolveLatestAsync(string resourceId, ResourceNamespace @namespace, CancellationToken cancellationToken) =>
        @namespace == ResourceNamespace.Default
            ? ResolveLatestAsync(resourceId, cancellationToken)
            : throw new RuntimeAgentResolutionException("latest_agent_resolution_unsupported", $"Latest-version resolution is not supported for agent '{@namespace}/{resourceId}'.");
}

public interface IRuntimeAgentAccessValidator
{
    Task ValidateUseAsync(
        ResolvedRuntimeAgent agent,
        ResourceScopeRef consumerScopeRef,
        CancellationToken cancellationToken);
}

public sealed class RuntimeAgentResolutionException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
public sealed record AgentRouteRequest(string Input);
public sealed record RoutableAgent(string AgentId, string Description, IReadOnlyCollection<string> Capabilities);
public sealed record AgentRouteResult(string AgentId, double Confidence, string Reason);
public sealed record RoutedAgentExecution(AgentRouteResult Route, AgentExecutionResult Execution, string RuntimeRunId);

public interface IAgentExecutionCoordinator
{
    Task<RoutedAgentExecution> RouteAndExecuteAsync(
        RuntimeRunScope scope,
        string input,
        string initiator,
        CancellationToken cancellationToken);
}

public sealed record PreparedAgentRuntime(string DeploymentName, string RevisionName, string State);

public interface IAgentRuntimePreparationService
{
    Task<PreparedAgentRuntime> PrepareAsync(
        ResourceNamespace resourceNamespace,
        string agentName,
        long generation,
        CancellationToken cancellationToken);
    Task<PreparedAgentRuntime> PrepareAsync(
        ResourceNamespace resourceNamespace,
        string agentName,
        ResourceScopeRef? scopeRef,
        long generation,
        CancellationToken cancellationToken) => PrepareAsync(resourceNamespace, agentName, generation, cancellationToken);
}
public sealed record AgentRuntimeReadiness(
    string AgentId,
    long Generation,
    bool Ready,
    string State,
    string? DeploymentId,
    string? RevisionId,
    string? Error,
    string? RuntimeProfileId = null,
    string? ModelProfileId = null);

public interface IAgentRuntime
{
    string AgentId { get; }
    string RevisionId { get; }
    string RuntimeType => "unknown";
    AgentRuntimeCapabilities Capabilities => new();
    Task<AgentExecutionResult> ExecuteAsync(AgentExecutionRequest request, CancellationToken cancellationToken);

    async IAsyncEnumerable<AgentExecutionEvent> ExecuteEventsAsync(
        AgentExecutionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var executionId = request.SessionId ?? Guid.NewGuid().ToString("N");
        yield return new ExecutionStarted(executionId);
        AgentExecutionResult? result = null;
        AgentExecutionError? error = null;
        try
        {
            result = await ExecuteAsync(request, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            error = new AgentExecutionError("runtime_execution_failed", exception.Message);
        }
        if (error is not null)
        {
            yield return new ExecutionFailed(error);
            yield break;
        }
        if (result is null) yield break;
        if (!string.IsNullOrEmpty(result.Output)) yield return new ContentDelta(result.Output);
        if (result.Usage is not null) yield return new UsageUpdated(result.Usage);
        yield return new ExecutionCompleted(result);
    }
}

public interface IAgentRuntimeFactory
{
    string Handler { get; }
    Task<IAgentRuntime> CreateAsync(ExecutableAgentDefinition definition, string revisionId, AgentRuntimeContext context, CancellationToken cancellationToken);
}

public interface IAgentTool
{
    string Id { get; }
    string Name { get; }
    string? Description { get; }
    string? ProviderId { get; }
    ResourceNamespace? Namespace => null;
    ResourceNamespace? ProviderNamespace => null;
    string? ExternalId { get; }
    JsonElement InputSchema { get; }
    JsonElement? OutputSchema { get; }
    bool RequiresApproval { get; }
    RuntimeToolExecutionPolicy? Execution => null;
    ResourceScopeRef? ScopeRef => null;
    Guid? Uid => null;
    long? Generation => null;
    ResourceScopeRef? ProviderScopeRef => null;
    Guid? ProviderUid => null;
    long? ProviderGeneration => null;
}

public sealed record RuntimeToolReference(
    string Id,
    ResourceNamespace Namespace,
    ResourceScopeRef ScopeRef,
    Guid Uid,
    long Generation);

public interface IToolCatalog
{
    ValueTask<IReadOnlyCollection<IAgentTool>> ResolveAsync(IEnumerable<string> toolIds, CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyCollection<IAgentTool>> ResolveAsync(
        IEnumerable<RuntimeToolReference> tools,
        CancellationToken cancellationToken = default) => ResolveAsync(tools.Select(value => value.Id), cancellationToken);
}

public enum ToolExecutionOwnerKind { Unspecified, RuntimeRun, FlowRun, ArtifactService, Console, Mcp }

public sealed record ToolExecutionScope
{
    public ResourceScopeRef? ScopeRef { get; init; }
    public ToolExecutionOwnerKind OwnerKind { get; init; }
    public Guid? TenantId { get; init; }
    public WorkspaceId? WorkspaceId { get; init; }
    public Guid? PrincipalId { get; init; }
    public string? ExecutionId { get; init; }
    public string? FlowStepId { get; init; }
    public string? CorrelationId { get; init; }
    public long? AgentGeneration { get; init; }
    public bool? PersistArguments { get; init; }
}

/// <summary>Core-only identity preserved from the admitted participant through a reviewed relay.</summary>
public sealed record RuntimeQueryDispatch(string? Invocation, ResourceScopeRef? Scope, string? Release, bool Transient)
{
    public Guid? Publication { get; init; }
    public string? Name { get; init; }
    public string? Version { get; init; }
}

public interface IToolDispatchGate
{
    ValueTask<ToolInvocationResult> DispatchAsync(Func<CancellationToken, ValueTask<ToolInvocationResult>> dispatch, CancellationToken ct);
}

public sealed record ToolExecutionContext
{
    [JsonIgnore] public IToolDispatchGate? DispatchGate { get; init; }
    [JsonIgnore] public RuntimeQueryDispatch? QueryDispatch { get; init; }
    [JsonIgnore] public RuntimeBoundToolExposure? BoundExposure { get; init; }
    [JsonIgnore] public RuntimeKnowledgeDataSource? KnowledgeDataSource { get; init; }
    [JsonIgnore] public string? BoundParticipantId { get; init; }
    [JsonIgnore] public string? BoundInvocationId { get; init; }
    [JsonIgnore] public Guid? ContextPreparationId { get; init; }
    [JsonIgnore] public ResourceScopeRef? BoundConsumerScope { get; init; }
    [JsonIgnore] public ExecutionOriginEvidence? VerifiedOrigin { get; init; }
    public ToolInvocationOwner? InvocationOwner { get; init; }
    public bool UsesAuthorityAttemptBudget { get; init; }
    public Guid? AgentTurnAttemptId { get; init; }
    public DateTimeOffset? RunDeadline { get; init; }
    public ResourceScopeRef? ScopeRef { get; init; }
    public IReadOnlyCollection<ResourceReference>? ExposedTools { get; init; }
    public bool TransientPayloads { get; init; }
    public IReadOnlyList<SecretInputReference> SecretInputs { get; init; } = [];
    public bool HasSensitiveArguments { get; init; }
    public bool RedactFailureDetails { get; init; }
    public ToolExecutionOwnerKind OwnerKind { get; init; }
    public required string ToolCallId { get; init; }
    public Guid? ModelToolCallId { get; init; }
    public required string InvocationId { get; init; }
    public required string ToolId { get; init; }
    public ResourceNamespace? ToolNamespace { get; init; }
    public ResourceScopeRef? ToolScopeRef { get; init; }
    public Guid? ToolUid { get; init; }
    public long? ToolGeneration { get; init; }
    public required string ToolName { get; init; }
    public string? ToolProviderId { get; init; }
    public ResourceNamespace? ToolProviderNamespace { get; init; }
    public ResourceScopeRef? ToolProviderScopeRef { get; init; }
    public Guid? ToolProviderUid { get; init; }
    public long? ToolProviderGeneration { get; init; }
    public string? ExternalToolId { get; init; }
    public Guid? TenantId { get; init; }
    public WorkspaceId? WorkspaceId { get; init; }
    public Guid? PrincipalId { get; init; }
    public string? RunId { get; init; }
    public string? FlowStepId { get; init; }
    public string? FlowStepName { get; init; }
    public string? AgentId { get; init; }
    public string? AgentName { get; init; }
    public long? AgentVersion { get; init; }
    public long? AgentGeneration { get; init; }
    public string? AgentRevisionId { get; init; }
    public string? CorrelationId { get; init; }
    public bool? PersistArguments { get; init; }
    public bool? PersistResponse { get; init; }
    public JsonElement? Arguments { get; init; }
}

public sealed record ToolExecutionCaptureOptions
{
    public const int DefaultMaximumArgumentsLength = 16_384;

    public bool PersistArguments { get; init; }
    public int MaximumArgumentsLength { get; init; } = DefaultMaximumArgumentsLength;
    public bool PersistResponses { get; init; }
    public int MaximumResponseLength { get; init; } = 65_536;

    public string? CaptureArguments(JsonElement? arguments, bool? persistArgumentsOverride = null)
    {
        if (!(persistArgumentsOverride ?? PersistArguments)) return null;
        Validate();
        var value = arguments?.GetRawText() ?? "null";
        if (value.Length <= MaximumArgumentsLength) return value;
        const string suffix = "\n… [truncated]";
        return $"{value[..(MaximumArgumentsLength - suffix.Length)]}{suffix}";
    }

    public void Validate()
    {
        if (MaximumArgumentsLength is < 64 or > 1_048_576)
            throw new InvalidOperationException("ToolExecution MaximumArgumentsLength must be between 64 and 1048576 characters.");
        if (MaximumResponseLength is < 64 or > 1_048_576)
            throw new InvalidOperationException("ToolExecution MaximumResponseLength must be between 64 and 1048576 characters.");
    }
}

public sealed record ToolResponseCapture(string Content, int OriginalLength)
{
    public int UnavailableParts { get; init; }
    public bool? TruncatedAtCapture { get; init; }
    public bool IsTruncated => TruncatedAtCapture ?? Content.Length < OriginalLength;

    public static ToolResponseCapture Bounded(string content, int maximumLength)
    {
        var length = Math.Min(content.Length, maximumLength);
        if (length > 0 && char.IsHighSurrogate(content[length - 1])) length--;
        return new(content[..length], content.Length);
    }
}

public interface IToolExecutionPipeline
{
    ValueTask ValidateAsync(ToolExecutionContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromException(new InvalidOperationException("Tool validation is unavailable."));

    ValueTask<JsonElement?> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken = default);

    async ValueTask<ToolInvocationResult> ExecuteDetailedAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default) =>
        new(await ExecuteAsync(context, cancellationToken), null);

    ValueTask<ToolExecutionSimulation> SimulateAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromException<ToolExecutionSimulation>(new InvalidOperationException("Tool execution simulation is not supported."));
}

public sealed record ToolInvocationResult(
    JsonElement? Output,
    IReadOnlyDictionary<string, string>? Receipt);

public sealed record ToolExecutionSimulation(
    IReadOnlyList<ToolExecutionHookEvaluation> GovernanceEvaluations,
    JsonElement? Output = null);

public abstract record ToolExecutionLifecycleEvent(
    ToolExecutionContext Context,
    DateTimeOffset Timestamp);

public sealed record ToolExecutionStarted(
    ToolExecutionContext Context,
    DateTimeOffset Timestamp) : ToolExecutionLifecycleEvent(Context, Timestamp);

public sealed record ToolExecutionGovernanceEvaluated(
    ToolExecutionContext Context,
    DateTimeOffset Timestamp,
    IReadOnlyList<ToolExecutionHookEvaluation> Evaluations) : ToolExecutionLifecycleEvent(Context, Timestamp);

public sealed record ToolExecutionAcquisitionStarted(ToolExecutionContext Context, DateTimeOffset Timestamp,
    string AcquisitionId, string FlowRunId) : ToolExecutionLifecycleEvent(Context, Timestamp);

public sealed record ToolExecutionCompleted(
    ToolExecutionContext Context,
    DateTimeOffset Timestamp,
    TimeSpan Duration) : ToolExecutionLifecycleEvent(Context, Timestamp)
{
    public int? EstimatedResultTokens { get; init; }
    public ToolResponseCapture? Response { get; init; }
    [JsonIgnore] public bool RequiresQuerySource { get; init; }
    [JsonIgnore] public RuntimeQueryCaptureSource? QuerySource { get; init; }
}

public sealed record ToolExecutionFailed(
    ToolExecutionContext Context,
    DateTimeOffset Timestamp,
    TimeSpan Duration,
    string ErrorType,
    string ErrorMessage,
    bool Cancelled) : ToolExecutionLifecycleEvent(Context, Timestamp)
{
    public ToolExecutionFailureKind FailureKind { get; init; } = Cancelled
        ? ToolExecutionFailureKind.Cancelled
        : ToolExecutionFailureKind.Provider;
    public string? ErrorCode { get; init; }
}

public interface IToolExecutionEventSink
{
    ValueTask PublishAsync(ToolExecutionLifecycleEvent executionEvent, CancellationToken cancellationToken = default);
}

public enum ToolExecutionHookDecisionKind { Allow, Deny }
public enum ToolExecutionOutcomeKind { Succeeded, Failed, Cancelled, Denied }
[JsonConverter(typeof(JsonStringEnumConverter<ToolExecutionHookSource>))]
public enum ToolExecutionHookSource { Local, Managed }
[JsonConverter(typeof(JsonStringEnumConverter<ToolExecutionHookEvaluationKind>))]
public enum ToolExecutionHookEvaluationKind { Allowed, Denied, Failed }
[JsonConverter(typeof(JsonStringEnumConverter<ToolExecutionFailureKind>))]
public enum ToolExecutionFailureKind { Provider, Hook, Denied, Cancelled }

public sealed record ToolExecutionHookIdentity(
    string Id,
    int Order,
    ToolExecutionHookSource Source = ToolExecutionHookSource.Local,
    string? ResourceId = null,
    long? ResourceGeneration = null);

public sealed record ToolExecutionHookEvaluation(
    ToolExecutionHookIdentity Hook,
    ToolExecutionHookEvaluationKind Decision,
    string? Code = null);

public sealed record ToolExecutionHookDecision
{
    private ToolExecutionHookDecision(ToolExecutionHookDecisionKind kind, string? code, string? message)
    {
        Kind = kind;
        Code = code;
        Message = message;
    }

    public ToolExecutionHookDecisionKind Kind { get; }
    public string? Code { get; }
    public string? Message { get; }
    public static ToolExecutionHookDecision Allowed { get; } = new(ToolExecutionHookDecisionKind.Allow, null, null);

    public static ToolExecutionHookDecision Deny(string code, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return new(ToolExecutionHookDecisionKind.Deny, code, message);
    }
}

public sealed record ToolExecutionOutcome(
    ToolExecutionOutcomeKind Kind,
    DateTimeOffset Timestamp,
    TimeSpan Duration,
    string? ErrorType = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public interface IToolExecutionHook
{
    string Id { get; }
    int Order => 0;
    ToolExecutionHookIdentity Identity => new(Id, Order);

    ValueTask<ToolExecutionHookDecision> BeforeInvokeAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(ToolExecutionHookDecision.Allowed);

    ValueTask AfterInvokeAsync(
        ToolExecutionContext context,
        ToolExecutionOutcome outcome,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

public interface IToolExecutionHookResolver
{
    ValueTask<IReadOnlyList<IToolExecutionHook>> ResolveAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default);
}

public sealed class EmptyToolExecutionHookResolver : IToolExecutionHookResolver
{
    public static EmptyToolExecutionHookResolver Instance { get; } = new();
    private EmptyToolExecutionHookResolver() { }

    public ValueTask<IReadOnlyList<IToolExecutionHook>> ResolveAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<IToolExecutionHook>>([]);
}

/// <summary>Marks bounded invocation failures that a caller can use to correct a Tool request.</summary>
public interface IPublicToolDiagnostic
{
    string Code { get; }
    string Message { get; }
    bool IsPublicDiagnostic { get; }
}

public sealed class ToolExecutionDeniedException(string hookId, string code, string message) : Exception(message)
{
    public string HookId { get; } = hookId;
    public string Code { get; } = code;
}

public sealed class ToolExecutionHookException(
    string hookId,
    string phase,
    Exception innerException) : Exception($"Tool execution hook '{hookId}' failed during '{phase}'.", innerException)
{
    public string HookId { get; } = hookId;
    public string Phase { get; } = phase;
}

public sealed class UnavailableToolExecutionPipeline : IToolExecutionPipeline
{
    public static UnavailableToolExecutionPipeline Instance { get; } = new();
    private UnavailableToolExecutionPipeline() { }

    public ValueTask<JsonElement?> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromException<JsonElement?>(new InvalidOperationException("No Agentstration Tool Execution Pipeline is configured."));
}

public interface IToolInvoker
{
    ValueTask<JsonElement?> InvokeAsync(ToolExecutionContext context, CancellationToken cancellationToken = default);

    ValueTask ValidateAsync(ToolExecutionContext context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    async ValueTask<ToolInvocationResult> InvokeDetailedAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default) =>
        new(await InvokeAsync(context, cancellationToken), null);

    async ValueTask<ToolInvocationResult> SimulateDetailedAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        await ValidateAsync(context, cancellationToken);
        return await InvokeDetailedAsync(context, cancellationToken);
    }
}

public interface IAgentRouter
{
    Task<AgentRouteResult> SelectAsync(AgentRouteRequest request, IReadOnlyCollection<RoutableAgent> candidates, CancellationToken cancellationToken);
}
