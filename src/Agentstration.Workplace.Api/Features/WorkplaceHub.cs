using System.Collections.Concurrent;
using Agentstration.Application.Work;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Work.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace Agentstration.Web.Features.Workplace;

public sealed class WorkplaceHub(ICurrentRequestContext requestContext, IIdentityStore identityStore,
    WorkplaceRealtimeSubscriptions subscriptions) : Hub
{
    public async Task SubscribeAsync(string workspaceId, long afterSequence)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || workspaceId.Length > 512 || afterSequence < 0) throw new HubException("A valid Workspace identifier and sequence are required.");
        var current = await ResolveContextAsync(workspaceId);
        subscriptions.Set(Context.ConnectionId, current);
    }
    public async Task UnsubscribeAsync(string workspaceId)
    {
        _ = await ResolveContextAsync(workspaceId);
        subscriptions.Remove(Context.ConnectionId);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        subscriptions.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
    private async Task<RequestContext> ResolveContextAsync(string value)
    {
        if (!requestContext.IsInitialized) throw new HubException("An authorized Workspace is required.");
        var current = requestContext.Current;
        var workspace = await identityStore.GetWorkspaceAsync(current.TenantId, current.WorkspaceId, Context.ConnectionAborted);
        if (current.PrincipalId == Guid.Empty || workspace?.Status != WorkspaceStatus.Active ||
            (!string.Equals(value, workspace.Name, StringComparison.OrdinalIgnoreCase) &&
             (!Guid.TryParse(value, out var id) || id != workspace.Id)))
            throw new HubException("The requested Workspace is not available to the current context.");
        return current;
    }
}

public sealed class WorkplaceRealtimeSubscriptions
{
    private readonly ConcurrentDictionary<string, RequestContext> subscriptions = new(StringComparer.Ordinal);

    internal void Set(string connectionId, RequestContext context) => subscriptions[connectionId] = context;
    internal void Remove(string connectionId) => subscriptions.TryRemove(connectionId, out _);
    internal IEnumerable<KeyValuePair<string, RequestContext>> Audience(Guid workspaceId, Guid? principalId) =>
        subscriptions.Where(subscription => subscription.Value.WorkspaceId == workspaceId
            && (principalId is null || subscription.Value.PrincipalId == principalId));
}

public sealed class SignalRWorkplaceEventSink(
    IHubContext<WorkplaceHub> hub,
    WorkplaceRealtimeSubscriptions subscriptions,
    IIdentityStore identities,
    Agentstration.Identity.Contracts.IAuthorizationService authorization,
    IPersonalAccessTokenStore tokens,
    TimeProvider timeProvider) : IWorkplaceEventSink
{
    public Task PublishAsync(Guid ownerPrincipalId, WorkplaceEventContract workplaceEvent, CancellationToken cancellationToken) =>
        ownerPrincipalId == Guid.Empty ? Task.CompletedTask
            : DeliverAsync(ownerPrincipalId, workplaceEvent, cancellationToken);

    public Task PublishWorkspaceNotificationAsync(NotificationCreatedEvent notification, CancellationToken cancellationToken)
    {
        var information = notification.Notification;
        if (information.Kind != Agentstration.Work.WorkNotificationKind.Information || information.InteractionId is not null
            || information.WorkTaskId is not null || information.PendingActionId is not null)
            throw new InvalidOperationException("Only unlinked Workspace information can be broadcast.");
        return DeliverAsync(null, notification, cancellationToken);
    }

    private async Task DeliverAsync(Guid? owner, WorkplaceEventContract value, CancellationToken cancellationToken)
    {
        var clients = new List<string>();
        foreach (var subscription in subscriptions.Audience(value.WorkspaceId, owner))
        {
            if (await CanReadAsync(subscription.Value, cancellationToken)) clients.Add(subscription.Key);
            else subscriptions.Remove(subscription.Key);
        }
        if (clients.Count > 0)
            await hub.Clients.Clients(clients).SendAsync(EventName(value), value, cancellationToken);
    }

    private async Task<bool> CanReadAsync(RequestContext context, CancellationToken cancellationToken)
    {
        var workspace = await identities.GetWorkspaceAsync(context.TenantId, context.WorkspaceId, cancellationToken);
        if (workspace?.Status != WorkspaceStatus.Active) return false;
        if (context.Restriction is { } restriction)
        {
            var token = (await tokens.GetCredentialAsync(restriction.PersonalAccessTokenId, cancellationToken))?.Token;
            if (token is null || token.Scope != restriction.Scope || !await PersonalAccessTokenService.IsActiveAsync(tokens, token, timeProvider.GetUtcNow(), cancellationToken)
                || token.PrincipalId != context.PrincipalId || token.WorkspaceId != context.WorkspaceId) return false;
        }
        return await authorization.HasPermissionAsync(context, AuthorizationPermissions.RunsRead, cancellationToken);
    }

    private static string EventName(WorkplaceEventContract value) => value switch
    {
        InteractionUpdatedEvent => "InteractionUpdated",
        MessageAddedEvent => "MessageAdded",
        PendingActionCreatedEvent => "PendingActionCreated",
        PendingActionResolvedEvent => "PendingActionResolved",
        TaskCreatedEvent => "TaskCreated",
        FlowRunStartedEvent => "FlowRunStarted",
        FlowRunCompletedEvent => "FlowRunCompleted",
        TaskStatusChangedEvent => "TaskStatusChanged",
        TaskActivityAddedEvent => "TaskActivityAdded",
        TaskResultAddedEvent => "TaskResultAdded",
        TaskArtifactAddedEvent => "TaskArtifactAdded",
        NotificationCreatedEvent => "NotificationCreated",
        NotificationUpdatedEvent => "NotificationUpdated",
        UnreadNotificationCountChangedEvent => "UnreadNotificationCountChanged",
        _ => throw new NotSupportedException($"Workplace event '{value.GetType().Name}' is not supported.")
    };
}
