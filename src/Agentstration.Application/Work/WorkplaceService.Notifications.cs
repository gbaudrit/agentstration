using Agentstration.Resources;
using Agentstration.Work;
using Agentstration.Work.Contracts;
using Agentstration.Work.Storage.Abstractions;

namespace Agentstration.Application.Work;

public sealed partial class WorkplaceService
{
    public sealed record DeliverNotificationCommand(
        WorkspaceId WorkspaceId,
        string Title,
        string Message,
        string? ActionUrl = null,
        string? CorrelationId = null,
        string? SourceRunId = null,
        string? SourceStepId = null,
        string? SourceToolCallId = null)
    {
        public string? Category { get; init; }
        public string? Severity { get; init; }
        public WorkNotificationDetails? Details { get; init; }
        public WorkNotificationActor? Sender { get; init; }
        public WorkNotificationActor? InitiatedBy { get; init; }
    }

    public const string NotificationCategoryPattern = "^[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*$";
    public const int MaximumNotificationCategoryLength = 64;
    public const int MaximumNotificationDescriptionLength = 8_000;
    public const int MaximumNotificationInfoCount = 20;
    public const int MaximumNotificationInfoKeyLength = 100;
    public const int MaximumNotificationInfoValueLength = 500;

    public sealed record NotificationDelivery(WorkNotification Notification, bool Recovered);

    public Task<IReadOnlyList<WorkNotification>> ListNotificationsAsync(WorkspaceId workspaceId, bool? unreadOnly, CancellationToken token) => repository.ListNotificationsAsync(workspaceId, unreadOnly, token);

    public async Task<int> UnreadCountAsync(WorkspaceId workspaceId, CancellationToken token) => (await repository.ListNotificationsAsync(workspaceId, true, token)).Count;

    public async Task<WorkNotification> MarkNotificationReadAsync(WorkspaceId workspaceId, WorkNotificationId id, CancellationToken token)
    {
        var notification = await repository.GetNotificationAsync(workspaceId, id, token)
            ?? throw new KeyNotFoundException($"Notification '{id}' was not found.");
        if (notification.ReadAt is not null)
            return notification;

        var updated = notification with { ReadAt = timeProvider.GetUtcNow(), Version = notification.Version + 1 };
        try
        {
            await repository.SaveNotificationAsync(updated, notification.Version, token);
        }
        catch (WorkplaceConcurrencyException)
        {
            if (await repository.GetNotificationAsync(workspaceId, id, token) is { ReadAt: not null } alreadyRead)
                return alreadyRead;
            throw;
        }

        await PublishAsync(new NotificationUpdatedEvent(EventId(), workspaceId.Value, Sequence(), updated.ReadAt.Value, updated), token);
        return updated;
    }

    public async Task MarkAllNotificationsReadAsync(WorkspaceId workspaceId, CancellationToken token) { foreach (var value in await repository.ListNotificationsAsync(workspaceId, true, token)) await MarkNotificationReadAsync(workspaceId, value.Id, token); await PublishAsync(new UnreadNotificationCountChangedEvent(EventId(), workspaceId.Value, Sequence(), timeProvider.GetUtcNow(), 0), token); }

    public async Task<NotificationDelivery> DeliverNotificationAsync(DeliverNotificationCommand command, CancellationToken token)
    {
        command = ValidateNotification(command);
        var id = WorkNotificationId.New();

        var notification = new WorkNotification
        {
            Id = id,
            WorkspaceId = command.WorkspaceId,
            Kind = WorkNotificationKind.Information,
            Title = command.Title,
            Message = command.Message,
            Category = command.Category,
            Severity = command.Severity,
            Details = command.Details,
            Sender = command.Sender,
            InitiatedBy = command.InitiatedBy,
            CreatedAt = timeProvider.GetUtcNow(),
            ActionUrl = command.ActionUrl,
            CorrelationId = command.CorrelationId,
            SourceRunId = command.SourceRunId,
            SourceStepId = command.SourceStepId,
            SourceToolCallId = command.SourceToolCallId
        };
        try
        {
            await repository.CreateNotificationAsync(notification, token);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            var existing = await repository.GetNotificationAsync(command.WorkspaceId, id, token);
            if (existing is not null) return new(existing, true);
            throw;
        }
        await PublishAsync(new NotificationCreatedEvent(EventId(), command.WorkspaceId.Value, Sequence(), notification.CreatedAt, notification), token);
        await PublishAsync(new UnreadNotificationCountChangedEvent(EventId(), command.WorkspaceId.Value, Sequence(), notification.CreatedAt, await UnreadCountAsync(command.WorkspaceId, token)), token);
        return new(notification, false);
    }

    public static DeliverNotificationCommand ValidateNotification(DeliverNotificationCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var title = Required(command.Title, nameof(command.Title), 200);
        var message = Required(command.Message, nameof(command.Message), 4_000);
        if (command.ActionUrl is { Length: > 2_048 }) throw new WorkValidationException("notification_action_url_too_long", "Notification actionUrl cannot exceed 2048 characters.");
        if (command.ActionUrl is { } actionUrl && !IsLocalNotificationActionUrl(actionUrl))
            throw new WorkValidationException("notification_action_url_invalid", "Notification actionUrl must be a local absolute path.");
        if (command.Category is { } category &&
            (category.Length > MaximumNotificationCategoryLength || category != category.Trim() || !NotificationCategoryRegex().IsMatch(category)))
            throw new WorkValidationException("notification_category_invalid", "Notification category must be an identifier of at most 64 characters.");
        var severity = command.Severity?.ToLowerInvariant();
        if (severity is not (null or "info" or "success" or "warning" or "error"))
            throw new WorkValidationException("notification_severity_invalid", "Notification severity must be info, success, warning, or error.");

        WorkNotificationDetails? details = null;
        if (command.Details is { } supplied)
        {
            if (supplied.Infos is { Count: > MaximumNotificationInfoCount })
                throw new WorkValidationException("notification_infos_too_many", "Notification details accept at most 20 information rows.");
            var description = supplied.Description is null ? null
                : Required(supplied.Description, "description", MaximumNotificationDescriptionLength);
            var infos = supplied.Infos?.Select(row =>
            {
                if (row is null)
                    throw new WorkValidationException("notification_info_invalid", "Each information row must contain a key and value.");
                return new WorkNotificationInfo(
                    Required(row.Key, "info key", MaximumNotificationInfoKeyLength),
                    Required(row.Value, "info value", MaximumNotificationInfoValueLength));
            }).ToArray();
            if (description is null && infos is not { Length: > 0 })
                throw new WorkValidationException("notification_details_empty", "Notification details require a description or information rows.");
            details = new(description, infos);
        }

        return command with
        {
            Title = title,
            Message = message,
            Category = command.Category?.ToLowerInvariant(),
            Severity = severity,
            Details = details
        };
    }

    public static bool IsLocalNotificationActionUrl(string url) =>
        url.Length is > 0 and <= 2_048 && url[0] == '/' && !url.StartsWith("//", StringComparison.Ordinal)
        && !url.Contains('\\') && !url.Any(char.IsControl);

    [System.Text.RegularExpressions.GeneratedRegex(NotificationCategoryPattern, System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex NotificationCategoryRegex();

    private async Task CreateNotificationAsync(WorkspaceId workspaceId, WorkNotificationKind kind, string title, string message, InteractionId? interactionId, WorkTaskId? taskId, PendingActionId? actionId, string? url, CancellationToken token)
    {
        var notification = new WorkNotification { Id = WorkNotificationId.New(), WorkspaceId = workspaceId, Kind = kind, Title = title, Message = message, CreatedAt = timeProvider.GetUtcNow(), InteractionId = interactionId, WorkTaskId = taskId, PendingActionId = actionId, ActionUrl = url }; await repository.CreateNotificationAsync(notification, token); await PublishAsync(new NotificationCreatedEvent(EventId(), workspaceId.Value, Sequence(), notification.CreatedAt, notification), token); await PublishAsync(new UnreadNotificationCountChangedEvent(EventId(), workspaceId.Value, Sequence(), notification.CreatedAt, await UnreadCountAsync(workspaceId, token)), token);
    }

    private async Task PublishAsync(WorkplaceEventContract value, CancellationToken token) { foreach (var sink in eventSinks) await sink.PublishAsync(value, token); }

    private long Sequence() => Interlocked.Increment(ref eventSequence);

    private static string EventId() => Guid.NewGuid().ToString("N");

    private static string Required(string value, string name, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new WorkValidationException("notification_field_required", $"Notification {name} is required.");
        value = value.Trim();
        if (value.Length > maximumLength) throw new WorkValidationException("notification_field_too_long", $"Notification {name} cannot exceed {maximumLength} characters.");
        return value;
    }

}

