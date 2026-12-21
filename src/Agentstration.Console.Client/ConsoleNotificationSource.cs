using Agentstration.Resources;
using Agentstration.Web.Components.Models;
using Agentstration.Web.Components.State;
using Agentstration.Work;
using Agentstration.Work.Contracts;

namespace Agentstration.Web.Console;

public sealed class ConsoleNotificationSource(HttpClient httpClient) : IConsoleNotificationSource
{
    public async Task<ConsoleNotificationInbox> GetAsync(string scopeRef, CancellationToken cancellationToken)
    {
        var response = await ApiResponse.ReadAsync<WorkNotificationInboxResponse>(
            httpClient, "api/work/notifications", ResourceScopeRef.Parse(scopeRef), cancellationToken);
        return new ConsoleNotificationInbox(response.Items.Select(item => new NotificationItem(
            item.Id, item.Title, item.Message, item.CreatedAt, item.Kind switch
            {
                WorkNotificationKind.ActionRequired => UiStatus.Warning,
                WorkNotificationKind.TaskCompleted => UiStatus.Success,
                WorkNotificationKind.TaskFailed => UiStatus.Danger,
                _ => UiStatus.Info
            }, item.IsRead)).ToArray(), response.UnreadCount);
    }

    public async Task MarkAllReadAsync(string scopeRef, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/work/notifications/read-all");
        request.Headers.TryAddWithoutValidation(ConsoleContextHeaders.Name, scopeRef);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }
}
