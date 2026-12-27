namespace Agentstration.Resources;

public enum ExecutionMetricCoverage { Unavailable, Partial, Complete }

[Flags]
public enum ExecutionTokenEvidence { None = 0, ModelCalls = 1, RecordedAggregate = 2, NoModelCalls = 4 }

public sealed record ExecutionTokenCounts(long? Input, long? Output, long? Total);

public sealed record ExecutionTokenMetric(long? Value, ExecutionMetricCoverage Coverage, ExecutionTokenEvidence Evidence,
    int ReportingModelCalls);

/// <summary>All usable evidence for one disjoint unit of execution.</summary>
public sealed record ExecutionTokenUnit(IReadOnlyList<ExecutionTokenCounts> Calls, ExecutionTokenCounts? Aggregate,
    bool CallsComplete, bool AggregateComplete = false);

public sealed record ExecutionTokenMetrics(ExecutionTokenMetric Input, ExecutionTokenMetric Output, ExecutionTokenMetric Total,
    int ObservedModelCalls, ExecutionMetricCoverage ModelCallCoverage)
{
    public static ExecutionTokenMetrics FromUnits(IReadOnlyList<ExecutionTokenUnit> units)
    {
        var callCount = units.Sum(unit => unit.Calls.Count);
        var coverage = units.Count > 0 && units.All(unit => unit.CallsComplete)
            ? ExecutionMetricCoverage.Complete
            : callCount > 0 ? ExecutionMetricCoverage.Partial : ExecutionMetricCoverage.Unavailable;
        return new(Project(units, counts => counts.Input), Project(units, counts => counts.Output),
            Project(units, counts => counts.Total), callCount, coverage);
    }

    private static ExecutionTokenMetric Project(IReadOnlyList<ExecutionTokenUnit> units, Func<ExecutionTokenCounts, long?> field)
    {
        var metrics = units.Select(unit => Project(unit, field)).ToArray();
        var available = metrics.Where(metric => metric.Value.HasValue).ToArray();
        var coverage = available.Length == 0 ? ExecutionMetricCoverage.Unavailable
            : metrics.All(metric => metric.Coverage == ExecutionMetricCoverage.Complete) ? ExecutionMetricCoverage.Complete
            : ExecutionMetricCoverage.Partial;
        return new(available.Length == 0 ? null : available.Sum(metric => metric.Value!.Value), coverage,
            metrics.Aggregate(ExecutionTokenEvidence.None, (evidence, metric) => evidence | metric.Evidence),
            metrics.Sum(metric => metric.ReportingModelCalls));
    }

    private static ExecutionTokenMetric Project(ExecutionTokenUnit unit, Func<ExecutionTokenCounts, long?> field)
    {
        var reported = unit.Calls.Select(field).OfType<long>().Where(value => value >= 0).ToArray();
        var aggregate = unit.Aggregate is { } recorded && field(recorded) is >= 0 and { } value ? value : (long?)null;
        if (unit.CallsComplete && unit.Calls.Count == 0 && aggregate is null or 0)
            return new(0, ExecutionMetricCoverage.Complete, ExecutionTokenEvidence.NoModelCalls, 0);

        var observed = reported.Length > 0 ? reported.Sum() : (long?)null;
        var detailComplete = unit.CallsComplete && reported.Length == unit.Calls.Count && observed is not null;
        if (aggregate is { } fallback && (observed is null || !detailComplete && fallback >= observed))
        {
            // A completed Turn or step can have aggregated only the counters its calls reported.
            var aggregateComplete = unit.AggregateComplete && reported.Length == unit.Calls.Count;
            return new(fallback, aggregateComplete ? ExecutionMetricCoverage.Complete : ExecutionMetricCoverage.Partial,
                ExecutionTokenEvidence.RecordedAggregate, reported.Length);
        }

        return observed is null
            ? new(null, ExecutionMetricCoverage.Unavailable, ExecutionTokenEvidence.None, 0)
            : new(observed, detailComplete ? ExecutionMetricCoverage.Complete : ExecutionMetricCoverage.Partial,
                ExecutionTokenEvidence.ModelCalls, reported.Length);
    }
}
