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
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(BootstrapMaintenanceNavigation.ForArchive(MaintenanceWorkspace, successor,
            leading.InstallationUid, leading.Deployment.Uid));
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
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task PackVariantNeedsTheComparedActiveJournalBeforeItCanBeApproved(bool substitutedScope, bool bundled)
    {
        var summary = NantesProfile("nantes");
        var identity = new PackIdentity("agentstration", "nantes");
        var current = new PackDeploymentRelease("1.0.0", new string('a', 64));
        var archive = new PackArchivePin(identity, current.Version, $"sha256:{current.ArchiveSha256}");
        var installation = Guid.NewGuid();
        var active = Guid.NewGuid();
        var row = new PackDeploymentInventoryRow(installation, identity, MaintenanceWorkspace, new(Guid.NewGuid(), summary.Name), current,
            new(Guid.NewGuid(), current, PackDeploymentAttemptStatus.Failed, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch))
        { ActiveVariant = "ollama", ActiveApplicationId = active };
        var archiveProfile = new PackProfileSelection(archive, new(identity.Namespace, summary.Name, summary.Version, "fr-FR"), "nantes/fr-FR/profile.json");
        var origin = bundled ? new BootstrapPackProfilePin(archiveProfile)
        { Bundle = new("host", "1.0.0", new string('d', 64), "10-pack.yaml") }
            : new(archiveProfile, new(MaintenanceWorkspace, Guid.NewGuid(), Guid.NewGuid()));
        var pin = new BootstrapPinnedProfile(summary.Version, summary.Digest) { Pack = origin };
        var deployment = new BootstrapApprovedPackDeployment(archive, "foundry", [summary.Name], installation, "deployment")
        {
            VariantComparison = new(active, "ollama", "foundry")
            {
                ModelChanges = [new(summary.Name, BootstrapModelRole.ToolChat, null, null)]
            }
        };
        var comparison = MaintenancePlan() with
        {
            Variant = "foundry",
            PackDeployments = [deployment],
            Profiles = [new(summary.Name, summary.Version, summary.Digest, summary.Digest, null, []) { Pack = pin.Pack }],
            Issues = [new("pack_deployment_variant_reconfiguration_required")]
        };
        var observed = new ScopedBootstrapApplication(active, active,
            substitutedScope ? ResourceScopeRef.Workspace(Guid.NewGuid()) : MaintenanceWorkspace, BootstrapApplicationSource.Manual,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, BootstrapApplicationStatus.Succeeded,
            [new(summary.Name, summary.Version, summary.Scope, summary.Digest, DateTimeOffset.UnixEpoch, null)
            { Composition = comparison.Profiles.Single() }], [], [])
        { Declaration = new(comparison.Fingerprint, comparison.ActorPrincipalId, comparison.Mode, comparison.Target, "ollama", []) };
        var client = new StubClient
        {
            MixedCatalog = true,
            PackSummary = summary,
            AuthorizedPlan = comparison,
            AcceptExactPlan = true,
            ScopedApplicationOverride = observed
        };
        using var http = MaintenanceHttp(request =>
        {
            Assert.AreEqual(MaintenanceWorkspace.Value, request.Headers.GetValues("X-Agentstration-Context").Single());
            return request.RequestUri!.AbsolutePath switch
            {
                "/api/pack-deployments" => MaintenanceResponse(new PackDeploymentInventoryPage([row], null)),
                _ => MaintenanceResponse(new PackDeploymentInventoryDetails(row, [], [], []))
            };
        });
        using var context = Context(client, application: false);
        context.Services.AddSingleton<IPacksClient>(new PacksApiClient(http));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(BootstrapMaintenanceNavigation.ForDeployment(row, "pack-variant"));
        var page = context.Render<BootstrapProfiles>();
        if (substitutedScope)
        {
            page.WaitForElement("[role='alert']");
            Assert.AreEqual((active, MaintenanceWorkspace), client.ScopedApplicationRequest);
            Assert.AreEqual(0, client.Previews);
            Assert.IsEmpty(page.FindAll("[data-testid='bootstrap-maintenance-variant-select']"));
            return;
        }
        page.WaitForElement("[data-testid='bootstrap-maintenance-variant-select']").Change("foundry");
        Assert.AreEqual((active, MaintenanceWorkspace), client.ScopedApplicationRequest);
        await page.Find("[data-testid='bootstrap-maintenance-variant-preview']").ClickAsync(new());
        Assert.AreEqual("foundry", client.LastSelection?.Variant);
        Assert.AreEqual(pin, client.LastSelection?.Composition?.Profiles.Single());
        Assert.IsNull(client.LastSelection?.DeclarativePlanOptions?.PackVariantSwitch);
        Assert.IsEmpty(page.FindAll("[data-testid='bootstrap-maintenance-approval-open']"));

        client.AuthorizedPlan = comparison with
        {
            Issues = [],
            PackDeployments = [deployment with { VariantTransition = new(active, []) }]
        };
        await page.Find("[data-testid='bootstrap-maintenance-variant-review']").ClickAsync(new());
        Assert.AreEqual(new BootstrapPackVariantSwitchRequest(installation, active, archive),
            client.LastSelection?.DeclarativePlanOptions?.PackVariantSwitch);
        Assert.AreEqual(bundled ? 3 : 2, client.Previews);
        var approve = page.WaitForElement("[data-testid='bootstrap-maintenance-approval-open']");
        Assert.IsFalse(approve.HasAttribute("disabled"));
        Assert.AreEqual(0, client.Submissions);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PackRemovalConfirmsOnlyTheExactApprovedDefinitions(bool changedSupplier)
    {
        var identity = new PackIdentity("fixtures", "notes");
        var row = new PackDeploymentInventoryRow(Guid.NewGuid(), identity, MaintenanceWorkspace, new(Guid.NewGuid(), "marker"),
            new("1.0.0", new string('a', 64)), null);
        var storage = new PackDeploymentNativeReference(MaintenanceWorkspace, identity.Namespace, "Storage", "draft-storage", Guid.NewGuid(), 1, null);
        var draft = storage with { Kind = "StoreProfileDefinition", Name = "store-draft", Uid = Guid.NewGuid() };
        var external = storage with { Owner = ResourceScopeRef.Instance, Uid = Guid.NewGuid() };
        var immutable = draft with { Version = "1.0.0", Uid = Guid.NewGuid() };
        var supplier = new BootstrapPackDeleteSelection(identity, row.InstallationUid, row.Deployment.Uid);
        var active = Guid.NewGuid();
        var plan = MaintenancePlan(Delete(draft, changedSupplier ? supplier with { ProfileDeploymentUid = Guid.NewGuid() } : supplier),
            Delete(storage, supplier)) with
        { MaximumEffects = 2 };
        var client = new StubClient { MixedCatalog = true, AuthorizedPlan = plan, AcceptExactPlan = true };
        using var http = MaintenanceHttp(request =>
        {
            Assert.AreEqual(MaintenanceWorkspace.Value, request.Headers.GetValues("X-Agentstration-Context").Single());
            Assert.EndsWith($"/profiles/{row.Deployment.Uid:D}", request.RequestUri!.AbsolutePath);
            return MaintenanceResponse(new PackDeploymentInventoryDetails(row, [immutable, draft, storage], [external], []));
        });
        using var context = Context(client, application: false);
        context.Services.AddSingleton<IPacksClient>(new PacksApiClient(http));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(BootstrapMaintenanceNavigation.ForDeployment(row, "pack-delete"));
        var page = context.Render<BootstrapProfiles>();
        page.WaitForElement($"[data-pack-delete-uid='{draft.Uid:D}']").Change(true);
        page.Find($"[data-pack-delete-uid='{storage.Uid:D}']").Change(true);
        Assert.HasCount(2, page.FindAll("[data-pack-delete-uid]"));
        await page.Find("[data-testid='bootstrap-maintenance-pack-delete-preview']").ClickAsync(new());
        var requested = client.LastSelection?.DeclarativePlanOptions?.Delete;
        Assert.AreEqual(supplier, requested?.PackDeployment);
        Assert.AreEqual(storage.Uid, requested?.Target.Uid);
        Assert.AreEqual(new BootstrapPackDeleteTarget(Target(draft), supplier.ProfileDeploymentUid), requested?.AdditionalPackTargets?.Single());
        var approve = page.WaitForElement("[data-testid='bootstrap-maintenance-approval-open']");
        Assert.AreEqual(changedSupplier, approve.HasAttribute("disabled"));
        Assert.AreEqual(0, client.Submissions);
        if (changedSupplier) return;

        await approve.ClickAsync(new());
        Assert.HasCount(2, page.FindAll("dialog [data-testid='bootstrap-confirm-deletion-targets'] li"));
        await page.Find("dialog button.button-danger").ClickAsync(new());
        Assert.AreEqual(plan.Fingerprint, client.SubmittedExactDigest);
        Assert.AreEqual(1, client.Submissions);

        static ResourceLifecycleTarget Target(PackDeploymentNativeReference reference) =>
            new(reference.Uid, new(reference.Owner, reference.Namespace, reference.Kind, reference.Name));

        BootstrapDeclarativePlanAction Delete(PackDeploymentNativeReference reference, BootstrapPackDeleteSelection selection)
        {
            var target = Target(reference);
            return new($"delete:{reference.Name}", BootstrapDeclarativeActionKind.Delete, target.Address.Address, target.Address.ScopeRef,
                null, new(reference.Uid, reference.Generation, "native", null), null, [], [])
            { Delete = new(target, "native", MaintenanceImpact()) { PackDeployment = new(selection, active, "deployment") } };
        }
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
