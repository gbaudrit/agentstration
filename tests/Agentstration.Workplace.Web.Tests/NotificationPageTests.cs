using System.Net;
using System.Net.Http.Json;
using Agentstration.Resources;
using Agentstration.Web.Components.State;
using Agentstration.Work;
using Agentstration.Work.Contracts;
using Agentstration.Workplace.Client;
using Agentstration.Workplace.Web.Components.Pages;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Workplace.Web.Tests;

[TestClass]
public sealed class NotificationPageTests
{
    private const string Row = "[data-testid=workplace-notification]";
    private const string MarkRead = "[data-testid=workplace-notification-mark-read]";
    private const string MarkAllRead = "[data-testid=workplace-notifications-mark-all-read]";
    private const string Feedback = "[data-testid=workplace-notifications-feedback]";
    private const string RetryRefresh = "[data-testid=workplace-notifications-retry-refresh]";

    [TestMethod]
    public void ReadOnlyNotificationListHasNoUpdateActions()
    {
        using var handler = new NotificationHandler { CanMarkRead = false };
        using var client = Client(handler);
        using var context = RenderContext(client);
        var page = context.Render<Notifications>(parameters => parameters.Add(value => value.WorkspaceName, "personal"));

        page.WaitForElement(Row);
        Assert.IsEmpty(page.FindAll(MarkRead));
        Assert.IsEmpty(page.FindAll(MarkAllRead));
        Assert.AreEqual(0, handler.UpdateCount);
    }

    [TestMethod]
    public async Task FailedNotificationUpdateRetainsRowsAndAllowsAnAuthorizedRetry()
    {
        using var handler = new NotificationHandler { WriteStatus = HttpStatusCode.ServiceUnavailable };
        using var client = Client(handler);
        using var context = RenderContext(client);
        var page = context.Render<Notifications>(parameters => parameters.Add(value => value.WorkspaceName, "personal"));

        await page.WaitForElement(MarkRead).ClickAsync(new MouseEventArgs());
        Assert.AreEqual("false", page.Find(Row).GetAttribute("data-read"));
        Assert.Contains("could not be updated", page.Find(Feedback).TextContent);
        Assert.IsFalse(page.Find(MarkRead).HasAttribute("disabled"));

        handler.WriteStatus = HttpStatusCode.OK;
        await page.Find(MarkRead).ClickAsync(new MouseEventArgs());
        page.WaitForAssertion(() => Assert.AreEqual("true", page.Find(Row).GetAttribute("data-read")));
        Assert.AreEqual(2, handler.UpdateCount);
        Assert.IsEmpty(page.FindAll(Feedback));
    }

    [TestMethod]
    public async Task ReadBackFailureKeepsTheListAndRetryOnlyReloadsIt()
    {
        using var handler = new NotificationHandler();
        using var client = Client(handler);
        using var context = RenderContext(client);
        var page = context.Render<Notifications>(parameters => parameters.Add(value => value.WorkspaceName, "personal"));

        var markAll = page.WaitForElement(MarkAllRead);
        handler.ReadStatus = HttpStatusCode.ServiceUnavailable;
        await markAll.ClickAsync(new MouseEventArgs());
        Assert.IsNotNull(page.Find(Row));
        Assert.IsTrue(page.Find(MarkAllRead).HasAttribute("disabled"));
        Assert.Contains("previous results", page.Find(Feedback).TextContent);

        handler.ReadStatus = HttpStatusCode.OK;
        await page.Find(RetryRefresh).ClickAsync(new MouseEventArgs());
        page.WaitForAssertion(() => Assert.AreEqual("true", page.Find(Row).GetAttribute("data-read")));
        Assert.AreEqual(1, handler.UpdateCount);
        Assert.IsEmpty(page.FindAll(Feedback));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReadingAfterAWriteRefusalUsesTheCurrentWorkspacePermissions(bool canStillRead)
    {
        using var handler = new NotificationHandler { WriteStatus = HttpStatusCode.Forbidden };
        using var client = Client(handler);
        using var context = RenderContext(client);
        var page = context.Render<Notifications>(parameters => parameters.Add(value => value.WorkspaceName, "personal"));

        var markRead = page.WaitForElement(MarkRead);
        handler.CanMarkRead = false;
        handler.ReadStatus = canStillRead ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
        await markRead.ClickAsync(new MouseEventArgs());
        Assert.AreEqual(canStillRead ? 1 : 0, page.FindAll(Row).Count);
        Assert.IsEmpty(page.FindAll(MarkRead));
        Assert.IsEmpty(page.FindAll(MarkAllRead));
    }

    private static HttpClient Client(NotificationHandler handler) => new(handler) { BaseAddress = new Uri("http://localhost/") };

    private static BunitContext RenderContext(HttpClient client)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IWorkplaceApiClient>(new WorkplaceApiClient(client));
        context.Services.AddSingleton<WorkplaceContextState>();
        return context;
    }

    private sealed class NotificationHandler : HttpMessageHandler
    {
        private readonly WorkNotification notification = new()
        {
            Id = WorkNotificationId.New(),
            WorkspaceId = new WorkspaceId(Guid.NewGuid()),
            Kind = WorkNotificationKind.TaskCompleted,
            Title = "Test notification",
            Message = "Retained notification",
            CreatedAt = DateTimeOffset.UnixEpoch
        };
        private bool isRead;

        public bool CanMarkRead { get; set; } = true;
        public HttpStatusCode ReadStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode WriteStatus { get; set; } = HttpStatusCode.OK;
        public int UpdateCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/workspaces/personal")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new WorkplaceWorkspaceResponse(notification.WorkspaceId.Value, "personal", "Personal"))
                });

            if (request.RequestUri.AbsolutePath == "/api/workspaces/personal/notifications" && request.Method == HttpMethod.Get)
            {
                var row = isRead ? notification with { ReadAt = notification.CreatedAt.AddMinutes(1) } : notification;
                return Task.FromResult(new HttpResponseMessage(ReadStatus)
                {
                    Content = JsonContent.Create(new WorkNotificationPageResponse([row]) { CanMarkRead = CanMarkRead })
                });
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.StartsWith("/api/workspaces/personal/notifications/", StringComparison.Ordinal))
            {
                UpdateCount++;
                if (WriteStatus == HttpStatusCode.OK) isRead = true;
                return Task.FromResult(new HttpResponseMessage(WriteStatus));
            }

            throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
        }
    }
}
