using Agentstration.Runtime.Core;

namespace Agentstration.Web.Hosting;

internal sealed class RuntimeDeferredToolWorker(
    RuntimeDeferredToolExecutor executor, TimeProvider clock,
    ILogger<RuntimeDeferredToolWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        do
        {
            try { await executor.DrainAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("Deferred Tool reconciliation failed with {FailureType}", exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
