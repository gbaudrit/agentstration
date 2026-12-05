using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Application.Work;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Work;
using Agentstration.Work.Contracts;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task RealtimeDeliversPrivateEventsOnlyToTheAssignedPrincipalInAWorkspace()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "workplace-event-owner");
        var context = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(context);
        var workspaceId = context.Context.WorkspaceId;
        var second = await CreateAccountAsync(owner, workspaceId, "workplace-event-viewer", BuiltInIdentityRoles.Viewer);
        using var viewer = UnredirectedClient(factory);
        await LoginAsync(viewer, "workplace-event-viewer", LocalPassword);

        var ownerToken = await IssueReadTokenAsync(owner, workspaceId);
        var viewerToken = await IssueReadTokenAsync(viewer, workspaceId);
        await using var ownerConnection = Connect(ownerToken);
        await using var viewerConnection = Connect(viewerToken);
        var ownerReceived = FirstMessage(ownerConnection);
        var viewerReceived = FirstMessage(viewerConnection);
        await ownerConnection.StartAsync();
        await viewerConnection.StartAsync();
        await ownerConnection.InvokeAsync("SubscribeAsync", workspaceId.ToString("D"), 0L);
        await viewerConnection.InvokeAsync("SubscribeAsync", workspaceId.ToString("D"), 0L);
        await Assert.ThrowsExactlyAsync<HubException>(() => viewerConnection.InvokeAsync("SubscribeAsync", Guid.NewGuid().ToString("D"), 0L));

        var sink = factory.Services.GetRequiredService<IWorkplaceEventSink>();
        await sink.PublishAsync(context.Context.PrincipalId, Message(workspaceId, "Owner conversation"), default);
        await sink.PublishAsync(second.PrincipalId, Message(workspaceId, "Viewer conversation"), default);

        Assert.AreEqual("Owner conversation", (await ownerReceived.WaitAsync(TimeSpan.FromSeconds(10))).Message.Content);
        Assert.AreEqual("Viewer conversation", (await viewerReceived.WaitAsync(TimeSpan.FromSeconds(10))).Message.Content);

        var repository = factory.Services.GetRequiredService<IWorkplaceRepository>();
        var workspace = new WorkspaceId(workspaceId);
        var interactionId = InteractionId.New();
        var now = DateTimeOffset.UtcNow;
        await repository.CreateInteractionAsync(new WorkplaceInteraction
        {
            Id = interactionId,
            WorkspaceId = workspace,
            OwnerPrincipalId = context.Context.PrincipalId,
            EntryId = new EntryId("fixture"),
            StartedAt = now,
            LastActivityAt = now
        }, default);
        var privateNotification = new WorkNotification
        {
            Id = WorkNotificationId.New(),
            InteractionId = interactionId,
            WorkspaceId = workspace,
            Title = "Private notification",
            Message = "Fixture",
            Kind = WorkNotificationKind.ActionRequired,
            CreatedAt = now
        };
        await repository.CreateNotificationAsync(privateNotification, default);
        var sharedNotification = privateNotification with
        { Id = WorkNotificationId.New(), InteractionId = null, Kind = WorkNotificationKind.Information };
        await repository.CreateNotificationAsync(sharedNotification, default);
        Assert.AreEqual(2, await repository.CountUnreadNotificationsAsync(workspace, context.Context.PrincipalId, default));
        Assert.AreEqual(1, await repository.CountUnreadNotificationsAsync(workspace, second.PrincipalId, default));
        Assert.AreEqual(sharedNotification.Id,
            (await repository.ListNotificationsAsync(workspace, second.PrincipalId, null, default)).Single().Id);
        Assert.IsNull(await repository.GetVisibleNotificationAsync(workspace, second.PrincipalId, privateNotification.Id, default));

        HubConnection Connect(string token) => new HubConnectionBuilder().WithUrl("http://localhost/hubs/workplace", options =>
        {
            options.Transports = HttpTransportType.LongPolling;
            options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
            options.AccessTokenProvider = () => Task.FromResult<string?>(token);
        }).Build();
    }

    private static Task<MessageAddedEvent> FirstMessage(HubConnection connection)
    {
        var received = new TaskCompletionSource<MessageAddedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<MessageAddedEvent>("MessageAdded", value => received.TrySetResult(value));
        return received.Task;
    }

    private static MessageAddedEvent Message(Guid workspaceId, string content)
    {
        var timestamp = DateTimeOffset.UtcNow;
        return new(Guid.NewGuid().ToString("N"), workspaceId, 1, timestamp,
            new ConversationMessage(Guid.NewGuid(), new WorkspaceId(workspaceId), InteractionId.New(), null, ConversationRole.User, content, timestamp));
    }

    private static async Task<string> IssueReadTokenAsync(HttpClient client, Guid workspaceId)
    {
        using var response = await client.PostAsJsonAsync("/api/identity/pat", new
        {
            name = "Workplace events read",
            workspaceId,
            permissions = new[] { AuthorizationPermissions.RunsRead },
            expiresAt = DateTimeOffset.UtcNow.AddDays(1)
        });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("token").GetString()!;
    }
}
