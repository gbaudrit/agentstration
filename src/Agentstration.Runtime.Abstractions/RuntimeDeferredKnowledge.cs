using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

public sealed record RuntimeDeferredKnowledgeOptions
{
    public const string SectionName = "Agentstration:RuntimeWorker:DeferredKnowledge";
    public bool Enabled { get; init; }
    public TimeSpan TestDelay { get; init; }
}

public sealed record RuntimeDeferredKnowledgeSelection(string Source, string ScopeRef, Guid ToolUid, long ToolGeneration)
{
    public const string Parameter = "deferredKnowledgeQuery";
    public const string MaterialVersion = "1.3";
    public const string CheckpointSchema = "maf-deferred-knowledge/1";

    public static bool IsRequested(RuntimeExecutionOptions execution) => execution.Parameters.ContainsKey(Parameter);

    public static RuntimeDeferredKnowledgeSelection? Read(RuntimeExecutionOptions execution)
    {
        try
        {
            if (execution.Parameters.TryGetValue(Parameter, out var json)
                && json.Deserialize<RuntimeDeferredKnowledgeSelection>(JsonSerializerOptions.Web) is { } selection
                && !string.IsNullOrWhiteSpace(selection.Source) && selection.Source.Length <= 200
                && ResourceScopeRef.TryParse(selection.ScopeRef, out _) && selection.ToolUid != Guid.Empty && selection.ToolGeneration > 0)
                return selection;
        }
        catch (JsonException) { }
        return null;
    }
}

public sealed record RuntimeDeferredToolCall(string ToolId, string CallId, Guid TurnId, Guid TurnAttemptId, JsonElement Arguments);

public sealed record RuntimeDeferredToolWork(
    Guid Id, string CheckpointId, string ToolId, Guid ToolUid, long ToolGeneration, string CallId,
    Guid TurnId, Guid TurnAttemptId, string? ProtectedArguments, DateTimeOffset CreatedAt,
    Guid? ExecutionId = null, DateTimeOffset? LeaseExpiresAt = null, string? ProtectedResult = null, DateTimeOffset? AvailableAt = null)
{
    public bool CanUpdate(RuntimeDeferredToolWork next, RuntimeAssignmentState state, DateTimeOffset now)
    {
        if (ProtectedArguments is null || ProtectedResult is not null || next.ExecutionId is null
            || this != (next with { ExecutionId = ExecutionId, LeaseExpiresAt = LeaseExpiresAt, ProtectedResult = null }))
            return false;
        return state switch
        {
            RuntimeAssignmentState.WaitingForTool => !(AvailableAt > now) && !(LeaseExpiresAt > now) && next.LeaseExpiresAt > now
                && next.ExecutionId != ExecutionId && next.ProtectedResult is null,
            RuntimeAssignmentState.Pending => LeaseExpiresAt > now && next.LeaseExpiresAt is null
                && next.ExecutionId == ExecutionId && !string.IsNullOrEmpty(next.ProtectedResult),
            _ => false
        };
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
