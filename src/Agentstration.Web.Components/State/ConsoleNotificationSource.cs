using Agentstration.Web.Components.Models;

namespace Agentstration.Web.Components.State;

public sealed record ConsoleNotificationInbox(IReadOnlyList<NotificationItem> Items, int UnreadCount)
{
    public IReadOnlyList<string> Categories { get; init; } = [];
}

public interface IConsoleNotificationSource
{
    Task<ConsoleNotificationInbox> GetAsync(string scopeRef, string? category, CancellationToken cancellationToken);
    Task MarkReadAsync(string scopeRef, Guid id, CancellationToken cancellationToken);
    Task MarkAllReadAsync(string scopeRef, CancellationToken cancellationToken);
}

internal sealed class EmptyConsoleNotificationSource : IConsoleNotificationSource
{
    public Task<ConsoleNotificationInbox> GetAsync(string scopeRef, string? category, CancellationToken cancellationToken) =>
        Task.FromResult(new ConsoleNotificationInbox([], 0));

    public Task MarkReadAsync(string scopeRef, Guid id, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task MarkAllReadAsync(string scopeRef, CancellationToken cancellationToken) => Task.CompletedTask;
}
