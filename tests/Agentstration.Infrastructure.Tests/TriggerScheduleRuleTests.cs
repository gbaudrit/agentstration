using Agentstration.Infrastructure.Triggers;
using Agentstration.Resources;
using Agentstration.Triggers;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class TriggerScheduleRuleTests
{
    [TestMethod]
    public void ScheduleCalculatorSupportsOnceIntervalAndCronDeterministically()
    {
        var calculator = new QuartzTriggerScheduleCalculator();
        var after = DateTimeOffset.Parse("2026-08-21T06:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        Assert.AreEqual(after.AddHours(1), calculator.GetNextOccurrence(new() { Type = TriggerScheduleType.Once, At = after.AddHours(1) }, after));
        Assert.AreEqual(after.AddHours(6), calculator.GetNextOccurrence(new() { Type = TriggerScheduleType.Interval, StartAt = after, Every = "PT6H" }, after));
        Assert.AreEqual(DateTimeOffset.Parse("2026-08-24T08:00:00+02:00", System.Globalization.CultureInfo.InvariantCulture),
            calculator.GetNextOccurrence(new() { Type = TriggerScheduleType.Cron, Expression = "0 0 8 ? * MON-FRI", TimeZone = "Europe/Paris" }, after));
    }

    [TestMethod]
    public void ScheduleCalculatorRejectsInvalidCronAndTimeZone()
    {
        var calculator = new QuartzTriggerScheduleCalculator();
        Assert.ThrowsExactly<TriggerValidationException>(() => calculator.Validate(new() { Type = TriggerScheduleType.Cron, Expression = "not cron", TimeZone = "Europe/Paris" }));
        Assert.ThrowsExactly<TriggerValidationException>(() => calculator.Validate(new() { Type = TriggerScheduleType.Cron, Expression = "0 0 8 ? * *", TimeZone = "Not/AZone" }));
    }

    [TestMethod]
    public void ScheduledOccurrenceIdentityIsStablePerTriggerAndInstant()
    {
        var trigger = Resource("stable", true) with { Uid = Guid.NewGuid(), ScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) };
        var at = DateTimeOffset.Parse("2026-08-21T08:00:00+02:00", System.Globalization.CultureInfo.InvariantCulture);
        Assert.AreEqual(TriggerFiringService.DeterministicOccurrenceId(trigger, at), TriggerFiringService.DeterministicOccurrenceId(trigger, at.ToUniversalTime()));
        Assert.AreNotEqual(TriggerFiringService.DeterministicOccurrenceId(trigger, at), TriggerFiringService.DeterministicOccurrenceId(trigger, at.AddHours(1)));
    }

    private static TriggerResource Resource(string name, bool enabled) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = TriggerResourceKinds.Trigger,
        Metadata = new() { Name = name },
        Definition = new()
        {
            DisplayName = name,
            Enabled = enabled,
            Source = new() { Schedule = new() { Type = TriggerScheduleType.Once, At = DateTimeOffset.UnixEpoch } },
            Target = new() { Flow = new() { Name = "test-flow" } }
        }
    };
}
