using Agentstration.Resources;

namespace Agentstration.Infrastructure.Runtime;

public enum ExecutionRunKind { AgentRun, FlowRun }
public enum ExecutionMetricsState { Collecting, Final }

public readonly record struct ExecutionRunReference(ExecutionRunKind Kind, ResourceScopeRef Scope, string RunId);

public sealed record ExecutedDefinition(string Id, string? Version, string? Namespace, Guid? RevisionUid, string? DefinitionHash,
    string? SnapshotId = null, long? DraftRevision = null, Guid? ResourceUid = null);

public sealed record ExecutionModelUsage(string? Model, string? ProviderContribution, string? ModelProfile, ExecutionTokenMetrics Tokens);

public sealed record ExecutionModelObservation(Guid Id, string? Model, string? ProviderContribution, string? ModelProfile,
    string AgentName, Guid? AgentRevisionUid, string? ParticipantId, string? StepName, Guid? StepExecutionId, Guid? TurnId,
    Guid? TurnAttemptId, DateTimeOffset StartedAt, DateTimeOffset CompletedAt, bool Succeeded, ExecutionTokenCounts Tokens)
{
    internal long Sequence { get; init; }
    internal IReadOnlyList<Guid> ReceivedToolCallIds { get; init; } = [];
}

public sealed record ExecutionToolMetrics(int? ObservedCalls, int? ObservedAttempts, ExecutionMetricCoverage Coverage,
    long? EstimatedResultTokens, int AttemptsWithResultEstimate)
{
    internal IReadOnlyList<ExecutionToolAttempt> Attempts { get; init; } = [];
}

internal enum ToolFact { Snapshot, Started, Intermediate, Finished, Invalid }

internal sealed record ExecutionToolAttempt(string ToolId, string? ToolNamespace, string Name, string CallId, string InvocationId,
    string? StepName, DateTimeOffset ObservedAt, bool Terminal, long Sequence, string? Outcome, int? EstimatedResultTokens)
{
    internal string? LogicalStepName { get; init; } = StepName;
    internal (string? Step, string CallId) LogicalCall => (LogicalStepName, CallId);
    internal ToolFact Fact { get; init; }
    internal int? AttemptNumber { get; init; }
    internal DateTimeOffset? StartedAt { get; init; }
    public Guid? StepExecutionId { get; init; }
    public Guid? ModelToolCallId { get; init; }
    public ExecutionModelObservation? FollowingModelCall { get; init; }
}

public sealed record ExecutionDirectMetrics(ExecutionRunReference Reference, ResourceScopeRef LogicalScope,
    ExecutedDefinition Definition, string Status, ExecutionMetricsState State, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt, TimeSpan? Duration, bool JournalFullyRead, ExecutionTokenMetrics Tokens,
    IReadOnlyList<ExecutionModelUsage> Models, IReadOnlyList<ExecutionModelObservation> ModelCalls, ExecutionToolMetrics Tools);
