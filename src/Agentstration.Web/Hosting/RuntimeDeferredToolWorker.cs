using Agentstration.Runtime.Core;

namespace Agentstration.Web.Hosting;

internal sealed class RuntimeDeferredToolWorker(
    RuntimeDeferredToolExecutor executor, RuntimeAssignmentAvailabilitySignal availability,
    RuntimeDeferredToolWorkerOptions options, ILogger<RuntimeDeferredToolWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var observed = availability.Capture();
                try { await executor.DrainAsync(stoppingToken); }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning("Deferred Tool reconciliation failed with {FailureType}", exception.GetType().Name);
                }
                await availability.WaitForChangeAsync(observed, options.PollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}

internal sealed record RuntimeDeferredToolWorkerOptions
{
    internal const string SectionName = "Agentstration:RuntimeWorker:DeferredTools";

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    internal void Validate()
    {
        if (PollInterval < TimeSpan.FromMilliseconds(1) || PollInterval > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new InvalidOperationException($"{SectionName}:{nameof(PollInterval)} must be between 1 and {uint.MaxValue - 1} milliseconds.");
    }
}
