using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

public sealed record RuntimeDeferredToolOptions
{
    public TimeSpan InitialDispatchDelay { get; init; }
}

public static class RuntimeDeferredToolProtocol
{
    public const int MaximumCalls = 32;
    public const string MaterialVersion = "1.4";
    public const string CheckpointSchema = "maf-deferred-tool/1";
}

public sealed record RuntimeDeferredToolCall(string ToolId, string CallId, Guid TurnId, Guid TurnAttemptId, JsonElement Arguments);

public sealed record RuntimeDeferredToolWork(
    Guid Id, string CheckpointId, string ToolId, Guid ToolUid, long ToolGeneration, string CallId,
    Guid TurnId, Guid TurnAttemptId, string? ProtectedArguments, DateTimeOffset CreatedAt,
    Guid? ExecutionId = null, DateTimeOffset? LeaseExpiresAt = null, string? ProtectedResult = null, DateTimeOffset? AvailableAt = null)
{
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(90);
    public DateTimeOffset? DeadlineAt { get; init; }
    public bool ExpiredWithoutResult { get; init; }
    public string? OutcomeCode { get; init; }
    public bool ReplaySafe { get; init; }
    public int AttemptNumber { get; init; }

    public bool IsEligibleForAttempt(DateTimeOffset now) =>
        !(AvailableAt > now) && !(DeadlineAt <= now)
            && (ExecutionId is null || ReplaySafe && AttemptNumber < 2 && LeaseExpiresAt <= now);


    public bool CanUpdate(RuntimeDeferredToolWork next, RuntimeAssignmentState state, DateTimeOffset now)
    {
        if (ProtectedArguments is null || ProtectedResult is not null
            || this != (next with
            {
                ExecutionId = ExecutionId,
                AttemptNumber = AttemptNumber,
                LeaseExpiresAt = LeaseExpiresAt,
                ProtectedResult = null,
                OutcomeCode = null,
                ExpiredWithoutResult = false
            }))
            return false;

        if (state == RuntimeAssignmentState.WaitingForTool)
            return IsEligibleForAttempt(now) && next.ExecutionId is not null && next.ExecutionId != ExecutionId
                && next.AttemptNumber == AttemptNumber + 1 && next.LeaseExpiresAt > now
                && next.ProtectedResult is null && next.OutcomeCode is null && !next.ExpiredWithoutResult;

        if (state != RuntimeAssignmentState.Pending || next.LeaseExpiresAt is not null
            || next.ExecutionId != ExecutionId || next.AttemptNumber != AttemptNumber || string.IsNullOrEmpty(next.ProtectedResult))
            return false;
        return next.ExpiredWithoutResult
            ? LeaseExpiresAt <= now && !IsEligibleForAttempt(now) || ExecutionId is null && DeadlineAt <= now
            : LeaseExpiresAt > now && !(DeadlineAt <= now);
    }
}

public sealed record RuntimeDeferredToolBatch(
    Guid Id, string CheckpointId, IReadOnlyList<RuntimeDeferredToolWork> Calls)
{
    public string? SuspensionProof { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public RuntimeDeferredToolWork? Next => Calls.FirstOrDefault(call => call.ProtectedResult is null);

    public RuntimeDeferredToolBatch Replace(RuntimeDeferredToolWork work) =>
        this with { Calls = Calls.Select(call => call.Id == work.Id ? work : call).ToArray() };

    public RuntimeDeferredToolBatch ClearPayloads() => this with
    {
        Calls = Calls.Select(call => call with { ProtectedArguments = null, ProtectedResult = null, LeaseExpiresAt = null }).ToArray()
    };
}

public sealed record RuntimeDeferredToolResult(string CallId, JsonElement Result);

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
