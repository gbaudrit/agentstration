using Agentstration.Infrastructure;
using Agentstration.Stores;

namespace Agentstration.Web.Hosting;

internal sealed class StoreRetirementWorker(StoreRetirementService retirement, IInstanceInitializationCoordinator initialization,
    TimeProvider clock, ILogger<StoreRetirementWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!initialization.IsReady) continue;
            try { await retirement.ReconcileExpiredAsync(stoppingToken); }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            { logger.LogError(exception, "Store retention reconciliation could not complete."); }
        }
    }
}
