using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Web.Hosting;

internal sealed class RuntimeDeferredKnowledgeWorker(
    RuntimeDeferredToolExecutor executor, RuntimeDeferredKnowledgeOptions options, TimeProvider clock,
    ILogger<RuntimeDeferredKnowledgeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        do
        {
            try { await executor.DrainAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("Deferred Knowledge reconciliation failed with {FailureType}", exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
