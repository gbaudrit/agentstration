namespace Agentstration.Web.Components;

public sealed record ExecutionTimingSpan(
    string Id,
    string Label,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    double? RecordedDurationMilliseconds,
    string Status,
    IReadOnlyList<ExecutionTimingSpan> Children);
