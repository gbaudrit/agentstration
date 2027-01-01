using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Abstractions;

public enum RuntimeAssignmentTargetKind { RuntimeRun, FlowRun }
public enum RuntimeAssignmentState { Pending, Assigned, Succeeded, Failed, Cancelled, WaitingForTool }
public enum RuntimeAssignmentAttemptState { Active, Succeeded, Failed, Interrupted, Suspended }
public enum RuntimeAssignmentTerminalOutcome { Succeeded, Failed }

public readonly record struct RuntimeAssignmentId(Guid Value);
public readonly record struct RuntimeAssignmentAttemptId(Guid Value);
public readonly record struct RuntimeWorkerId(Guid Value);
public readonly record struct RuntimeWorkerSessionId(Guid Value);

public sealed record RuntimeAssignmentAttempt
{
    public required RuntimeAssignmentAttemptId Id { get; init; }
    public required RuntimeWorkerId WorkerId { get; init; }
    public required RuntimeWorkerSessionId WorkerSessionId { get; init; }
    public required long FencingGeneration { get; init; }
    public required DateTimeOffset AcquiredAt { get; init; }
    public required DateTimeOffset LeaseExpiresAt { get; init; }
    public required DateTimeOffset LastHeartbeatAt { get; init; }
    public required RuntimeAssignmentAttemptState State { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public Guid? TerminalEventId { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ErrorDetails { get; init; }
}

public sealed record RuntimeWorkerAssignment
{
    public bool TransientPayloads { get; init; }
    public string? TransientPayloadTicket { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool TransientPayloadsAvailable { get; init; } = true;
    public required WorkspaceId WorkspaceId { get; init; }
    public ResourceScopeRef? ScopeRef { get; init; }
    public ResourceScopeRef ExecutionScopeRef => ScopeRef ?? ResourceScopeRef.Workspace(WorkspaceId.Value);
    public Guid TenantId { get; init; }
    public required RuntimeAssignmentId Id { get; init; }
    public RuntimeAssignmentTargetKind TargetKind { get; init; } = RuntimeAssignmentTargetKind.RuntimeRun;
    public required string TargetRunId { get; init; }
    public required string RuntimeCapability { get; init; }
    public required string RuntimeCapabilityVersion { get; init; }
    public required string ExecutionMaterialVersion { get; init; }
    public required string ExecutionMaterialId { get; init; }
    public required string ExecutionMaterialDigest { get; init; }
    public RuntimeAssignmentState State { get; init; } = RuntimeAssignmentState.Pending;
    public long FencingGeneration { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? CancellationRequestedAt { get; init; }
    public DateTimeOffset? RunDeadline { get; init; }
    public DateTimeOffset? ApprovalWaitStartedAt { get; init; }
    public TimeSpan ApprovalWaitDuration { get; init; }
    public ToolInvocationOwner? InvocationOwner { get; init; }
    public RuntimeGraphAdmission? GraphAdmission { get; init; }
    public string? TerminationErrorCode { get; init; }
    public IReadOnlyList<RuntimeAssignmentAttempt> Attempts { get; init; } = [];
    public IReadOnlyList<RuntimeAssignmentStepExecution> StepExecutions { get; init; } = [];
    public IReadOnlyList<RuntimeAssignmentTurn> Turns { get; init; } = [];
    public IReadOnlyList<RuntimeAssignmentExecutionEvent> ExecutionEvents { get; init; } = [];
    public IReadOnlyList<RuntimeAssignmentCheckpoint> Checkpoints { get; init; } = [];
    public RuntimeDeferredToolBatch? DeferredBatch { get; init; }
    public IReadOnlyList<string> ChildFlowRunIds { get; init; } = [];
    public RuntimeAssignmentAttempt? CurrentAttempt => Attempts.LastOrDefault();

    public TimeSpan GetApprovalWaitDuration(DateTimeOffset observedAt)
    {
        if (ApprovalWaitStartedAt is not { } startedAt || DeferredBatch?.Next?.Approval is not { } approval)
            return ApprovalWaitDuration;
        var endedAt = observedAt < approval.ExpiresAt ? observedAt : approval.ExpiresAt;
        return endedAt > startedAt ? ApprovalWaitDuration + (endedAt - startedAt) : ApprovalWaitDuration;
    }

    public DateTimeOffset? GetRunDeadline(DateTimeOffset observedAt) => RunDeadline + GetApprovalWaitDuration(observedAt);

    // Advance the clock only when the ordered head changes its approval gate.
    public RuntimeWorkerAssignment WithDeferredToolBatch(RuntimeDeferredToolBatch batch, DateTimeOffset observedAt)
    {
        if (DeferredBatch?.Next?.Id == batch.Next?.Id && DeferredBatch?.Next?.Approval == batch.Next?.Approval)
            return this with { DeferredBatch = batch };
        return this with
        {
            DeferredBatch = batch,
            ApprovalWaitDuration = GetApprovalWaitDuration(observedAt),
            ApprovalWaitStartedAt = InvocationOwner is null && batch.Next is { ApprovalRunDeadlineAt: null, Approval: { } approval }
                && approval.CanAnswer(observedAt) ? observedAt : null
        };
    }

    // An uncertain external effect is terminal before another worker can claim the graph.
    public RuntimeWorkerAssignment WithDeferredToolProgress(RuntimeDeferredToolBatch batch, DateTimeOffset now)
    {
        var next = WithDeferredToolBatch(batch, now) with
        {
            State = batch.Next is null ? RuntimeAssignmentState.Pending : RuntimeAssignmentState.WaitingForTool,
            UpdatedAt = now
        };
        return batch.Calls is [{ GraphToolStep: not null, OutcomeCode: "deferred_tool_outcome_uncertain" }]
            ? next with { State = RuntimeAssignmentState.Failed, TerminationErrorCode = "deferred_tool_outcome_uncertain" }
            : next;
    }

    public bool CanRecoverGraphContinuation(DateTimeOffset now)
    {
        if (TargetKind != RuntimeAssignmentTargetKind.FlowRun || !RuntimeExecutionMaterialVersions.IsDeferredGraph(ExecutionMaterialVersion)
            || CancellationRequestedAt is not null || !(GetRunDeadline(now) > now) || DeferredBatch?.Next is not null
            || StepExecutions.LastOrDefault() is not { } step || step.FlowRunId != TargetRunId)
            return false;

        // The constraint ledger owns recorded model replies, Tool effects and review decisions.
        if (ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection
            && step.StepType == "agent" && GraphAdmission is { UnsupportedStep: null } graph
            && graph.OutputCorrectionSteps.Contains(step.StepDefinitionId, StringComparer.Ordinal))
            return true;

        // A lost worker may have already received a settled explicit Tool result.
        return DeferredBatch is { Calls: [{ GraphToolStep: { } name, ProtectedResult: not null }] } batch
            && step.StepDefinitionId == name
            && Checkpoints.Any(value => value.CheckpointId == batch.CheckpointId
                && value.SchemaVersion == RuntimeDeferredToolProtocol.GraphCheckpointSchema);
    }

    public bool HasGraphCorrectionCheckpoint(Guid? stepId) => stepId is { } id && Checkpoints.Any(value =>
        value.SchemaVersion == RuntimeDeferredToolProtocol.GraphCorrectionCheckpointSchema
        && value.CheckpointId.StartsWith(RuntimeDeferredToolProtocol.GraphCorrectionCheckpointPrefix(id), StringComparison.Ordinal));

    public IReadOnlyDictionary<string, RuntimeAssignmentExecutionEvent> CompletedFlowSteps(string runId,
        IReadOnlyList<RuntimeAssignmentExecutionEvent> pending)
    {
        var steps = StepExecutions.Where(step => step.FlowRunId == runId).ToDictionary(step => step.Id);
        var completed = new Dictionary<string, RuntimeAssignmentExecutionEvent>(StringComparer.Ordinal);
        foreach (var value in ExecutionEvents.Concat(pending))
            if (value.RunId == runId && value.Kind == "StepCompleted" && value.StepExecutionId is { } id
                && steps.TryGetValue(id, out var step))
                completed[step.StepDefinitionId] = value;
        return completed;
    }

    public void ValidateGraphCorrectionCheckpoint(RuntimeAssignmentCheckpoint checkpoint)
    {
        if (ExecutionMaterialVersion != RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection
            || CancellationRequestedAt is not null || DeferredBatch?.Next is not null
            || StepExecutions.LastOrDefault() is not { StepType: "agent" } step
            || !checkpoint.CheckpointId.StartsWith(RuntimeDeferredToolProtocol.GraphCorrectionCheckpointPrefix(step.Id), StringComparison.Ordinal)
            || GraphAdmission is not { UnsupportedStep: null } graph
            || !graph.OutputCorrectionSteps.Contains(step.StepDefinitionId, StringComparer.Ordinal))
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.TerminalConflict, "The assignment cannot save a Graph correction checkpoint.");
    }

    public RuntimeWorkerAssignment WithoutTerminalDeferredToolPayloads()
    {
        // A direct Run is already cancelled while its active attempt winds down.
        if (CancellationRequestedAt is null
            && State is not (RuntimeAssignmentState.Succeeded or RuntimeAssignmentState.Failed or RuntimeAssignmentState.Cancelled))
            return this;

        var checkpoints = Checkpoints.Where(value => value.SchemaVersion != RuntimeDeferredToolProtocol.GraphCorrectionCheckpointSchema
            && value.CheckpointId != DeferredBatch?.CheckpointId).ToArray();
        if (DeferredBatch is not { } batch)
            return checkpoints.Length == Checkpoints.Count ? this : this with { Checkpoints = checkpoints };

        // Cancellation or expiry can win before the result is committed.
        // Preserve the effect identity before dropping the protected payloads.
        if (State is RuntimeAssignmentState.Failed or RuntimeAssignmentState.Cancelled
            && batch.Next is { GraphToolStep: not null, ExecutionId: not null, LeaseExpiresAt: not null } dispatched)
            batch = batch.Replace(dispatched with { OutcomeCode = "deferred_tool_outcome_uncertain" });
        return this with
        {
            TerminationErrorCode = (State is RuntimeAssignmentState.Failed or RuntimeAssignmentState.Cancelled)
                && batch.Calls is [{ GraphToolStep: not null, OutcomeCode: "deferred_tool_outcome_uncertain" }]
                    ? "deferred_tool_outcome_uncertain" : TerminationErrorCode,
            Checkpoints = checkpoints,
            ApprovalWaitDuration = GetApprovalWaitDuration(CancellationRequestedAt ?? UpdatedAt),
            ApprovalWaitStartedAt = null,
            DeferredBatch = batch.ClearPayloads()
        };
    }

    public AgentExecutionUsage? GetRuntimeRunUsage(IEnumerable<RuntimeModelCall>? calls = null)
    {
        var metrics = RuntimeRunUsageMetrics.Project(calls ?? [], this);
        var input = ToStatusTokenCount(metrics.Input.Value);
        var output = ToStatusTokenCount(metrics.Output.Value);
        var total = ToStatusTokenCount(metrics.Total.Value);
        return input is null && output is null && total is null ? null : new(input, output, total);
    }

    private static int? ToStatusTokenCount(long? count) => count is { } value ? (int)Math.Min(int.MaxValue, value) : null;
}

public sealed record StoredRuntimeWorkerAssignment(RuntimeWorkerAssignment Value, string ETag);

public sealed record RuntimeWorkerAssignmentQuery
{
    public WorkspaceId? WorkspaceId { get; init; }
    public ResourceScopeRef? ScopeRef { get; init; }
    public RuntimeWorkerId? WorkerId { get; init; }
    public IReadOnlySet<RuntimeAssignmentState>? States { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 200;
}

public sealed record RuntimeWorkerClaimRequest
{
    // Null admits all assignments; an empty set admits none. Supplied by the server only.
    public IReadOnlySet<RuntimeAssignmentId>? AllowedAssignmentIds { get; init; }
    public required RuntimeAssignmentAttemptId AttemptId { get; init; }
    public required RuntimeWorkerId WorkerId { get; init; }
    public required RuntimeWorkerSessionId WorkerSessionId { get; init; }
    public required string RuntimeCapability { get; init; }
    public required IReadOnlySet<string> RuntimeCapabilityVersions { get; init; }
    public required IReadOnlySet<string> ExecutionMaterialVersions { get; init; }
    public required int MaximumConcurrentAssignments { get; init; }
}

/// <summary>Host-controlled admission of durable assignments, independent of Worker capabilities.</summary>
public interface IRuntimeAssignmentAdmission
{
    IReadOnlySet<RuntimeAssignmentId>? ClaimableAssignmentIds { get; }
}

public sealed record RuntimeAssignmentOwnershipProof
{
    public required WorkspaceId WorkspaceId { get; init; }
    public ResourceScopeRef? ScopeRef { get; init; }
    public ResourceScopeRef ExecutionScopeRef => ScopeRef ?? ResourceScopeRef.Workspace(WorkspaceId.Value);
    public required RuntimeAssignmentId AssignmentId { get; init; }
    public required RuntimeAssignmentAttemptId AttemptId { get; init; }
    public required RuntimeWorkerId WorkerId { get; init; }
    public required RuntimeWorkerSessionId WorkerSessionId { get; init; }
    public required long FencingGeneration { get; init; }
    public required string OwnershipToken { get; init; }
}

public sealed record ClaimedRuntimeWorkerAssignment(
    RuntimeWorkerAssignment Assignment,
    RuntimeAssignmentOwnershipProof Ownership,
    TimeSpan HeartbeatInterval);

public sealed record RuntimeAssignmentHeartbeat(
    RuntimeWorkerAssignment Assignment,
    bool CancellationRequested);

public sealed record RuntimeAssignmentAuthorization(
    RuntimeWorkerAssignment Assignment,
    bool CancellationRequested,
    TimeSpan LeaseRemaining);

public sealed record RuntimeAssignmentTerminalResult(
    RuntimeWorkerAssignment Assignment,
    RuntimeRunState RunState,
    bool IdempotentReplay,
    string? ErrorMessage = null);

public sealed record RuntimeAssignmentStepExecution
{
    public required Guid CommandId { get; init; }
    public required Guid Id { get; init; }
    public required string FlowRunId { get; init; }
    public required string FlowVersion { get; init; }
    public required string FlowDefinitionHash { get; init; }
    public required string StepDefinitionId { get; init; }
    public required string StepName { get; init; }
    public required string StepType { get; init; }
    public required int DefinitionPosition { get; init; }
    public required DateTimeOffset OpenedAt { get; init; }
}

public sealed record RuntimeAssignmentTurn
{
    public required Guid CommandId { get; init; }
    public required Guid Id { get; init; }
    public required Guid AttemptId { get; init; }
    public int AttemptNumber { get; init; } = 1;
    public required string RunId { get; init; }
    public Guid? StepExecutionId { get; init; }
    public string? ParticipantId { get; init; }
    public required DateTimeOffset OpenedAt { get; init; }
}

public enum RuntimeChildFlowFailure { Failed, Cancelled, TimedOut }

public sealed record RuntimeAssignmentExecutionEvent
{
    public static RuntimeChildFlowFailure? ChildFailure(string? status) => status?.ToLowerInvariant() switch
    {
        "failed" => RuntimeChildFlowFailure.Failed,
        "cancelled" => RuntimeChildFlowFailure.Cancelled,
        "timedout" => RuntimeChildFlowFailure.TimedOut,
        _ => null
    };

    public required Guid EventId { get; init; }
    public required long AttemptEventSequence { get; init; }
    public required DateTimeOffset OccurredAt { get; init; }
    public required string Kind { get; init; }
    public required string RunId { get; init; }
    public Guid? StepExecutionId { get; init; }
    public Guid? TurnId { get; init; }
    public Guid? TurnAttemptId { get; init; }
    public Guid? ToolCallId { get; init; }
    public System.Text.Json.JsonElement? Payload { get; init; }
}

public sealed record RuntimeAssignmentEventAppendResult(
    long AcceptedThroughSequence,
    IReadOnlyList<Guid> DuplicateEventIds);

public sealed record RuntimeAssignmentCheckpoint(
    string CheckpointId,
    string SchemaVersion,
    string CompatibilityKey,
    System.Text.Json.JsonElement Payload,
    DateTimeOffset PersistedAt);

public sealed record RuntimeAssignmentTerminalCommand(
    RuntimeAssignmentTerminalOutcome Outcome,
    Guid EventId,
    string? Response = null,
    string? Error = null,
    string? ErrorCode = null,
    string? ErrorDetails = null)
{
    public RuntimeAssignmentExecutionFence? ValidatedExecution { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public JsonElement? ModelResult { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public RuntimeOutputValidation? ValidatedOutputContract { get; init; }

    public RuntimeAssignmentTerminalCommand SanitizeRunContractFailure(string runId, System.Text.Json.JsonSerializerOptions jsonOptions)
    {
        if (Outcome != RuntimeAssignmentTerminalOutcome.Failed
            || ErrorCode is not ("data_contract_violation" or "data_contract_json_invalid"))
            return this;

        var failure = GetRunContractFailure(runId);
        return this with
        {
            Error = ErrorCode == "data_contract_json_invalid"
                ? "The Agent output is not valid JSON."
                : "The Agent output does not match the declared contract.",
            ErrorDetails = failure is null ? null : JsonSerializer.Serialize(failure, jsonOptions)
        };
    }

    public DataContractFailure? GetRunContractFailure(string runId)
    {
        if (Outcome == RuntimeAssignmentTerminalOutcome.Failed
            && ErrorCode is ("data_contract_violation" or "data_contract_json_invalid"))
        {
            return DataContracts.ParseFailure(ErrorDetails) is { Boundary: "agent-output", StepName: "agent" } failure
                && failure.Code == ErrorCode && failure.FlowRunId == runId
                ? SanitizeOutputFailure(failure, runId, ErrorCode) : null;
        }

        return RuntimeToolInputFailure.FromAssignmentFailure(ErrorCode, ErrorDetails);
    }

    private static DataContractFailure SanitizeOutputFailure(DataContractFailure failure, string runId, string code)
    {
        // The worker can report a rule and a value kind. Its free-form text, paths
        // and provenance can contain model output and must not be stored.
        if (code == "data_contract_json_invalid")
            return new("agent-output", "agent:output", "$", "json_syntax", "valid JSON", "invalid JSON text", runId, "agent", code);

        var rule = failure.Rule switch
        {
            "required" or "text_type" or "json_schema_instance_type" or "json_schema_instance_required"
                or "json_schema_instance_additional_property" or "json_schema_instance_enum"
                or "json_schema_instance_length" or "json_schema_instance_items"
                or "json_schema_instance_pattern" or "json_schema_instance_pattern_timeout"
                or "json_schema_instance_format" or "json_schema_instance_minimum" or "json_schema_instance_maximum"
                or "json_schema_instance_exclusive_minimum" or "json_schema_instance_exclusive_maximum" => failure.Rule,
            _ => "schema"
        };
        var kind = failure.Actual.ToLowerInvariant();
        var actual = kind is "object" or "array" or "string" or "number" or "true" or "false" or "null" or "absent"
            ? kind : "invalid";
        return new("agent-output", "agent:output", "$", rule, "value matching the Agent output contract", actual, runId, "agent", code);
    }
}

public sealed record RuntimeAssignmentExecutionFence(int Steps, int Turns, int ChildRuns, int Events)
{
    public static RuntimeAssignmentExecutionFence From(RuntimeWorkerAssignment assignment) =>
        new(assignment.StepExecutions.Count, assignment.Turns.Count, assignment.ChildFlowRunIds.Count, assignment.ExecutionEvents.Count);
}

public static class RuntimeAssignmentErrorCodes
{
    public const string ExecutionSuspended = "assignment_execution_suspended";
    public const string NotOwned = "assignment_not_owned";
    public const string RunDeadlineExpired = "run_deadline_expired";
    public const string LeaseExpired = "assignment_lease_expired";
    public const string FencingRejected = "assignment_fencing_rejected";
    public const string TerminalConflict = "assignment_terminal_conflict";
    public const string InvalidCoordinate = "assignment_invalid_coordinate";
    public const string InvalidEventSequence = "assignment_invalid_event_sequence";
    public const string ReplayConflict = "assignment_replay_conflict";
    public const string LimitExceeded = "assignment_limit_exceeded";
    public const string LeaseTooShort = "assignment_lease_too_short";
    public const string CancellationRequested = "assignment_cancelled";
}

public interface IRuntimeWorkerAssignmentStore
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<StoredRuntimeWorkerAssignment> CreateAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken);
    Task<StoredRuntimeWorkerAssignment?> GetAsync(WorkspaceId workspaceId, RuntimeAssignmentId assignmentId, CancellationToken cancellationToken);
    Task<StoredRuntimeWorkerAssignment?> GetExactAsync(ResourceScopeRef scopeRef, RuntimeAssignmentId assignmentId, CancellationToken cancellationToken) =>
        GetAsync(RequiredWorkspace(scopeRef), assignmentId, cancellationToken);
    Task<StoredRuntimeWorkerAssignment?> GetByTargetAsync(
        WorkspaceId workspaceId,
        RuntimeAssignmentTargetKind targetKind,
        string targetRunId,
        CancellationToken cancellationToken) => Task.FromResult<StoredRuntimeWorkerAssignment?>(null);
    Task<RuntimeAssignmentMetrics?> ReadAssignmentMetricsExactAsync(ResourceScopeRef scopeRef,
        RuntimeAssignmentTargetKind targetKind, string targetRunId, CancellationToken cancellationToken);
    Task<StoredRuntimeWorkerAssignment?> GetByTargetExactAsync(
        ResourceScopeRef scopeRef,
        RuntimeAssignmentTargetKind targetKind,
        string targetRunId,
        CancellationToken cancellationToken) =>
        GetByTargetAsync(RequiredWorkspace(scopeRef), targetKind, targetRunId, cancellationToken);
    Task<IReadOnlyList<StoredRuntimeWorkerAssignment>> ListAsync(
        RuntimeWorkerAssignmentQuery query,
        CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<StoredRuntimeWorkerAssignment>>([]);
    Task<StoredRuntimeWorkerAssignment?> ClaimNextAsync(
        RuntimeWorkerClaimRequest request,
        byte[] ownershipTokenDigest,
        DateTimeOffset acquiredAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken);
    Task<StoredRuntimeWorkerAssignment> RenewAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        DateTimeOffset renewedAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken);
    Task<RuntimeAssignmentAuthorization> ValidateOwnershipAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);
    Task<RuntimeAssignmentStepExecution> OpenStepExecutionAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        RuntimeAssignmentStepExecution step,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);
    Task<RuntimeAssignmentTurn> OpenTurnAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        RuntimeAssignmentTurn turn,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);
    Task RegisterChildFlowAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        string childFlowRunId,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken) => Task.CompletedTask;
    Task<RuntimeAssignmentEventAppendResult> AppendEventsAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        IReadOnlyList<RuntimeAssignmentExecutionEvent> events,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);
    Task StoreCheckpointAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        RuntimeAssignmentCheckpoint checkpoint,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);
    Task<RuntimeAssignmentCheckpoint?> GetCheckpointAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        string checkpointId,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);
    Task SuspendForToolAsync(RuntimeAssignmentOwnershipProof proof, byte[] ownershipTokenDigest,
        RuntimeAssignmentCheckpoint checkpoint, RuntimeDeferredToolBatch batch, DateTimeOffset observedAt,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Deferred Tool suspension is not supported by this store."));
    Task<IReadOnlyList<StoredRuntimeWorkerAssignment>> ListDueDeferredToolsAsync(
        DateTimeOffset now, int take, CancellationToken cancellationToken);
    Task<bool> TryUpdateDeferredToolAsync(StoredRuntimeWorkerAssignment expected, RuntimeDeferredToolWork work,
        RuntimeAssignmentState nextState, DateTimeOffset observedAt, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<bool> TryResolveDeferredApprovalAsync(StoredRuntimeWorkerAssignment expected, Guid workId,
        RuntimeDeferredToolDecision decision, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<StoredRuntimeWorkerAssignment> RequestCancellationAsync(
        WorkspaceId workspaceId,
        RuntimeAssignmentId assignmentId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken);
    Task<StoredRuntimeWorkerAssignment> RequestCancellationExactAsync(
        ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken) =>
        RequestCancellationAsync(RequiredWorkspace(scopeRef), assignmentId, requestedAt, cancellationToken);
    Task<StoredRuntimeWorkerAssignment> RequeueAsync(
        WorkspaceId workspaceId,
        RuntimeAssignmentId assignmentId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken) =>
        Task.FromException<StoredRuntimeWorkerAssignment>(new NotSupportedException("Assignment requeue is not supported by this store."));
    Task<StoredRuntimeWorkerAssignment> RequeueExactAsync(
        ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken) =>
        RequeueAsync(RequiredWorkspace(scopeRef), assignmentId, requestedAt, cancellationToken);
    Task<RuntimeAssignmentTerminalResult> CompleteAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        RuntimeAssignmentTerminalCommand command,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);
    // Explicit durable-Flow recovery only; ordinary suspension requeue keeps its original contract.
    Task<StoredRuntimeWorkerAssignment> RequeueInterruptedFlowExactAsync(ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId, DateTimeOffset requestedAt, CancellationToken cancellationToken) =>
        Task.FromException<StoredRuntimeWorkerAssignment>(new NotSupportedException("Interrupted Flow recovery is not supported by this store."));
    Task<IReadOnlyList<RuntimeAssignmentTerminalResult>> ExpireLeasesAsync(
        DateTimeOffset observedAt,
        int take,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<RuntimeAssignmentTerminalResult>> InterruptSupersededSessionsAsync(
        RuntimeWorkerId workerId,
        RuntimeWorkerSessionId activeSessionId,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);

    private static WorkspaceId RequiredWorkspace(ResourceScopeRef scopeRef) =>
        scopeRef.Kind == ResourceScopeKind.Workspace && scopeRef.TargetId is { } workspaceId
            ? new WorkspaceId(workspaceId)
            : throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.InvalidCoordinate, $"Execution scope '{scopeRef}' is not supported by this store.");
}

public interface IRuntimeAssignmentProjection
{
    Task ProjectEventsAsync(
        RuntimeWorkerAssignment assignment,
        IReadOnlyList<RuntimeAssignmentExecutionEvent> events,
        CancellationToken cancellationToken);

    Task ProjectTerminalAsync(
        RuntimeAssignmentTerminalResult result,
        CancellationToken cancellationToken);
}

public sealed class NullRuntimeAssignmentProjection : IRuntimeAssignmentProjection
{
    public Task ProjectEventsAsync(RuntimeWorkerAssignment assignment,
        IReadOnlyList<RuntimeAssignmentExecutionEvent> events, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task ProjectTerminalAsync(RuntimeAssignmentTerminalResult result,
        CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class RuntimeAssignmentException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
