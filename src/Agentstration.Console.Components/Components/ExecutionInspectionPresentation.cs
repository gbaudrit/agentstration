namespace Agentstration.Web.Components;

internal static class ExecutionInspectionPresentation
{
    internal static string StatusKey(string value) => value.ToLowerInvariant() switch
    {
        "succeeded" => "Status.Succeeded",
        "failed" => "Status.Failed",
        "cancelled" => "Status.Cancelled",
        "denied" => "Status.Denied",
        "running" or "governed" => "Status.Running",
        "skipped" => "Status.Skipped",
        "notstarted" or "pending" => "Status.NotStarted",
        "timedout" => "Status.TimedOut",
        "waitingforinput" or "waitingforchild" => "Status.Waiting",
        _ => "Unavailable"
    };
}
