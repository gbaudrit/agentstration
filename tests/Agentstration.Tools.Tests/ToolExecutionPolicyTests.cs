using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;

namespace Agentstration.Tools.Tests;

[TestClass]
public sealed class ToolExecutionPolicyTests
{
    [TestMethod]
    public void OmittedPolicyDefaultsToImmediateWithBoundedTimeouts()
    {
        var policy = new ToolExecutionPolicy();
        ToolExecutionPolicy.Validate(policy);
        Assert.AreEqual(ToolExecutionMode.Immediate, policy.Mode);
        Assert.AreEqual(TimeSpan.FromSeconds(90), policy.AttemptTimeout);
        Assert.AreEqual(TimeSpan.FromMinutes(15), policy.TotalTimeout);
    }

    [TestMethod]
    [DataRow(0, 10)]
    [DataRow(30, 10)]
    [DataRow(38, 2)]
    [DataRow(40, 0)]
    [DataRow(41, 0)]
    public void AttemptBudgetIsCappedByRemainingTotalTime(int elapsedSeconds, int budgetSeconds)
    {
        var policy = new ToolExecutionPolicy { AttemptTimeout = TimeSpan.FromSeconds(10), TotalTimeout = TimeSpan.FromSeconds(40) };
        Assert.AreEqual(TimeSpan.FromSeconds(budgetSeconds), policy.GetAttemptBudget(TimeSpan.FromSeconds(elapsedSeconds)));
    }

    [TestMethod]
    public void UnknownModeIsRejectedBeforePublication()
    {
        var policy = new ToolExecutionPolicy { Mode = (ToolExecutionMode)42 };
        var error = Assert.ThrowsExactly<ToolDefinitionValidationException>(() => ToolExecutionPolicy.Validate(policy));
        Assert.AreEqual("tool_execution_mode_invalid", error.Code);
    }

    [TestMethod]
    [DataRow(0, 900)]
    [DataRow(901, 1200)]
    [DataRow(45, 44)]
    [DataRow(90, 3601)]
    public void RejectsUnsupportedTimeouts(int attemptSeconds, int totalSeconds)
    {
        var policy = new ToolExecutionPolicy
        {
            AttemptTimeout = TimeSpan.FromSeconds(attemptSeconds),
            TotalTimeout = TimeSpan.FromSeconds(totalSeconds)
        };

        var exception = Assert.Throws<ToolDefinitionValidationException>(() => ToolExecutionPolicy.Validate(policy));
        Assert.AreEqual("tool_definition_timeout_invalid", exception.Code);
    }

    [TestMethod]
    [DataRow(RetryDelayProgression.Fixed, 2, 2, 2)]
    [DataRow(RetryDelayProgression.Linear, 2, 4, 5)]
    [DataRow(RetryDelayProgression.Exponential, 2, 4, 5)]
    public void BackoffUsesItsOwnRetryNumberAndDelayCap(RetryDelayProgression mode, int first, int second, int third)
    {
        var policy = new RetryPolicy
        {
            MaximumRetries = 3,
            InitialDelay = TimeSpan.FromSeconds(2),
            Progression = mode,
            MaximumDelay = TimeSpan.FromSeconds(5)
        };
        Assert.IsTrue(policy.IsValid);
        CollectionAssert.AreEqual(new[] { first, second, third },
            Enumerable.Range(1, 3).Select(index => (int)policy.DelayForRetry(index).TotalSeconds).ToArray());
    }

    [TestMethod]
    public void DeferredTechnicalRetryKeepsItsLogicalInvocationAndDeadline()
    {
        var now = DateTimeOffset.UtcNow;
        var work = new RuntimeDeferredToolWork(Guid.NewGuid(), "checkpoint", "tool", Guid.NewGuid(), 1, "call",
            Guid.NewGuid(), Guid.NewGuid(), "arguments", now.AddSeconds(-5), Guid.NewGuid(), now.AddSeconds(15))
        {
            ReplaySafe = true,
            DeadlineAt = now.AddSeconds(30),
            AttemptNumber = 1,
            TechnicalRetry = new() { MaximumRetries = 1, InitialDelay = TimeSpan.FromSeconds(2) }
        };

        var scheduled = work.ScheduleRetry(now);
        Assert.IsNotNull(scheduled);
        Assert.AreEqual(work.Id, scheduled.Id);
        Assert.AreEqual(work.DeadlineAt, scheduled.DeadlineAt);
        Assert.AreEqual(now.AddSeconds(2), scheduled.AvailableAt);
        Assert.IsFalse(scheduled.IsEligibleForAttempt(now));
        Assert.IsTrue(scheduled.IsEligibleForAttempt(now.AddSeconds(2)));
        Assert.IsNull((work with { ReplaySafe = false }).ScheduleRetry(now));
        Assert.IsNull((work with { AttemptNumber = 2 }).ScheduleRetry(now));
    }
}
