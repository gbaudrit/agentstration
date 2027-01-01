using System.Net;
using System.Net.Http.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class PackDeploymentConsoleTests
{
    private static readonly Guid WorkspaceId = Guid.Parse("c5cb125c-5f5e-4454-ae3e-70b952faa18e");
    private static readonly Guid TenantId = Guid.Parse("bc1d4b8e-6b59-40b6-91d2-b9ffe6aa325f");
    private static readonly ResourceScopeRef Workspace = ResourceScopeRef.Workspace(WorkspaceId);
    private static readonly PackIdentity Identity = new("fixtures", "field-notes");

    [TestMethod]
    [DataRow("en-US", "Deployments", "Failed")]
    [DataRow("fr-FR", "Déploiements", "Échouée")]
    public async Task InventoryUsesExactWorkspaceCursorAndGroupsEachInstallationInBothViews(string culture, string title, string failed)
    {
        using var locale = new TestCultureScope(culture);
        var first = Row("notes");
        var second = first with { Deployment = new(Guid.NewGuid(), "search") };
        var last = Row("history") with { Identity = new("fixtures", "other-notes"), ActiveRelease = null, ActiveVariant = null };
        var page = new PackDeploymentInventoryPage([first, second], new(1, 0));
        var next = new PackDeploymentInventoryPage([last], null);
        using var handler = new Handler(path => Read(path.Contains("installationOffset=1&profileOffset=0", StringComparison.Ordinal) ? next : page));
        using var context = Context(handler);
        var cut = context.Render<PackDeployments>();

        Assert.AreEqual(title, cut.Find("h1").TextContent.Trim());
        Assert.HasCount(2, cut.FindAll("[data-testid=pack-deployment-row]"));
        Assert.HasCount(1, cut.FindAll(".pack-deployment-installation"));
        Assert.Contains(failed, cut.Find("[data-testid=pack-deployment-row]").TextContent);
        Assert.Contains("Fixture workspace", cut.Find("[data-testid=pack-deployment-row]").TextContent);
        Assert.Contains("local", cut.Find("[data-testid=pack-deployment-row]").TextContent);
        Assert.AreEqual($"/packs/deployments/fixtures/field-notes/{first.Deployment.Uid:D}?scopeRef={Uri.EscapeDataString(Workspace.Value)}",
            cut.Find(".resource-name-link").GetAttribute("href"));
        Assert.IsNotNull(cut.Find(".resource-name-link").GetAttribute("aria-label"));

        await cut.FindAll(".collection-view-switch button")[1].ClickAsync(new());
        Assert.HasCount(2, cut.FindAll(".collection-card"));
        await cut.FindAll(".collection-pager button")[^1].ClickAsync(new());
        Assert.Contains("history", cut.Find(".collection-card").TextContent);
        Assert.IsTrue(cut.FindAll(".collection-pager button")[^1].HasAttribute("disabled"));
        await cut.FindAll(".collection-pager button")[0].ClickAsync(new());
        Assert.HasCount(2, cut.FindAll(".collection-card"));
        Assert.AreEqual(3, handler.DeploymentRequests);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task DetailsSeparateEffectsAndCheckHistoryPermissionBeforeCreatingALink(bool platformAdmin, bool matchingHistory)
    {
        var row = Row("notes");
        var borrowed = new PackDeploymentNativeReference(ResourceScopeRef.Tenant(TenantId), default, "ModelProfile", "shared-model", Guid.NewGuid(), 2, null);
        var owned = borrowed with { Owner = Workspace, Kind = "Parameter", Name = "stable-setting", Uid = Guid.NewGuid() };
        var partial = owned with { Name = "tentative-setting", Uid = Guid.NewGuid() };
        var applicationId = row.LatestAttempt!.ApplicationId.ToString("N");
        var partialRemoval = Guid.NewGuid();
        var foreignRemoval = Guid.NewGuid();
        var inventory = new PackDeploymentInventoryDetails(row, [owned], [borrowed], [new(PackDeploymentEffectKind.Managed, partial)])
        { RemovalApplicationIds = [partialRemoval, foreignRemoval] };
        using var handler = new Handler(path =>
        {
            if (path.StartsWith("/api/bootstrap/scoped-applications/", StringComparison.Ordinal))
            {
                if (path.Contains(partialRemoval.ToString("D"), StringComparison.Ordinal))
                    return Read(new ScopedBootstrapApplication(partialRemoval, partialRemoval, Workspace, BootstrapApplicationSource.Manual,
                        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, BootstrapApplicationStatus.PartiallyApplied, [], [], []));
                if (path.Contains(foreignRemoval.ToString("D"), StringComparison.Ordinal))
                    return Read(new ScopedBootstrapApplication(foreignRemoval, foreignRemoval, ResourceScopeRef.Tenant(TenantId), BootstrapApplicationSource.Manual,
                        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, BootstrapApplicationStatus.PartiallyApplied, [], [], []));
                var id = row.LatestAttempt.ApplicationId;
                return matchingHistory
                    ? Read(new ScopedBootstrapApplication(id, id, Workspace, BootstrapApplicationSource.Manual,
                        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, BootstrapApplicationStatus.Failed, [], [], []))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path.StartsWith("/api/bootstrap/applications/", StringComparison.Ordinal))
                return Read(new BootstrapApplicationResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = "BootstrapApplication",
                    ScopeRef = ResourceScopeRef.Tenant(TenantId),
                    Metadata = new() { Name = applicationId }
                });
            return Read(inventory);
        });
        var provider = new ContextProvider { PlatformAdmin = platformAdmin };
        using var context = Context(handler, provider);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/packs/deployments/{Identity.Publisher}/{Identity.Name}/{row.Deployment.Uid:D}?scopeRef={Uri.EscapeDataString(Workspace.Value)}");
        var cut = context.Render<PackDeploymentDetails>(parameters => parameters
            .Add(component => component.Publisher, Identity.Publisher).Add(component => component.PackName, Identity.Name)
            .Add(component => component.DeploymentUid, row.Deployment.Uid));

        Assert.Contains("stable-setting", cut.Markup);
        Assert.Contains("Inherited", cut.Markup);
        Assert.Contains("Fixture tenant", cut.Markup);
        Assert.Contains("shared-model", cut.Markup);
        Assert.Contains("tentative-setting", cut.Markup);
        Assert.Contains("remote", cut.Markup);
        var historyPath = $"/settings/bootstrap/applications/{row.LatestAttempt.ApplicationId:D}?scopeRef=";
        Assert.HasCount(platformAdmin && matchingHistory ? 1 : 0, cut.FindAll($"a[href^='{historyPath}']"));
        Assert.HasCount(platformAdmin ? 1 : 0,
            cut.FindAll($"[data-testid='pack-removal-history'] a[href^='/settings/bootstrap/applications/{partialRemoval:D}?scopeRef=']"));
        Assert.IsEmpty(cut.FindAll($"a[href^='/settings/bootstrap/applications/{foreignRemoval:D}?scopeRef=']"));
        Assert.AreEqual(platformAdmin ? matchingHistory ? 3 : 4 : 0, handler.HistoryRequests);

        provider.WorkspaceId = Guid.NewGuid();
        await cut.InvokeAsync(() => context.Services.GetRequiredService<ConsoleContextState>().LoadAsync(CancellationToken.None));
        cut.WaitForAssertion(() => Assert.DoesNotContain("stable-setting", cut.Markup));
        Assert.DoesNotContain("tentative-setting", cut.Markup);
        Assert.IsEmpty(cut.FindAll($"a[href^='{historyPath}']"));
        Assert.AreEqual(1, handler.DeploymentRequests);
    }

    [TestMethod]
    [DataRow(true, true, true, false)]
    [DataRow(true, true, false, false)]
    [DataRow(true, false, true, false)]
    [DataRow(false, true, true, false)]
    [DataRow(true, true, true, true)]
    public void DetailsOfferMaintenanceOnlyForTheAuthorizedActiveDeployment(bool platformAdmin, bool write, bool delete, bool running)
    {
        var row = Row("drafts");
        if (running) row = row with { LatestAttempt = row.LatestAttempt! with { Status = PackDeploymentAttemptStatus.Running } };
        var draft = new PackDeploymentNativeReference(Workspace, Identity.Namespace, "StoreProfileDefinition", "draft", Guid.NewGuid(), 1, null);
        using var handler = new Handler(path => path.StartsWith("/api/pack-deployments/", StringComparison.Ordinal)
            ? Read(new PackDeploymentInventoryDetails(row, [draft], [], [])) : new(HttpStatusCode.NotFound));
        using var context = Context(handler, new ContextProvider { PlatformAdmin = platformAdmin, Write = write, Delete = delete });
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(PackDeploymentPresentation.DetailsPath(row));
        var page = context.Render<PackDeploymentDetails>(parameters => parameters
            .Add(component => component.Publisher, Identity.Publisher).Add(component => component.PackName, Identity.Name)
            .Add(component => component.DeploymentUid, row.Deployment.Uid));

        var mayMaintain = platformAdmin && write && !running;
        Assert.HasCount(mayMaintain ? 1 : 0, page.FindAll("[data-testid='pack-maintenance-variant']"));
        Assert.HasCount(mayMaintain ? 1 : 0, page.FindAll("[data-testid='pack-maintenance-upgrade']"));
        Assert.HasCount(mayMaintain && delete ? 1 : 0, page.FindAll("[data-testid='pack-maintenance-delete']"));
        if (mayMaintain)
        {
            var variant = QueryHelpers.ParseQuery(page.Find("[data-testid='pack-maintenance-variant']").GetAttribute("href")!.Split('?')[1]);
            Assert.AreEqual("pack-variant", variant["maintenance"].ToString());
            Assert.AreEqual(Workspace.Value, variant["maintenanceScope"].ToString());
            Assert.AreEqual(row.Deployment.Uid.ToString("D"), variant["maintenanceUid"].ToString());
            Assert.AreEqual(row.InstallationUid.ToString("D"), variant["maintenanceInstallation"].ToString());
            var upgrade = QueryHelpers.ParseQuery(page.Find("[data-testid='pack-maintenance-upgrade']").GetAttribute("href")!.Split('?')[1]);
            Assert.AreEqual(row.InstallationUid.ToString("D"), upgrade["installationUid"].ToString());
            Assert.AreEqual(PackDeploymentPresentation.DetailsPath(row), upgrade["returnUrl"].ToString());
        }
    }

    private static PackDeploymentInventoryRow Row(string profile) => new(Guid.NewGuid(), Identity, Workspace, new(Guid.NewGuid(), profile),
        new("1.0.0", new string('a', 64)), new(Guid.NewGuid(), new("2.0.0", new string('b', 64)), PackDeploymentAttemptStatus.Failed,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
        { Variant = "remote" })
    { ActiveVariant = "local", ActiveApplicationId = Guid.NewGuid() };

    private static HttpResponseMessage Read<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private static BunitContext Context(Handler handler, ContextProvider? provider = null)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IConsoleContextProvider>(provider ?? new ContextProvider());
        context.Services.AddSingleton<ConsoleContextState>();
        context.Services.AddSingleton(new HttpClient(handler, false) { BaseAddress = new("https://agentstration.test/") });
        context.Services.AddSingleton<IPacksClient, PacksApiClient>();
        context.Services.AddSingleton<IBootstrapProfilesApiClient, BootstrapProfilesApiClient>();
        return context;
    }

    private sealed class ContextProvider : IConsoleContextProvider
    {
        public Guid WorkspaceId { get; set; } = PackDeploymentConsoleTests.WorkspaceId;
        public bool PlatformAdmin { get; init; }
        public bool Write { get; init; }
        public bool Delete { get; init; }

        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken)
        {
            var permissions = new HashSet<string>(StringComparer.Ordinal) { AuthorizationPermissions.ResourcesRead };
            if (Write) permissions.Add(AuthorizationPermissions.ResourcesWrite);
            if (Delete) permissions.Add(AuthorizationPermissions.ResourcesDelete);
            var workspace = ResourceScopeRef.Workspace(WorkspaceId).Value;
            return Task.FromResult(new ConsoleContextSnapshot(Guid.Empty, "Fixture", workspace, ConsoleContextKind.Workspace,
                TenantId, "tenant", "Fixture tenant", WorkspaceId, "workspace", "Fixture workspace", permissions, [],
                PlatformAdmin ? [new("/instance", ConsoleContextKind.Instance, null, null, null, null, null, "Instance")] : []));
        }
    }

    private sealed class Handler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int DeploymentRequests { get; private set; }
        public int HistoryRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.StartsWith("/api/pack-deployments", StringComparison.Ordinal))
            {
                DeploymentRequests++;
                Assert.AreEqual(Workspace.Value, request.Headers.GetValues("X-Agentstration-Context").Single());
                Assert.Contains($"scopeRef={Uri.EscapeDataString(Workspace.Value)}", uri.Query);
            }
            else HistoryRequests++;
            return Task.FromResult(respond(uri.PathAndQuery));
        }
    }
}
