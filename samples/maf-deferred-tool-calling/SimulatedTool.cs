using System.Text.Json;

namespace Agentstration.DeferredToolCalling.Poc;

internal static class SimulatedTool
{
    public static async Task<ToolOutcome> ExecuteAsync(PendingCall call, TimeSpan duration, TimeSpan timeout,
        TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(timeout, timeProvider);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        try
        {
            await Task.Delay(duration, timeProvider, execution.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ToolOutcome("cancelled", "The executor was cancelled.");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return new ToolOutcome("timed_out", "The executor exceeded its deadline.");
        }

        var jobName = call.Arguments.ValueKind == JsonValueKind.Object && call.Arguments.TryGetProperty("job", out var job) &&
            job.ValueKind == JsonValueKind.String
                ? job.GetString()
                : null;
        return jobName switch
        {
            DeferredAgent.Job or DeferredAgent.SecondJob => new ToolOutcome("succeeded", $"COMPLETED-{jobName}"),
            _ => new ToolOutcome("error", "Expected job-42 or job-43.")
        };
    }
}
