using Agentstration.Application.Work;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Work.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace Agentstration.Web.Features.Workplace;

public sealed class WorkplaceHub(ICurrentRequestContext requestContext, IIdentityStore identityStore,
    ILocalSessionValidator sessionValidator, WorkplaceRealtimeSubscriptions subscriptions) : Hub
{
    public async Task SubscribeAsync(string workspaceId, long afterSequence)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || workspaceId.Length > 512 || afterSequence < 0) throw new HubException("A valid Workspace identifier and sequence are required.");
        var current = await ResolveContextAsync(workspaceId);
        var version = Context.User?.FindFirst(ILocalSessionValidator.VersionClaim)?.Value;
        if (Context.User?.HasClaim(claim => claim.Type == ILocalSessionValidator.AccountClaim) == true
            && (string.IsNullOrEmpty(version)
                || !await sessionValidator.IsCurrentAsync(current.PrincipalId, version, Context.ConnectionAborted)))
        {
            Context.Abort();
            throw new HubException("An active local session is required.");
        }
        subscriptions.Set(Context.ConnectionId, new(current, version, Context.Abort));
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

internal sealed record WorkplaceSubscription(RequestContext Context, string? SessionVersion, Action Abort);

public sealed class WorkplaceRealtimeSubscriptions
{
    private readonly Lock sync = new();
    private readonly Dictionary<string, WorkplaceSubscription> connections = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Dictionary<Guid, HashSet<string>>> workspaces = [];

    internal void Set(string connectionId, WorkplaceSubscription subscription)
    {
        lock (sync)
        {
            RemoveCore(connectionId);
            connections.Add(connectionId, subscription);
            var (workspaceId, ownerId) = (subscription.Context.WorkspaceId, subscription.Context.PrincipalId);
            if (!workspaces.TryGetValue(workspaceId, out var owners))
                workspaces.Add(workspaceId, owners = []);
            if (!owners.TryGetValue(ownerId, out var ids))
                owners.Add(ownerId, ids = new(StringComparer.Ordinal));
            ids.Add(connectionId);
        }
    }

    internal bool Remove(string connectionId, WorkplaceSubscription? expected = null)
    {
        lock (sync)
            return (expected is null || ReferenceEquals(expected, connections.GetValueOrDefault(connectionId)))
                && RemoveCore(connectionId);
    }

    internal bool IsCurrent(string connectionId, WorkplaceSubscription expected)
    {
        lock (sync) return ReferenceEquals(expected, connections.GetValueOrDefault(connectionId));
    }

    internal KeyValuePair<string, WorkplaceSubscription>[] Audience(Guid workspaceId, Guid? principalId)
    {
        lock (sync)
        {
            if (!workspaces.TryGetValue(workspaceId, out var owners)) return [];
            IEnumerable<string> ids = principalId is { } id
                ? (owners.TryGetValue(id, out var ownedConnections) ? ownedConnections : [])
                : owners.Values.SelectMany(value => value);
            return ids.Select(id => new KeyValuePair<string, WorkplaceSubscription>(id, connections[id])).ToArray();
        }
    }

    private bool RemoveCore(string connectionId)
    {
        if (!connections.Remove(connectionId, out var subscription)) return false;
        var (workspaceId, ownerId) = (subscription.Context.WorkspaceId, subscription.Context.PrincipalId);
        var owners = workspaces[workspaceId];
        var ids = owners[ownerId];
        ids.Remove(connectionId);
        if (ids.Count == 0) owners.Remove(ownerId);
        if (owners.Count == 0) workspaces.Remove(workspaceId);
        return true;
    }
}

public sealed class SignalRWorkplaceEventSink(
    IHubContext<WorkplaceHub> hub,
    WorkplaceRealtimeSubscriptions subscriptions,
    IIdentityStore identities,
    Agentstration.Identity.Contracts.IAuthorizationService authorization,
    IPersonalAccessTokenStore tokens,
    IScopedAuthorizationService scopedAuthorization,
    ILocalSessionValidator sessionValidator,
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

    private Task DeliverAsync(Guid? owner, WorkplaceEventContract value, CancellationToken cancellationToken)
    {
        var credentials = subscriptions.Audience(value.WorkspaceId, owner).GroupBy(entry =>
            (entry.Value.Context.PrincipalId, entry.Value.Context.Restriction?.PersonalAccessTokenId, entry.Value.SessionVersion));
        return Parallel.ForEachAsync(credentials, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 8 },
            async (group, token) =>
            {
                if (!await CanReadAsync(group.First().Value, token))
                {
                    foreach (var entry in group)
                        if (subscriptions.Remove(entry.Key, entry.Value)) entry.Value.Abort();
                    return;
                }
                var clients = group.Where(entry => subscriptions.IsCurrent(entry.Key, entry.Value)).Select(entry => entry.Key).ToArray();
                if (clients.Length > 0)
                    await hub.Clients.Clients(clients).SendAsync(EventName(value), value, token);
            });
    }

    private async Task<bool> CanReadAsync(WorkplaceSubscription subscription, CancellationToken cancellationToken)
    {
        var context = subscription.Context;
        if (subscription.SessionVersion is { } version
            && !await sessionValidator.IsCurrentAsync(context.PrincipalId, version, cancellationToken)) return false;
        var workspace = await identities.GetWorkspaceAsync(context.TenantId, context.WorkspaceId, cancellationToken);
        if (workspace?.Status != WorkspaceStatus.Active) return false;
        if (context.Restriction is { } restriction)
        {
            var token = (await tokens.GetCredentialAsync(restriction.PersonalAccessTokenId, cancellationToken))?.Token;
            if (token is null || token.Scope != restriction.Scope || !await PersonalAccessTokenService.IsActiveAsync(tokens, scopedAuthorization, token, timeProvider.GetUtcNow(), cancellationToken)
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
