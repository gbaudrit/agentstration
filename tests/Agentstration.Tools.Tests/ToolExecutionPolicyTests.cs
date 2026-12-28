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
}
