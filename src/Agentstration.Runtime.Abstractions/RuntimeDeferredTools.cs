using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

public sealed record RuntimeDeferredToolOptions
{
    public const string SectionName = "Agentstration:Runtime:DeferredTools";
    public TimeSpan InitialDispatchDelay { get; init; }
    public bool PreserveToolDefinitionsDuringOutputCorrection { get; init; }
    public TimeSpan ApprovalTimeout { get; init; } = TimeSpan.FromDays(7);
}

public static class RuntimeDeferredToolProtocol
{
    public const int MaximumCalls = 32;
    public const string MaterialVersion = "1.4";
    public const string CheckpointSchema = "maf-deferred-tool/1";
    public const string WorkflowCheckpointSchema = "maf-sequential-deferred-tool/1";
    public const string GraphCheckpointSchema = "maf-graph-deferred-tool/1";
    public const string GraphCorrectionCheckpointSchema = "maf-graph-output-correction/1";
    public const string ContextCheckpointSchema = "context-preparation/1";

    public static bool IsDeferredCheckpoint(string version) => version is CheckpointSchema or WorkflowCheckpointSchema or GraphCheckpointSchema or ContextCheckpointSchema;

    public static string GraphCorrectionCheckpointPrefix(Guid stepId) => $"graph-output-correction/{stepId:N}/";
}

public sealed record RuntimeDeferredToolCall(string ToolId, string CallId, Guid TurnId, Guid TurnAttemptId, JsonElement Arguments);

public sealed record RuntimeDeferredToolDecision(bool Approved, Guid PrincipalId, DateTimeOffset DecidedAt);

public sealed record RuntimeDeferredToolApproval(DateTimeOffset ExpiresAt, RuntimeDeferredToolDecision? Decision = null)
{
    public bool CanAnswer(DateTimeOffset now) => Decision is null && ExpiresAt > now;
}

public sealed record RuntimeToolApprovalInput(Guid Id, string ToolId, DateTimeOffset ExpiresAt, RuntimeDeferredToolDecision? Decision);

public sealed record RuntimeDeferredToolWork(
    Guid Id, string CheckpointId, string ToolId, Guid ToolUid, long ToolGeneration, string CallId,
    Guid TurnId, Guid TurnAttemptId, string? ProtectedArguments, DateTimeOffset CreatedAt,
    Guid? ExecutionId = null, DateTimeOffset? LeaseExpiresAt = null, string? ProtectedResult = null, DateTimeOffset? AvailableAt = null)
{
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(90);
    public DateTimeOffset? DeadlineAt { get; init; }
    public DateTimeOffset? ApprovalRunDeadlineAt { get; init; }
    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromMinutes(15);
    public RuntimeDeferredToolApproval? Approval { get; init; }
    public bool ExpiredWithoutResult { get; init; }
    public string? OutcomeCode { get; init; }
    public bool ReplaySafe { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RetryPolicy? TechnicalRetry { get; init; }
    public bool Deferred { get; init; }
    public string? ParticipantId { get; init; }
    public Guid? StepExecutionId { get; init; }
    public int AttemptNumber { get; init; }
    public string? GraphToolStep { get; init; }
    public string? PreparationRunId { get; init; }
    public string? ContextProviderDigest { get; init; }

    public DateTimeOffset GetDispatchAt()
    {
        if (LeaseExpiresAt is { } lease) return lease;
        if (Approval is { Decision: null } pending) return Earlier(pending.ExpiresAt, ApprovalRunDeadlineAt);
        if (Approval?.Decision is { Approved: false } denied) return denied.DecidedAt;
        return Earlier(Earlier(AvailableAt ?? CreatedAt, ApprovalRunDeadlineAt), DeadlineAt);
    }

    private static DateTimeOffset Earlier(DateTimeOffset first, DateTimeOffset? second) =>
        second is { } deadline && deadline < first ? deadline : first;

    public bool IsEligibleForAttempt(DateTimeOffset now) =>
        ExecutionId is null && (AttemptNumber == 0 || DeadlineAt > now) && !(AvailableAt > now)
            && !(ApprovalRunDeadlineAt <= now)
            && (Approval is null || Approval.Decision is { Approved: true });

    public DateTimeOffset GetToolDeadline(DateTimeOffset dispatchAt)
    {
        var deadline = DeadlineAt ?? dispatchAt + TotalTimeout;
        return ApprovalRunDeadlineAt is { } limit && limit < deadline ? limit : deadline;
    }

    public RuntimeDeferredToolWork? ScheduleRetry(DateTimeOffset now)
    {
        if (!ReplaySafe || ExecutionId is null || ProtectedResult is not null
            || LeaseExpiresAt is not { } lease || lease <= now || DeadlineAt is not { } deadline || TechnicalRetry is not { } policy
            || AttemptNumber < 1 || AttemptNumber > policy.MaximumRetries)
            return null;
        var delay = policy.DelayForRetry(AttemptNumber);
        return delay < deadline - now ? this with { ExecutionId = null, LeaseExpiresAt = null, AvailableAt = now + delay } : null;
    }

    public RuntimeDeferredToolWork ResolveApproval(RuntimeDeferredToolDecision decision) => this with
    {
        Approval = Approval! with { Decision = decision },
        AvailableAt = AvailableAt is { } availableAt && availableAt > decision.DecidedAt ? availableAt : decision.DecidedAt
    };

    public string? GetApprovalFailure(DateTimeOffset now)
    {
        if (Approval is null) return null;
        if (ApprovalRunDeadlineAt <= now) return "deferred_tool_run_timeout";
        if (Approval.Decision is { Approved: false }) return "deferred_tool_approval_denied";
        return Approval.Decision is null && Approval.ExpiresAt <= now ? "deferred_tool_approval_expired" : null;
    }


    public bool CanUpdate(RuntimeDeferredToolWork next, RuntimeAssignmentState state, DateTimeOffset now)
    {
        if (state == RuntimeAssignmentState.WaitingForTool && next.ExecutionId is null)
            return ScheduleRetry(now) == next;
        if (ProtectedArguments is null || ProtectedResult is not null
            || this != (next with
            {
                ExecutionId = ExecutionId,
                DeadlineAt = DeadlineAt,
                AttemptNumber = AttemptNumber,
                LeaseExpiresAt = LeaseExpiresAt,
                ProtectedResult = null,
                OutcomeCode = null,
                ExpiredWithoutResult = false
            }))
            return false;

        if (state == RuntimeAssignmentState.WaitingForTool)
            return IsEligibleForAttempt(now) && next.ExecutionId is not null && next.ExecutionId != ExecutionId
                && next.DeadlineAt == GetToolDeadline(now) && next.AttemptNumber == AttemptNumber + 1 && next.LeaseExpiresAt > now
                && next.ProtectedResult is null && next.OutcomeCode is null && !next.ExpiredWithoutResult;

        if (state != RuntimeAssignmentState.Pending || next.LeaseExpiresAt is not null
            || next.ExecutionId != ExecutionId || next.DeadlineAt != DeadlineAt
            || next.AttemptNumber != AttemptNumber || string.IsNullOrEmpty(next.ProtectedResult))
            return false;
        return next.ExpiredWithoutResult
            ? (LeaseExpiresAt <= now && !IsEligibleForAttempt(now))
                || (ExecutionId is null && (DeadlineAt <= now || GetApprovalFailure(now) is not null))
            : LeaseExpiresAt > now && !(DeadlineAt <= now);
    }
}

public sealed record RuntimeDeferredToolBatch(
    Guid Id, string CheckpointId, IReadOnlyList<RuntimeDeferredToolWork> Calls)
{
    public string? SuspensionProof { get; init; }
    public string? PreparationKey { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public RuntimeDeferredToolWork? Next => PreparationKey is not null && Calls.Any(call => call.OutcomeCode is not null)
        ? null
        : Calls.FirstOrDefault(call => call.ProtectedResult is null);

    public RuntimeDeferredToolBatch Replace(RuntimeDeferredToolWork work) =>
        this with { Calls = Calls.Select(call => call.Id == work.Id ? work : call).ToArray() };

    public RuntimeDeferredToolBatch ClearPayloads() => this with
    {
        Calls = Calls.Select(call => call with { ProtectedArguments = null, ProtectedResult = null, LeaseExpiresAt = null }).ToArray()
    };
}

public static class RuntimeToolInvocationOwnership
{
    public static bool Authorizes(this ToolInvocationOwner owner, RuntimeWorkerAssignment? parent, DateTimeOffset now) =>
        parent is { State: RuntimeAssignmentState.WaitingForTool, CancellationRequestedAt: null, DeferredBatch.Next: { } call }
        && call.Id == owner.ToolCallId && call.ExecutionId == owner.AttemptId && call.LeaseExpiresAt > now
        && !(parent.GetRunDeadline(now) <= now) && owner.ExpiresAt > now;
}

public sealed record RuntimeDeferredToolResult(string CallId, JsonElement Result)
{
    public string? OutcomeCode { get; init; }
}

public sealed record RuntimeGraphToolPin(string StepName, string ToolName, Guid ToolUid, long ToolGeneration,
    Guid ProviderUid, long ProviderGeneration, RuntimeToolExecutionPolicy Policy, bool RequiresApproval);

public sealed record RuntimeGraphAgentToolPin(Guid ToolUid, long ToolGeneration,
    ResourceScopeRef ProviderScope, Guid ProviderUid, long ProviderGeneration);

public sealed record RuntimeGraphAdmission(IReadOnlyDictionary<string, Guid> AgentRevisions,
    IReadOnlyList<RuntimeGraphToolPin> Tools, string? UnsupportedStep = null)
{
    public IReadOnlyList<string> OutputCorrectionSteps { get; init; } = [];
    public IReadOnlyDictionary<string, IReadOnlyList<RuntimeGraphAgentToolPin>> AgentPublications { get; init; }
        = new Dictionary<string, IReadOnlyList<RuntimeGraphAgentToolPin>>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, IReadOnlyList<RuntimeToolReference>> AgentTools { get; init; }
        = new Dictionary<string, IReadOnlyList<RuntimeToolReference>>(StringComparer.Ordinal);
}

public sealed record RuntimeDeferredToolResume(string CheckpointId, IReadOnlyList<RuntimeDeferredToolResult> Results);

public interface IRuntimeDeferredPayloadProtector
{
    string Protect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, JsonElement value);
    JsonElement Unprotect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, string value);
}

public sealed record AgentDeferredToolSession(
    IReadOnlyList<string> ToolIds, JsonElement? Session = null, IReadOnlyList<RuntimeDeferredToolResult>? Results = null);

public sealed record AgentDeferredToolInvocation(string ToolId, string CallId, JsonElement Arguments);

public sealed record AgentDeferredToolSuspension(
    IReadOnlyList<AgentDeferredToolInvocation> Calls, JsonElement Session);
