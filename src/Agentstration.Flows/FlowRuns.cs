using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Secrets.Abstractions;

namespace Agentstration.Flows;

public sealed record FlowRunError(string Code, string Message, string? Details = null)
{
    public FlowFailureOrigin? Origin { get; init; }
}
public sealed record FlowRunScope(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid TenantId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] WorkspaceId WorkspaceId,
    Guid PrincipalId)
{
    [JsonIgnore] public ExecutionDelegationEvidence? Delegation { get; init; }
    public ResourceScopeRef? LogicalScopeRef { get; init; }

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

    public static FlowRunScope Instance(Guid principalId) =>
        new(Guid.Empty, default, principalId);

    public static FlowRunScope Tenant(Guid tenantId, Guid principalId) =>
        new(tenantId, default, principalId);

    public static FlowRunScope Workspace(Guid tenantId, WorkspaceId workspaceId, Guid principalId) =>
        new(tenantId, workspaceId, principalId);
}
public readonly record struct FlowRunKey(ResourceScopeRef ScopeRef, string RunId)
{
    public FlowRunKey(WorkspaceId workspaceId, string runId) : this(ResourceScopeRef.Workspace(workspaceId.Value), runId) { }

    [JsonIgnore]
    public WorkspaceId WorkspaceId => ScopeRef.Kind == ResourceScopeKind.Workspace
        ? new WorkspaceId(ScopeRef.TargetId!.Value)
        : default;
}
[method: JsonConstructor]
public sealed record FlowRunEvent(ResourceScopeRef ScopeRef, string RunId, long Sequence, FlowRunEventType Type, string? StepId, JsonElement? Payload,
    DateTimeOffset Timestamp) : IExecutionCausalEvidenceRecord
{
    [JsonIgnore] public ExecutionCausalEvidence? CausalEvidence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? StepExecutionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ResponseTurnAttemptId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresResponsePresentation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResponseTail { get; init; }
    public bool TransientPayloads { get; init; }
    public string? TransientPayloadTicket { get; init; }
    public FlowRunEvent(WorkspaceId workspaceId, string runId, long sequence, FlowRunEventType type, string? stepId,
        JsonElement? payload, DateTimeOffset timestamp)
        : this(ResourceScopeRef.Workspace(workspaceId.Value), runId, sequence, type, stepId, payload, timestamp) { }

    [JsonIgnore]
    public WorkspaceId WorkspaceId => ScopeRef.Kind == ResourceScopeKind.Workspace
        ? new WorkspaceId(ScopeRef.TargetId!.Value)
        : default;
}
public sealed record FlowStepRunUsage(int? InputTokens = null, int? OutputTokens = null, int? TotalTokens = null)
{
    public ExecutionTokenCounts ToTokenCounts() => new(InputTokens, OutputTokens, TotalTokens);

    public static FlowStepRunUsage? ReadFromStepPayload(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } entry || !entry.TryGetProperty("usage", out var usage)
            || usage.ValueKind != JsonValueKind.Object) return null;
        var counts = new FlowStepRunUsage(Read("inputTokens"), Read("outputTokens"), Read("totalTokens"));
        return counts is { InputTokens: null, OutputTokens: null, TotalTokens: null } ? null : counts;

        int? Read(string field) => usage.TryGetProperty(field, out var property) && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out var count) && count >= 0 ? count : null;
    }
}

public sealed record FlowModelCall(
    Guid Id, string AgentName, Guid? TurnId, DateTimeOffset StartedAt, bool Succeeded,
    bool RequestedTools, bool ReceivedToolResults, FlowStepRunUsage Usage,
    string? Provider = null, string? Model = null)
{
    public Guid? TurnAttemptId { get; init; }
    public Guid? StepExecutionId { get; init; }
    public string? ParticipantId { get; init; }
    public Guid? AgentRevisionUid { get; init; }
    public string? ModelProfile { get; init; }
    public bool HasToolInput { get; init; }
    public bool HasPrompt { get; init; }
    // Null means there is no retained comparison. Zero can still be a partial observation.
    public int? RetainedReplacementCount { get; init; }

    public IReadOnlyList<Guid> ReceivedToolCallIds { get; init; } = [];

    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    public static FlowModelCall? Read(FlowRunEvent entry) =>
        entry is { Type: FlowRunEventType.ModelCallCompleted, Payload.ValueKind: JsonValueKind.Object }
            ? entry.Payload.Value.Deserialize<FlowModelCall>(WireJson)
            : null;
}
public enum FlowRunTokenUsageState { Collecting, Final }
public enum FlowRunTokenUsageCoverage { Complete, Partial, Unavailable }
public sealed record FlowRunTokenUsageTotal(
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens,
    FlowRunTokenUsageCoverage Coverage,
    int ReportedInvocationCount,
    int InvocationCount)
{
    public static FlowRunTokenUsageTotal NoModelCalls { get; } = new(0, 0, 0, FlowRunTokenUsageCoverage.Complete, 0, 0);
}
public sealed record FlowRunTokenUsage(
    FlowRunTokenUsageState State,
    FlowRunTokenUsageTotal Direct,
    FlowRunTokenUsageTotal Inclusive)
{
    private static readonly FlowRunTokenUsageTotal Empty = new(null, null, null,
        FlowRunTokenUsageCoverage.Unavailable, 0, 0);

    public static FlowRunTokenUsage Initial { get; } = new(FlowRunTokenUsageState.Collecting, Empty, Empty);
}
public sealed record FlowStepArtifactReference(
    string ArtifactId,
    string FileName,
    string MediaType,
    string Kind = "staged",
    string? StorageFlowRunId = null,
    string? LocalArtifactId = null);
public sealed record FlowParticipantTurnResult(int Turn, string Content);
public sealed record FlowParticipantResult(
    string ParticipantId,
    IReadOnlyList<FlowParticipantTurnResult> Turns,
    JsonElement Output,
    string AgentResourceId,
    long AgentVersion,
    string ModelProfileResourceId,
    string? Provider,
    IReadOnlyList<string> Tools,
    FlowStepRunUsage? Usage);
public sealed record FlowOrchestrationResult(
    FlowOrchestrationStrategy Strategy,
    JsonElement FinalOutput,
    IReadOnlyList<FlowParticipantResult> Participants);
public sealed record FlowToolRouteResolution(
    string ToolSetName,
    ResourceNamespace ToolSetNamespace,
    string ToolSetVersion,
    string Capability,
    string Route,
    string ToolName,
    ResourceNamespace ToolNamespace,
    Guid ToolUid,
    long ToolGeneration,
    string ProviderName,
    ResourceNamespace ProviderNamespace);
public sealed record FlowOperationProgress(string State, int Attempt, DateTimeOffset UpdatedAt, string? ErrorCode = null)
{
    public string? ErrorMessage { get; init; }
    public int? ProcessedItems { get; init; }
    public int? TotalItems { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OmittedItems { get; init; }
}

public sealed record FlowStepRun
{
    public FlowOperationProgress? OperationProgress { get; init; }
    public FlowProcessAdmission? Process { get; init; }
    public required string StepName { get; init; }
    public required string StepType { get; init; }
    public FlowStepRunStatus Status { get; init; } = FlowStepRunStatus.NotStarted;
    public InvocationDataContracts? Contracts { get; init; }
    public IReadOnlyList<InvocationDataContracts> ArtifactContracts { get; init; } = [];
    public bool MoreArtifactContracts { get; init; }
    public JsonElement? DeclaredInput { get; init; }
    public JsonElement? ResolvedInput { get; init; }
    public JsonElement? Output { get; init; }
    public string? SelectedTransition { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public int Attempt { get; init; }
    public string? AgentResourceId { get; init; }
    public long? AgentVersion { get; init; }
    public string? ModelProfileResourceId { get; init; }
    public string? Provider { get; init; }
    public IReadOnlyList<string> Tools { get; init; } = [];
    public IReadOnlyList<string> Logs { get; init; } = [];
    public FlowStepRunUsage? Usage { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? UsageStepExecutionId { get; init; }
    public FlowRunError? Error { get; init; }
    public string? ChildFlowRunId { get; init; }
    public IReadOnlyList<string> ChildFlowRunIds { get; init; } = [];
    public int? RepeatIteration { get; init; }
    public FlowToolRouteResolution? ToolRoute { get; init; }
    public IReadOnlyList<FlowStepArtifactReference> Artifacts { get; init; } = [];
    public string? ArtifactStorageFlowRunId { get; init; }
}

public sealed record FlowRunParent(string RunId, string StepName);

public sealed record FlowRun : IExecutionOriginRecord
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? FullResponseProcessorIds { get; init; }
    [JsonIgnore] public ExecutionOriginEvidence? VerifiedOrigin { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResourceAddress? ProtectedPayloadOwner { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProtectedPayloadFlowRunId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PayloadRedacted { get; init; }
    public ToolInvocationOwner? ToolInvocationOwner { get; init; }
    public DateTimeOffset? ToolExecutionDeadline { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AuthorityCoordinated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CausalParentStepName { get; init; }
    public bool? PersistToolArguments { get; init; }
    public bool? PersistToolResponses { get; init; }
    public bool PersistModelPrompt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PersistModelInputBeforeReplacement { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ModelInputOverrides? ModelInputOverrides { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, ResourceScopeRef>? CompositionDefinitionUseScopes { get; init; }
    public FlowProcessRunOrigin? ProcessOrigin { get; init; }
    public IReadOnlyList<string>? ReservedDescendantRunIds { get; init; }
    public FlowArtifactProcessingContext? ArtifactProcessing { get; init; }
    public bool TransientPayloads { get; init; }
    public string? TransientPayloadTicket { get; init; }
    [JsonIgnore] public bool TransientPayloadsAvailable { get; init; } = true;
    public FlowCompositionReceipt? Composition { get; init; }
    public IReadOnlyList<SecretInputReference> SecretInputs { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorkspaceId WorkspaceId { get; init; }
    public required string Id { get; init; }
    public required FlowId FlowId { get; init; }
    public required string FlowVersion { get; init; }
    public FlowDefinitionState DefinitionState { get; init; } = FlowDefinitionState.Published;
    public long? DraftRevision { get; init; }
    public string? DefinitionSnapshotId { get; init; }
    public string? DefinitionHash { get; init; }
    public ResourceScopeRef? DefinitionScopeRef { get; init; }
    public string? DeploymentResourceId { get; init; }
    public FlowRunStatus Status { get; init; } = FlowRunStatus.Pending;
    public FlowRunTrigger Trigger { get; init; }
    public string? StartedBy { get; init; }
    public FlowInvocationOrigin? InvocationOrigin { get; init; }
    public string? CallerId { get; init; }
    public string? CausationId { get; init; }
    public string? IdempotencyKey { get; init; }
    public string? CorrelationId { get; init; }
    public string? WorkItemResourceId { get; init; }
    public bool ResolvedFromActiveReference { get; init; }
    public string? ParentFlowRunId { get; init; }
    public string? RootFlowRunId { get; init; }
    public int NestingDepth { get; init; }
    public string? InteractionId { get; init; }
    public string? WorkTaskId { get; init; }
    public string? TriggerMessageId { get; init; }
    public InvocationDataContracts? ContractContext { get; init; }
    public required FlowRunScope Scope { get; init; }
    public ResourceScopeRef ExecutionScopeRef => Scope.ScopeRef;
    public required JsonElement Input { get; init; }
    public JsonElement? Output { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowOutputOutcome? OutputOutcome { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public FlowRunError? Error { get; init; }
    public required FlowVersion DefinitionSnapshot { get; init; }
    public IReadOnlyList<FlowStepRun> Steps { get; init; } = [];
    public FlowRunTokenUsage TokenUsage { get; init; } = FlowRunTokenUsage.Initial;
    public IReadOnlyList<RuntimeExecutionBinding> RuntimeBindings { get; init; } = [];
    public DurableRuntimeStateReference? RuntimeState { get; init; }
    public string? ExecutionLeaseId { get; init; }
    public DateTimeOffset? ExecutionLeaseExpiresAt { get; init; }
}
