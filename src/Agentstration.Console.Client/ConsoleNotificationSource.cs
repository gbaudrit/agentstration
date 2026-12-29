using Agentstration.Resources;
using Agentstration.Web.Components.Models;
using Agentstration.Web.Components.State;
using Agentstration.Work;
using Agentstration.Work.Contracts;

namespace Agentstration.Web.Console;

public sealed class ConsoleNotificationSource(HttpClient httpClient) : IConsoleNotificationSource
{
    public async Task<ConsoleNotificationInbox> GetAsync(string scopeRef, string? category, CancellationToken cancellationToken)
    {
        var path = "api/work/notifications";
        if (category is not null)
            path += $"?category={Uri.EscapeDataString(category)}";
        var response = await ApiResponse.ReadAsync<WorkNotificationInboxResponse>(
            httpClient, path, ResourceScopeRef.Parse(scopeRef), cancellationToken);
        return new ConsoleNotificationInbox(response.Items.Select(item => new NotificationItem(
            item.Id, item.Title, item.Message, item.CreatedAt, Status(item), item.IsRead)
        {
            Category = item.Category,
            ActionUrl = item.ActionUrl,
            Description = item.Details?.Description,
            Infos = item.Details?.Infos?.Select(row => KeyValuePair.Create(row.Key, row.Value)).ToArray() ?? [],
            Sender = item.Sender is { } sender ? new(sender.Kind, sender.DisplayName) { Reference = sender.Reference } : null,
            InitiatedBy = item.InitiatedBy is { } initiator ? new(initiator.Kind, initiator.DisplayName) { Reference = initiator.Reference } : null,
            ExecutionUrl = item.FlowRunId is { } runId
                ? $"/flow-runs/{Uri.EscapeDataString(runId)}?context={Uri.EscapeDataString(scopeRef)}"
                    + (item.FlowStepName is { } step ? $"&step={Uri.EscapeDataString(step)}" : string.Empty)
                : null
        }).ToArray(), response.UnreadCount)
        {
            Categories = response.Categories
        };
    }

    private static UiStatus Status(WorkNotificationInboxItem item) => item.Severity?.ToLowerInvariant() switch
    {
        "info" => UiStatus.Info,
        "success" => UiStatus.Success,
        "warning" => UiStatus.Warning,
        "error" => UiStatus.Danger,
        _ => item.Kind switch
        {
            WorkNotificationKind.ActionRequired => UiStatus.Warning,
            WorkNotificationKind.TaskCompleted => UiStatus.Success,
            WorkNotificationKind.TaskFailed => UiStatus.Danger,
            _ => UiStatus.Info
        }
    };

    public Task MarkReadAsync(string scopeRef, Guid id, CancellationToken cancellationToken) =>
        PostAsync(scopeRef, $"api/work/notifications/{id:D}/read", cancellationToken);

    public Task MarkAllReadAsync(string scopeRef, CancellationToken cancellationToken) =>
        PostAsync(scopeRef, "api/work/notifications/read-all", cancellationToken);

    private async Task PostAsync(string scopeRef, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation(ConsoleContextHeaders.Name, scopeRef);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }
}
