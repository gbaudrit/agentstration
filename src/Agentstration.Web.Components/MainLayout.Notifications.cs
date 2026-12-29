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
    private ElementReference notificationTrigger;
    private ElementReference notificationClose;
    private bool focusNotificationClose;
    private readonly HashSet<(string Scope, Guid Id)> markingNotifications = [];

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
            return DismissNotificationPanelAsync();

        focusNotificationClose = true;
        Notifications.TogglePanel();
        return RefreshNotificationsAsync();
    }

    private Task OpenNotificationReaderAsync(Guid id)
    {
        readingNotificationId = id;
        return MarkNotificationReadAsync(id);
    }

    private void CloseNotificationReader() => readingNotificationId = null;

    private async Task DismissNotificationPanelAsync()
    {
        CloseNotificationPanel();
        await notificationTrigger.FocusAsync(preventScroll: true);
    }

    private void CloseNotificationPanel()
    {
        focusNotificationClose = false;
        CloseNotificationReader();
        Notifications.ClosePanel();
    }

    private Task MoveNotificationReaderAsync(int offset)
    {
        var items = VisibleNotifications.ToList();
        var index = items.FindIndex(item => item.Id == readingNotificationId);
        var destination = index + offset;
        return index >= 0 && destination >= 0 && destination < items.Count
            ? OpenNotificationReaderAsync(items[destination].Id)
            : Task.CompletedTask;
    }

    private async Task MarkNotificationReadAsync(Guid id)
    {
        Notifications.MarkRead(id);
        if (NotificationScope is not { } scope || !ContextState.HasPermission("runs/execute")
            || CurrentInbox?.Items.Any(item => item.Id == id && !item.IsRead) != true
            || !markingNotifications.Add((scope, id)))
            return;

        var token = lifetimeCancellation.Token;
        try
        {
            await NotificationSource.MarkReadAsync(scope, id, token);
            if (scope == NotificationScope && !token.IsCancellationRequested)
                await RefreshNotificationsAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (scope == NotificationScope)
                notificationError = "NotificationMarkReadFailed";
        }
        finally
        {
            markingNotifications.Remove((scope, id));
        }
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
