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

    [TestMethod]
    public async Task AvailabilitySignalReturnsOnExpiryAndPropagatesCancellation()
    {
        var signal = new RuntimeAssignmentAvailabilitySignal();
        var version = signal.Capture();

        await signal.WaitForChangeAsync(version, TimeSpan.Zero, default);
        Assert.AreEqual(version, signal.Capture());

        using var cancellation = new CancellationTokenSource();
        var waiting = signal.WaitForChangeAsync(version, TimeSpan.FromMinutes(1), cancellation.Token);
        Assert.IsFalse(waiting.IsCompleted);
        await cancellation.CancelAsync();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => waiting);
    }
}
