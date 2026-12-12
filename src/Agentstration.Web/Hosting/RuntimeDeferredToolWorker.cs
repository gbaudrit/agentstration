using Agentstration.Runtime.Core;

namespace Agentstration.Web.Hosting;

internal sealed class RuntimeDeferredToolWorker(
    RuntimeDeferredToolExecutor executor, RuntimeAssignmentAvailabilitySignal availability,
    ILogger<RuntimeDeferredToolWorker> logger) : BackgroundService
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
                await availability.WaitForChangeAsync(observed, TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
