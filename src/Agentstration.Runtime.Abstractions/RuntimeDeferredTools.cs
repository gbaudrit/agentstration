using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

public sealed record RuntimeDeferredToolOptions
{
    public TimeSpan InitialDispatchDelay { get; init; }
}

public static class RuntimeDeferredToolProtocol
{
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
    public string? SuspensionProof { get; init; }
    public bool ExpiredWithoutResult { get; init; }

    public bool CanUpdate(RuntimeDeferredToolWork next, RuntimeAssignmentState state, DateTimeOffset now)
    {
        if (ProtectedArguments is null || ProtectedResult is not null
            || this != (next with
            {
                ExecutionId = ExecutionId,
                LeaseExpiresAt = LeaseExpiresAt,
                ProtectedResult = null,
                ExpiredWithoutResult = false
            }))
            return false;

        if (state == RuntimeAssignmentState.WaitingForTool)
            return ExecutionId is null && next.ExecutionId is not null && !(AvailableAt > now)
                && !(DeadlineAt <= now) && next.LeaseExpiresAt > now
                && next.ProtectedResult is null && !next.ExpiredWithoutResult;

        if (state != RuntimeAssignmentState.Pending || next.LeaseExpiresAt is not null
            || next.ExecutionId != ExecutionId || string.IsNullOrEmpty(next.ProtectedResult))
            return false;
        return next.ExpiredWithoutResult
            ? LeaseExpiresAt <= now || ExecutionId is null && DeadlineAt <= now
            : LeaseExpiresAt > now && !(DeadlineAt <= now);
    }
}

public sealed record RuntimeDeferredToolResume(string CheckpointId, string CallId, JsonElement Result);

public interface IRuntimeDeferredPayloadProtector
{
    string Protect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, JsonElement value);
    JsonElement Unprotect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, string value);
}

public sealed record AgentDeferredToolSession(string ToolId, JsonElement? Session = null, string? CallId = null, JsonElement? Result = null);

public sealed record AgentDeferredToolSuspension(string ToolId, string CallId, JsonElement Arguments, JsonElement Session);
