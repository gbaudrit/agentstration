using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Agentstration.Api.Contracts;

public sealed record ExecutionComparisonReference(
    [property: Required] string Kind,
    [property: Required, StringLength(48)] string ScopeRef,
    [property: Required, StringLength(64)] string RunId);

public sealed record ExecutionComparisonRequest(
    [property: Required, MinLength(2), MaxLength(ExecutionComparisonRequest.MaxRuns)] IReadOnlyList<ExecutionComparisonReference?> Runs,
    [property: Required, Range(0, ExecutionComparisonRequest.MaxRuns - 1), JsonNumberHandling(JsonNumberHandling.Strict)] int? BaselineIndex)
{
    public const int MaxRuns = 8;
}

public sealed record ExecutionComparison(
    string ApiVersion, int BaselineIndex, IReadOnlyList<ComparedExecution> Runs, IReadOnlyList<ExecutionOverlap> Overlaps);

public sealed record ComparedExecution(
    ExecutionComparisonReference Reference, string DetailHref, ComparedDefinition Definition, string Status,
    DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, decimal? DurationMilliseconds,
    ExecutionComparisonTokens Direct, ExecutionComparisonTokens Inclusive, string InclusiveState, ComparedPreparation Preparation,
    ComparedTools DirectTools, bool HasIncompleteCausalEvidence, bool HasUnknownToolConsumption, bool DependencyReadLimitReached,
    ComparedDirectEvidence DirectEvidence, ExecutionComparisonDeltas? Deltas)
{
    public ExecutionEvidencePage<ComparedDependency> Dependencies { get; init; } = new(0, []);
    public ExecutionEvidencePage<ComparedModelCall> InclusiveCalls { get; init; } = new(0, []);
    public ExecutionEvidencePage<ComparedModelCall> PreparationCalls { get; init; } = new(0, []);
}

public sealed record ComparedDependency(ExecutionComparisonReference Parent, ExecutionComparisonReference Child,
    string Kind, ExecutionComparisonTokens Direct)
{
    public string? ParentStep { get; init; }
}

public sealed record ExecutionLinkQuery(
    [property: Required] ExecutionComparisonReference Run,
    [property: Range(1, 256), JsonNumberHandling(JsonNumberHandling.Strict)] int Page = 1,
    [property: Range(1, 50), JsonNumberHandling(JsonNumberHandling.Strict)] int PageSize = 20,
    [property: StringLength(64)] string? Identifier = null,
    [property: StringLength(256)] string? ParentStep = null,
    [property: RegularExpression("ChildFlow|ToolFlow|KnowledgePreparation")] string? Kind = null);

public sealed record ExecutionLinkPage(string ApiVersion, int Page, int PageSize, bool HasMore, bool Incomplete,
    int ObservedCount, int ObservedFilteredCount, IReadOnlyList<string> ParentSteps, IReadOnlyList<ComparedDependency> Items)
{
    public int? Total => Incomplete ? null : ObservedCount;
    public int? FilteredTotal => Incomplete ? null : ObservedFilteredCount;
}

public sealed record ExecutionComparisonTokens(ComparedTokenMetric Input, ComparedTokenMetric Output, ComparedTokenMetric ProviderTotal,
    int ObservedModelCalls, string ModelCallCoverage)
{
    public bool? ComponentsMatchTotal { get; init; }
}

public sealed record ComparedTokenMetric(long? Value, string Coverage, IReadOnlyList<string> Provenance, int ReportingModelCalls);

public sealed record ComparedTools(int? ObservedCalls, int? ObservedAttempts, string Coverage,
    long? EstimatedResultTokens, int AttemptsWithResultEstimate)
{
    public ExecutionEvidencePage<ComparedTool> Tools { get; init; } = new(0, []);
    public bool MissingDetails { get; init; }
}

public sealed record ComparedTool(string Id, string? Namespace, string Name, int ObservedCalls,
    long? FollowingModelTotalTokens, ExecutionEvidencePage<ComparedToolAttempt> Attempts)
{
    public string? TechnicalId { get; init; }
    public decimal? DirectShare { get; init; }
    public decimal? InclusiveShare { get; init; }
}

public sealed record ComparedToolAttempt(string? Outcome, int? EstimatedResultTokens, ComparedCallTokens? FollowingModelTokens,
    bool SharedModelCall)
{
    public string? CallId { get; init; }
    public Guid? FollowingModelCallId { get; init; }
}

public sealed record ComparedPreparation(ExecutionComparisonTokens Attributed, string EvidenceCoverage,
    bool ObservedReusedPublication, bool ObservedSharedPreparation, bool HasUnknownAttribution,
    IReadOnlyList<ComparedPriorPreparation> PriorObservations);

public sealed record ComparedPriorPreparation(ExecutionComparisonReference Reference, string Kind, ExecutionComparisonTokens ObservedDirect);

public sealed record ComparedDirectEvidence(bool JournalFullyRead, ExecutionEvidencePage<ComparedModel> Models,
    ExecutionEvidencePage<ComparedAgent> Agents, ExecutionEvidencePage<ComparedStep> Steps,
    ExecutionEvidencePage<ComparedModelCall> ModelCalls);

public sealed record ExecutionEvidencePage<T>(int ObservedCount, IReadOnlyList<T> Items);

public sealed record ComparedModel(string? Model, string? ProviderContribution, string? ModelProfile, ExecutionComparisonTokens Tokens);

public sealed record ComparedAgent(string AgentName, Guid? RevisionUid, ExecutionComparisonTokens Tokens);

public sealed record ComparedStep(string? StepName, Guid? StepExecutionId, ExecutionComparisonTokens Tokens);

public sealed record ExecutionComparisonDeltas(ComparedUsageDeltas Direct, ComparedUsageDeltas Inclusive, ComparedUsageDeltas Preparation,
    ExecutionMetricDelta DirectToolCalls, ExecutionMetricDelta DirectToolAttempts, ExecutionMetricDelta DurationMilliseconds);

public sealed record ComparedUsageDeltas(ExecutionMetricDelta Input, ExecutionMetricDelta Output, ExecutionMetricDelta ProviderTotal,
    ExecutionMetricDelta ModelCalls, string ModelBasis, string TokenizerBasis);

public sealed record ExecutionMetricDelta(decimal? Absolute, decimal? RelativePercent, string? Reason);

public sealed record ExecutionOverlap(int FirstIndex, int SecondIndex, int SharedRuns, int SharedModelCalls);


public sealed record ComparedDefinition(string Id, string? Version, string? Namespace, Guid? RevisionUid, string? DefinitionHash,
    string? SnapshotId, long? DraftRevision, Guid? ResourceUid);

public sealed record ComparedModelCall(Guid Id, string? Model, string? ProviderContribution, string? ModelProfile,
    string AgentName, Guid? AgentRevisionUid, string? ParticipantId, string? StepName, Guid? StepExecutionId, Guid? TurnId,
    Guid? TurnAttemptId, DateTimeOffset StartedAt, DateTimeOffset CompletedAt, bool Succeeded, ComparedCallTokens Tokens)
{
    public ExecutionComparisonReference? Source { get; init; }
    public long? CumulativeProviderTotal { get; init; }
    public string CumulativeCoverage { get; init; } = "Unavailable";
    public IReadOnlyList<string> ReceivedToolCallIds { get; init; } = [];
    public bool ReceivedToolCallIdsTruncated { get; init; }
}

public sealed record ComparedCallTokens(long? Input, long? Output, long? Total)
{
    public bool? ComponentsMatchTotal { get; init; }
}
