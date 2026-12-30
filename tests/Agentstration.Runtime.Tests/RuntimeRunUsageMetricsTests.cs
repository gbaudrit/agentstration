using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Tests;

[TestClass]
public sealed class RuntimeRunUsageMetricsTests
{
    [TestMethod]
    public void SeparatelyAccountsForAnOlderTurnAndDeduplicatesObservedRounds()
    {
        var oldTurn = Guid.NewGuid();
        var firstTurn = Guid.NewGuid();
        var secondTurn = Guid.NewGuid();
        var measured = Call(firstTurn, new(5, 0, 7));
        var next = Call(secondTurn, new(null, 3, 5));
        var assignment = new RuntimeWorkerAssignment
        {
            Id = new(Guid.NewGuid()),
            WorkspaceId = new(Guid.NewGuid()),
            TargetRunId = "run",
            RuntimeCapability = "runtime",
            RuntimeCapabilityVersion = "1",
            ExecutionMaterialVersion = "1",
            ExecutionMaterialDigest = "digest",
            ExecutionMaterialId = "material",
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
            ExecutionEvents = [Diagnostic(oldTurn, 1, new(13, 2, 20)), Diagnostic(firstTurn, 2, new(5, 0, 7))]
        };

        var metrics = RuntimeRunUsageMetrics.Project([measured, measured, next], assignment);

        Assert.AreEqual(2, metrics.ObservedModelCalls);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, metrics.ModelCallCoverage);
        Assert.AreEqual(new ExecutionTokenMetric(18, ExecutionMetricCoverage.Partial,
            ExecutionTokenEvidence.RecordedAggregate | ExecutionTokenEvidence.ModelCalls, 1), metrics.Input);
        Assert.AreEqual(5L, metrics.Output.Value);
        Assert.AreEqual(32L, metrics.Total.Value);
        Assert.AreEqual(2, metrics.Total.ReportingModelCalls);
        Assert.AreEqual(new AgentExecutionUsage(18, 5, 32), assignment.GetRuntimeRunUsage([measured, measured, next]));

        var unscopedHistoricalObservation = measured with { TurnId = null };
        var ambiguous = RuntimeRunUsageMetrics.Project([unscopedHistoricalObservation], assignment);
        Assert.AreEqual(7L, ambiguous.Total.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Partial, ambiguous.Total.Coverage);
    }

    [TestMethod]
    [DataRow(12)]
    [DataRow(16)]
    public void TurnDiagnosticDoesNotCompleteAMissingCallCounter(int diagnosticTotal)
    {
        var turn = Guid.NewGuid();
        var first = Call(turn, new(5, 0, 12));
        var second = Call(turn, new(7, 3, null)) with { TurnAttemptId = first.TurnAttemptId };
        var assignment = new RuntimeWorkerAssignment
        {
            Id = new(Guid.NewGuid()),
            WorkspaceId = new(Guid.NewGuid()),
            TargetRunId = "run",
            RuntimeCapability = "runtime",
            RuntimeCapabilityVersion = "1",
            ExecutionMaterialVersion = "1",
            ExecutionMaterialDigest = "digest",
            ExecutionMaterialId = "material",
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
            ExecutionEvents = [Diagnostic(turn, 1, new(12, 3, diagnosticTotal))]
        };

        var metrics = RuntimeRunUsageMetrics.Project([first, second], assignment);

        Assert.AreEqual(new ExecutionTokenMetric(diagnosticTotal, ExecutionMetricCoverage.Partial,
            ExecutionTokenEvidence.RecordedAggregate, 1), metrics.Total);
        Assert.AreEqual(new ExecutionTokenMetric(12, ExecutionMetricCoverage.Complete,
            ExecutionTokenEvidence.ModelCalls, 2), metrics.Input);
        Assert.AreEqual(new ExecutionTokenMetric(3, ExecutionMetricCoverage.Complete,
            ExecutionTokenEvidence.ModelCalls, 2), metrics.Output);
        Assert.AreEqual(2, metrics.ObservedModelCalls);
        Assert.AreEqual(ExecutionMetricCoverage.Complete, metrics.ModelCallCoverage);
    }

    [TestMethod]
    public void HistoricalSummaryKeepsReportedFieldsIndependentAndNeverInventsCallCounts()
    {
        var status = new RuntimeRunStatus { State = RuntimeRunState.Succeeded, InputTokens = 0, TotalTokens = 6 };
        var metrics = RuntimeRunUsageMetrics.Project([], null, status);

        Assert.AreEqual(new ExecutionTokenMetric(0, ExecutionMetricCoverage.Partial, ExecutionTokenEvidence.RecordedAggregate, 0), metrics.Input);
        Assert.IsNull(metrics.Output.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, metrics.Output.Coverage);
        Assert.AreEqual(6L, metrics.Total.Value);
        Assert.AreEqual(ExecutionMetricCoverage.Unavailable, metrics.ModelCallCoverage);
    }

    private static RuntimeModelCall Call(Guid turnId, AgentExecutionUsage usage) =>
        new(Guid.NewGuid(), "agent", turnId, DateTimeOffset.UnixEpoch, true, false, false, usage) { TurnAttemptId = Guid.NewGuid() };

    private static RuntimeAssignmentExecutionEvent Diagnostic(Guid turnId, long sequence, AgentExecutionUsage usage) => new()
    {
        EventId = Guid.NewGuid(),
        AttemptEventSequence = sequence,
        Kind = "Diagnostic",
        RunId = "run",
        TurnId = turnId,
        OccurredAt = DateTimeOffset.UnixEpoch,
        Payload = JsonSerializer.SerializeToElement(usage, JsonSerializerOptions.Web)
    };
}
