using Agentstration.Runtime.Core;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    public async Task AvailabilitySignalClosesLostWakeWindowAndCoalescesDuplicatePulses()
    {
        var signal = new RuntimeAssignmentAvailabilitySignal();
        var beforePulses = signal.Capture();

        signal.Pulse();
        signal.Pulse();
        await signal.WaitForChangeAsync(beforePulses, Timeout.InfiniteTimeSpan, default).WaitAsync(TimeSpan.FromSeconds(5));

        var afterPulses = signal.Capture();
        var waiting = signal.WaitForChangeAsync(afterPulses, Timeout.InfiniteTimeSpan, default);
        Assert.IsFalse(waiting.IsCompleted, "Previously coalesced wake-ups must not leak into a new wait.");
        signal.Pulse();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
