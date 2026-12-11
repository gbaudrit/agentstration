namespace Agentstration.Resources;

/// <summary>Authority coordinates for a Flow owned by a durable Tool invocation.</summary>
public sealed record ToolInvocationOwner(ResourceScopeRef AssignmentScope, Guid AssignmentId, Guid ToolCallId,
    Guid AttemptId, DateTimeOffset ExpiresAt);
