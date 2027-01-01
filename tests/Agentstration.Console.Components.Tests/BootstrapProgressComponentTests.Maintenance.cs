using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Tools;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class BootstrapProgressComponentTests
{
    private static ResourceScopeRef MaintenanceWorkspace => ResourceScopeRef.Workspace(StubClient.WorkspaceId);

    [TestMethod]
    [DataRow(null, HttpStatusCode.OK)]
    [DataRow("bootstrap_plan_approval_stale", HttpStatusCode.Conflict)]
    [DataRow("bootstrap_unlist_target_changed", HttpStatusCode.BadRequest)]
    public async Task WithdrawsTheExactInventoryResourceWithAnExplicitAndCurrentApproval(string? rejection, HttpStatusCode status)
    {
        using var culture = new TestCultureScope("en-US");
        var target = MaintenanceTarget(SchemaResourceKinds.Schema);
        var plan = MaintenancePlan(MaintenanceUnlist(target));
        var client = new StubClient
        {
            MixedCatalog = true,
            AuthorizedPlan = plan,
            AcceptExactPlan = true,
            RejectedApproval = rejection is null ? null : (status, rejection)
        };
        using var http = MaintenanceHttp(request =>
        {
            Assert.AreEqual($"/api/management/resource-lifecycle/{target.Uid:D}", request.RequestUri!.AbsolutePath);
            return MaintenanceResponse(new ResourceLifecycleSnapshot(new(target), "\"listed\"") { CanManage = true });
        });
        using var context = Context(client, application: false);
        context.Services.AddSingleton<IResourceLifecycleClient>(new ResourceLifecycleApiClient(http));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(BootstrapMaintenanceNavigation.ForLifecycle(target));
        var page = context.Render<BootstrapProfiles>();

        await page.WaitForElement("[data-testid='bootstrap-maintenance-resource-preview']").ClickAsync(new());
        var approval = page.WaitForElement("[data-testid='bootstrap-maintenance-approval-open']");
        Assert.IsFalse(approval.HasAttribute("disabled"));
        Assert.AreEqual(0, client.Submissions);
        Assert.AreEqual(target, client.LastSelection?.DeclarativePlanOptions?.Unlist?.Target);
        Assert.AreEqual(StubClient.WorkspaceId, client.LastSelection?.Target?.WorkspaceId);
        await approval.ClickAsync(new());
        await page.Find("dialog button.button-primary").ClickAsync(new());

        Assert.AreEqual(1, client.Submissions);
        Assert.IsTrue(client.SubmittedRequestId is { } id && id != Guid.Empty);
        if (rejection is not null)
        {
            page.WaitForElement("[data-testid='bootstrap-maintenance-resource-preview']");
            Assert.IsEmpty(page.FindAll("dialog"));
            Assert.IsEmpty(page.FindAll("[data-testid='bootstrap-maintenance-approval-open']"));
            Assert.IsNull(client.SubmittedExactSelection);
        }
        else
        {
            Assert.AreEqual(client.LastSelection, client.SubmittedExactSelection);
            Assert.AreEqual(plan.Fingerprint, client.SubmittedExactDigest);
            Assert.Contains("applicationId=", navigation.Uri);
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task ReplacementUsesTheSelectedLocalProfileAndPublicationVersion(bool wrongVersion, bool wrongProfile)
    {
        using var culture = new TestCultureScope("en-US");
        var predecessor = MaintenanceTarget(SchemaResourceKinds.Schema);
        var profile = new BootstrapProfileSummary("replacement", "Replacement", null, BootstrapProfileScope.Workspace,
            1, 1, new string('d', 64), [])
        { Version = "2.0.0" };
        var successor = predecessor.Address with { Name = "successor" };
        var creation = new BootstrapDeclarativePlanAction("create-schema", BootstrapDeclarativeActionKind.Create,
            successor.Address, successor.ScopeRef, null, null, ResourceGovernance.User, [], []);
        var publication = new BootstrapDeclarativePlanAction("publish-schema", BootstrapDeclarativeActionKind.Create,
            successor.Address, successor.ScopeRef, null, null, null, [creation.Id], [])
        {
            SchemaPublication = new(creation.Id, successor, wrongVersion ? "2.2.0" : "2.1.0")
        };
        var withdrawal = MaintenanceUnlist(predecessor);
        withdrawal = withdrawal with
        {
            DependsOn = [publication.Id],
            Unlist = withdrawal.Unlist! with { SuccessorActionId = creation.Id, SuccessorPublicationActionId = publication.Id }
        };
        var plan = MaintenancePlan(creation, publication, withdrawal) with
        {
            MaximumEffects = 3,
            Profiles = [new(profile.Name, profile.Version, wrongProfile ? new string('e', 64) : profile.Digest, "composition", null, [])]
        };
        var client = new StubClient { MixedCatalog = true, WorkspaceProfile = profile, AuthorizedPlan = plan, AcceptExactPlan = true };
        using var http = MaintenanceHttp(_ => MaintenanceResponse(new ResourceLifecycleSnapshot(new(predecessor), "\"listed\"") { CanManage = true }));
        using var context = Context(client, application: false);
        context.Services.AddSingleton<IResourceLifecycleClient>(new ResourceLifecycleApiClient(http));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(BootstrapMaintenanceNavigation.ForLifecycle(predecessor));
        var page = context.Render<BootstrapProfiles>();

        page.WaitForElement("[data-testid='bootstrap-maintenance-successor']").Change(profile.Name);
        page.Find("[data-testid='bootstrap-maintenance-publication']").Input("2.1.0");
        await page.Find("[data-testid='bootstrap-maintenance-replacement-preview']").ClickAsync(new());

        Assert.AreEqual(new BootstrapPinnedProfile(profile.Version, profile.Digest, profile.Name), client.LastSelection?.Composition?.Profiles.Single());
        Assert.AreEqual(predecessor, client.LastSelection?.DeclarativePlanOptions?.Replace?.Predecessor);
        Assert.AreEqual("2.1.0", client.LastSelection?.DeclarativePlanOptions?.Replace?.SuccessorPublicationVersion);
        Assert.AreEqual(3, client.LastSelection?.DeclarativePlanOptions?.MaximumEffects);
        var approval = page.WaitForElement("[data-testid='bootstrap-maintenance-approval-open']");
        Assert.AreEqual(wrongVersion || wrongProfile, approval.HasAttribute("disabled"));
        Assert.AreEqual(0, client.Submissions);
        if (!wrongVersion && !wrongProfile)
        {
            await approval.ClickAsync(new());
            await page.Find("dialog button.button-primary").ClickAsync(new());
            Assert.AreEqual(plan.Fingerprint, client.SubmittedExactDigest);
            Assert.AreEqual(1, client.Submissions);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CategoryDeletionRequiresTheExactCurrentIdentityAndItsOwnConfirmation(bool targetChanged)
    {
        using var culture = new TestCultureScope("fr-FR");
        var target = MaintenanceTarget(ToolResourceKinds.ToolCategory);
        var deletion = new BootstrapDeclarativePlanAction("delete-category", BootstrapDeclarativeActionKind.Delete,
            target.Address.Address, target.Address.ScopeRef, null, null, null, [], [])
        {
            Delete = new(target, "native", MaintenanceImpact())
        };
        var plan = MaintenancePlan(deletion);
        var client = new StubClient { MixedCatalog = true, AuthorizedPlan = plan, AcceptExactPlan = true };
        using var http = MaintenanceHttp(request =>
        {
            Assert.AreEqual($"/api/toolcategories/{target.Address.Name}", request.RequestUri!.AbsolutePath);
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            Assert.AreEqual(target.Address.ScopeRef.Value, query["scopeRef"].ToString());
            Assert.AreEqual(target.Address.Namespace.Value, query["resourceNamespace"].ToString());
            return MaintenanceResponse(new ToolCategoryResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.ToolCategory,
                Uid = targetChanged ? Guid.NewGuid() : target.Uid,
                Metadata = new() { Name = target.Address.Name, Namespace = target.Address.Namespace },
                ScopeRef = target.Address.ScopeRef,
                Definition = new() { DisplayName = "Fixture category" }
            });
        });
        using var context = Context(client, application: false);
        context.Services.AddSingleton<IToolCategoriesClient>(new ToolCategoriesApiClient(http));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(BootstrapMaintenanceNavigation.ForDeletion(target.Address, target.Uid));
        var page = context.Render<BootstrapProfiles>();
        if (targetChanged)
        {
            Assert.Contains("indisponible ou a changé", page.WaitForElement("[role='alert']").TextContent);
            Assert.IsEmpty(page.FindAll("[data-testid='bootstrap-maintenance-resource-preview']"));
            Assert.AreEqual(0, client.Previews);
            return;
        }

        await page.WaitForElement("[data-testid='bootstrap-maintenance-resource-preview']").ClickAsync(new());
        Assert.AreEqual(new BootstrapDeleteRequest(target), client.LastSelection?.DeclarativePlanOptions?.Delete);
        var approve = page.WaitForElement("[data-testid='bootstrap-maintenance-approval-open']");
        Assert.AreEqual("Approuver la suppression", approve.TextContent.Trim());
        Assert.AreEqual(0, client.Submissions);
        await approve.ClickAsync(new());
        Assert.Contains(target.Uid.ToString("D"), page.Find("dialog").TextContent);
        Assert.Contains(target.Address.ToString(), page.Find("dialog").TextContent);
        await page.Find("dialog button.button-danger").ClickAsync(new());
        Assert.AreEqual(plan.Fingerprint, client.SubmittedExactDigest);
        Assert.AreEqual(1, client.Submissions);
    }

    [TestMethod]
    public async Task PackUpgradePinsTheActiveInstallationAndEverySelectedArchiveProfile()
    {
        using var culture = new TestCultureScope("en-US");
        var pack = new PackIdentity("publisher", "resources");
        var current = new PackArchivePin(pack, "1.0.0", "sha256:" + new string('a', 64));
        var successor = new PackArchivePin(pack, "2.0.0", "sha256:" + new string('b', 64));
        var locale = new ResourceNamespace("publisher");
        var first = new PackAvailableProfile(new(locale, "alpha", "2.0.0", "en-US"), "alpha/en.json", new string('b', 64), 1);
        var secondFrench = new PackAvailableProfile(new(locale, "beta", "2.0.0", "fr-FR"), "beta/fr.json", new string('c', 64), 1);
        var secondEnglish = new PackAvailableProfile(new(locale, "beta", "2.0.0", "en-US"), "beta/en.json", new string('d', 64), 1);
        var catalogue = Guid.NewGuid();
        var installation = Guid.NewGuid();
        var release = new PackDeploymentRelease(current.Version, current.ArchiveDigest["sha256:".Length..]);
        var offered = new PackAvailableVersion(successor, [first, secondEnglish, secondFrench], catalogue, release);
        PackDeploymentInventoryRow leading = new(installation, pack, MaintenanceWorkspace, new(Guid.NewGuid(), "alpha"), release, null);
        PackDeploymentInventoryRow trailing = new(installation, pack, MaintenanceWorkspace, new(Guid.NewGuid(), "beta"), release, null);
        var evidence = new[] { first, secondFrench }.Select(profile => new BootstrapProfileRevisionEvidence(profile.Identity.Name,
            profile.Identity.Version, profile.Digest, profile.Digest, null, [])
        {
            Pack = PackProfileNavigation.ProfilePin(offered, profile, null).Pack
        }).ToArray();
        var plan = MaintenancePlan() with
        {
            MaximumEffects = 512,
            Profiles = evidence,
            PackDeployments = [new(successor, null, ["alpha", "beta"], installation, "\"deployment\"")
            { Upgrade = new(current, Guid.NewGuid(), [leading.Deployment, trailing.Deployment]) }]
        };
        var pages = 0;
        var client = new StubClient { MixedCatalog = true, AuthorizedPlan = plan };
        using var http = MaintenanceHttp(request =>
        {
            Assert.AreEqual(MaintenanceWorkspace.Value, request.Headers.GetValues("X-Agentstration-Context").Single());
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            Assert.AreEqual(MaintenanceWorkspace.Value, query["scopeRef"].ToString());
            if (request.RequestUri.AbsolutePath == "/api/pack-imports/catalogue")
            {
                Assert.AreEqual(successor.ArchiveDigest, query["archiveDigest"].ToString());
                return MaintenanceResponse(new PackAvailableVersionPage([offered], null));
            }
            Assert.AreEqual("/api/pack-deployments", request.RequestUri.AbsolutePath);
            pages++;
            return query.ContainsKey("profileOffset")
                ? MaintenanceResponse(new PackDeploymentInventoryPage([leading], null))
                : MaintenanceResponse(new PackDeploymentInventoryPage([trailing], new(0, 1)));
        });
        using var context = Context(client, application: false);
        context.Services.AddSingleton<IPacksClient>(new PacksApiClient(http));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(BootstrapMaintenanceNavigation.ForArchive(MaintenanceWorkspace, successor));
        var page = context.Render<BootstrapProfiles>();

        var preview = page.WaitForElement("[data-testid='bootstrap-maintenance-upgrade-preview']");
        Assert.IsTrue(preview.HasAttribute("disabled"));
        page.Find("[data-upgrade-profile='beta']").Change(secondFrench.Path);
        await page.Find("[data-testid='bootstrap-maintenance-upgrade-preview']").ClickAsync(new());

        Assert.AreEqual(2, pages);
        Assert.AreEqual(new BootstrapPackUpgradeRequest(installation, current), client.LastSelection?.DeclarativePlanOptions?.PackUpgrade);
        Assert.AreEqual(512, client.LastSelection?.DeclarativePlanOptions?.MaximumEffects);
        CollectionAssert.AreEqual(new[] { first.Path, secondFrench.Path },
            client.LastSelection?.Composition?.Profiles.Select(profile => profile.Pack?.Selection.Path).ToArray());
        Assert.IsTrue(client.LastSelection?.Composition?.Profiles.All(profile => profile.Pack?.Imported?.CatalogueUid == catalogue) == true);
        Assert.IsFalse(page.WaitForElement("[data-testid='bootstrap-maintenance-approval-open']").HasAttribute("disabled"));
        Assert.AreEqual(0, client.Submissions);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReapprovalFromHistoryRequiresTheExactAepReplacementUnit(bool substituted)
    {
        using var culture = new TestCultureScope("en-US");
        var uid = Guid.NewGuid();
        var ns = new ResourceNamespace("fixture-extension");
        var predecessor = new ResourceLifecycleTarget(Guid.NewGuid(), new(MaintenanceWorkspace, ns, "StorageType", "predecessor"));
        var successor = predecessor.Address with { Name = "successor" };
        var catalogue = new ResourceManifestCatalogIdentity($"aep.{ns.Value}", "types");
        var installation = new BootstrapAepInstallationPin(ns.Value, "1.0.0", Guid.NewGuid(),
            new(Guid.NewGuid(), 1, "registration"), new(Guid.NewGuid(), 1, "enrollment"));
        var release = new BootstrapAepCataloguePin(installation, ns.Value, "1.0.0", new string('a', 64));
        var oldPin = new BootstrapCatalogUnitPin(new(catalogue, new(predecessor.Address.Kind, ns, predecessor.Address.Name, "1.0.0")),
            new string('a', 64), new string('b', 64), new string('c', 64))
        { Aep = release };
        var newPin = oldPin with
        {
            Reference = new(catalogue, new(successor.Kind, ns, successor.Name, "1.0.0")),
            ContentDigest = new string('d', 64),
            CanonicalDigest = new string('e', 64)
        };
        var create = new BootstrapDeclarativePlanAction("create-aep-type", BootstrapDeclarativeActionKind.Create,
            successor.Address, successor.ScopeRef,
            new(successor, newPin.ContentDigest, newPin, ManagementIntent: ResourceManifestManagementIntent.ExtensionManaged),
            null, null, [], []);
        var withdraw = MaintenanceUnlist(predecessor);
        withdraw = withdraw with { DependsOn = [create.Id], Unlist = withdraw.Unlist! with { AepPredecessor = oldPin, SuccessorActionId = create.Id } };
        var previousPlan = MaintenancePlan(create, withdraw) with { MaximumEffects = 2 };
        var selection = new BootstrapProfileSelection([], new(StubClient.TenantId, StubClient.WorkspaceId))
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, [], [newPin]),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 2) { Replace = new(predecessor) { AepPredecessor = oldPin } }
        };
        var application = new BootstrapApplicationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = BootstrapKinds.BootstrapApplication,
            Metadata = new() { Name = uid.ToString("N") },
            ScopeRef = MaintenanceWorkspace,
            Definition = new()
            {
                Digest = previousPlan.Fingerprint,
                Selection = selection,
                Status = BootstrapApplicationStatus.Interrupted,
                DeclarativeExecution = new(uid, previousPlan,
                    [new(create.Id, "create-key", BootstrapDeclarativeStepState.AwaitingApproval, 1),
                        new(withdraw.Id, "withdraw-key", BootstrapDeclarativeStepState.Pending, 0)])
            }
        };
        var proposed = substituted ? create with
        {
            Manifest = create.Manifest! with { Catalog = newPin with { CanonicalDigest = new string('f', 64) } }
        } : create;
        var refreshed = previousPlan with { Fingerprint = new string('f', 64), Actions = [proposed, withdraw] };
        var client = new StubClient { ApplicationOverride = application, AuthorizedPlan = refreshed, AcceptExactPlan = true };
        using var context = Context(client, application: false);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo($"/settings/bootstrap?applicationId={uid:N}");
        var page = context.Render<BootstrapProfiles>();

        await page.FindAll("button").Single(button => button.TextContent.Trim() == "Preview the changed plan").ClickAsync(new());

        Assert.AreEqual(newPin, client.LastSelection?.Composition?.UnitRoots.Single());
        Assert.AreEqual(oldPin, client.LastSelection?.DeclarativePlanOptions?.Replace?.AepPredecessor);
        var approval = page.WaitForElement("[data-testid='bootstrap-maintenance-approval-open']");
        Assert.AreEqual(substituted, approval.HasAttribute("disabled"));
        Assert.AreEqual(0, client.Submissions);
        if (!substituted)
        {
            await approval.ClickAsync(new());
            await page.Find("dialog button.button-primary").ClickAsync(new());
            Assert.AreEqual(uid, client.SupersededApplicationId);
            Assert.AreEqual(refreshed.Fingerprint, client.SubmittedExactDigest);
            Assert.AreEqual(1, client.Submissions);
        }
    }

    private static ResourceLifecycleTarget MaintenanceTarget(string kind) =>
        new(Guid.NewGuid(), new(MaintenanceWorkspace, new("fixture-maintenance"), kind, "fixture"));

    private static BootstrapDeclarativePlan MaintenancePlan(params BootstrapDeclarativePlanAction[] actions) =>
        new("agentstration-bootstrap-declarative-plan-v1", new string('e', 64), Guid.NewGuid(), BootstrapDeclarativeSelectionMode.Explicit,
            new(BootstrapProfileScope.Workspace, MaintenanceWorkspace, null), null, 1, [], actions, []);

    private static BootstrapDeclarativePlanAction MaintenanceUnlist(ResourceLifecycleTarget target) => new("withdraw",
        BootstrapDeclarativeActionKind.Unlist, target.Address.Address, target.Address.ScopeRef, null, null, null, [], [])
    {
        Unlist = new(target, "\"listed\"", "unlisted-digest", MaintenanceImpact())
    };

    private static BootstrapUnlistImpact MaintenanceImpact() => new("resource", "impact", [], false, false, true, []);

    private static HttpClient MaintenanceHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new MaintenanceHandler(respond))
    {
        BaseAddress = new("https://agentstration.test/")
    };

    private static HttpResponseMessage MaintenanceResponse<T>(T value) => new(HttpStatusCode.OK)
    {
        Headers = { ETag = new EntityTagHeaderValue("\"fixture\"") },
        Content = JsonContent.Create(value)
    };

    private sealed class MaintenanceHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
