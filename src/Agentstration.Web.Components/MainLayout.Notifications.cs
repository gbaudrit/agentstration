using Agentstration.Web.Components.Models;
using Agentstration.Web.Components.State;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components;

public partial class MainLayout
{
    private string? loadedNotificationScope;
    private ConsoleNotificationInbox? inbox;
    private long notificationRefreshVersion;
    private bool refreshingNotifications;
    private bool markingNotificationsRead;
    private string? notificationError;
    private string? notificationCategory;
    private Guid? readingNotificationId;

    private string? NotificationScope => !ContextState.IsLoading && ContextState.Error is null
        && ContextMatchesLocation && ContextState.HasPermission("runs/read")
        ? ContextState.Current?.SelectedScopeRef : null;

    private ConsoleNotificationInbox? CurrentInbox =>
        NotificationScope == loadedNotificationScope ? inbox : null;

    private string? CurrentNotificationError =>
        NotificationScope is { } scope && scope == loadedNotificationScope ? notificationError : null;

    private IEnumerable<NotificationItem> VisibleNotifications => Notifications.Items
        .Concat(CurrentInbox?.Items ?? [])
        .Where(item => notificationCategory is null || item.Category == notificationCategory)
        .OrderByDescending(item => item.Timestamp);

    private int UnreadNotifications => Notifications.UnreadCount + (CurrentInbox?.UnreadCount ?? 0);

    private bool CanMarkNotificationsRead => Notifications.UnreadCount > 0
        || ContextState.HasPermission("runs/execute") && CurrentInbox is { UnreadCount: > 0 };

    private Task ToggleNotificationsAsync()
    {
        if (Notifications.IsPanelOpen)
        {
            CloseNotificationPanel();
            return Task.CompletedTask;
        }
        Notifications.TogglePanel();
        return RefreshNotificationsAsync();
    }

    private void OpenNotificationReader(Guid id) => readingNotificationId = id;

    private void CloseNotificationReader() => readingNotificationId = null;

    private void CloseNotificationPanel()
    {
        CloseNotificationReader();
        Notifications.ClosePanel();
    }

    private void MoveNotificationReader(int offset)
    {
        var items = VisibleNotifications.ToList();
        var index = items.FindIndex(item => item.Id == readingNotificationId);
        if (index >= 0 && index + offset >= 0 && index + offset < items.Count)
            readingNotificationId = items[index + offset].Id;
    }

    private Task FilterNotificationsAsync(ChangeEventArgs args)
    {
        CloseNotificationReader();
        notificationCategory = args.Value is string { Length: > 0 } category ? category : null;
        return RefreshNotificationsAsync();
    }

    private void OnNotificationRefreshRequested() => _ = InvokeAsync(RefreshNotificationsAsync);

    private async Task RefreshNotificationsAsync()
    {
        var scope = NotificationScope;
        var version = ++notificationRefreshVersion;
        if (scope != loadedNotificationScope)
        {
            CloseNotificationReader();
            inbox = null;
            notificationCategory = null;
        }
        loadedNotificationScope = scope;
        notificationError = null;
        refreshingNotifications = scope is not null;
        StateHasChanged();
        if (scope is null)
            return;

        var token = lifetimeCancellation.Token;
        try
        {
            var result = await NotificationSource.GetAsync(scope, notificationCategory, token);
            if (!token.IsCancellationRequested && version == notificationRefreshVersion && scope == NotificationScope)
                inbox = result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (version == notificationRefreshVersion && scope == NotificationScope)
                notificationError = "NotificationsLoadFailed";
        }
        finally
        {
            if (!token.IsCancellationRequested && version == notificationRefreshVersion)
            {
                refreshingNotifications = false;
                StateHasChanged();
            }
        }
    }

    private async Task MarkNotificationsReadAsync()
    {
        Notifications.MarkAllRead();
        if (markingNotificationsRead || NotificationScope is not { } scope
            || !ContextState.HasPermission("runs/execute") || CurrentInbox is not { UnreadCount: > 0 })
            return;

        var token = lifetimeCancellation.Token;
        markingNotificationsRead = true;
        try
        {
            await NotificationSource.MarkAllReadAsync(scope, token);
            if (scope == NotificationScope)
                await RefreshNotificationsAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (scope == NotificationScope)
                notificationError = "NotificationsMarkReadFailed";
        }
        finally
        {
            markingNotificationsRead = false;
        }
    }
}
