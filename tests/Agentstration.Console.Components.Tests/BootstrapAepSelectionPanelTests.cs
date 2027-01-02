using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Components.Bootstrap;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed class BootstrapAepSelectionPanelTests
{
    private static readonly Guid Tenant = Guid.Parse("e5d38429-ec1f-4450-88a5-05f99d715ba3");
    private static readonly Guid Workspace = Guid.Parse("e83ec926-3216-4edf-a879-bd7d1ef2abae");
    private static readonly Guid Instance = Guid.Parse("a1d11d52-f713-4ba6-bde3-cdc145a59cb4");
    private static readonly Guid Peer = Guid.Parse("4e2bbb68-c674-4543-ba30-9d8eeeaba4e4");
    private static readonly Guid Registration = Guid.Parse("cb0e46cc-ce30-44cd-ae68-f5a3438cd106");
    private static readonly Guid Stage = Guid.Parse("e0be4cac-3980-47a5-b80c-63344e5a3177");
    private static readonly Guid SourceUid = Guid.Parse("1fa486a8-919d-46fe-a062-77d94a17dc76");
    private static readonly Guid SourceVersionUid = Guid.Parse("407f5fde-35d1-4d7b-b455-a32238c15be8");
    private static readonly Guid RetainedSnapshot = Guid.Parse("a6ae2b0d-481e-4e31-b788-7cae23331c43");
    private static readonly Guid CurrentSnapshot = Guid.Parse("f3daeb4d-142f-408f-98bd-1bdb2fa2da0b");
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Workspace);
    private static readonly BootstrapApplicationTarget Target = new(Tenant, Workspace);
    private static readonly string Digest = "sha256:" + new string('b', 64);
    private static readonly BootstrapAepResourceRevision Revision = new(Registration, 1, "etag");
    private static readonly BootstrapAepCataloguePin Installed = new(new("fixture", "1.0.0", Instance, Revision, Revision), "fixture", "1.0.0", Digest);
    private static readonly AepProvisionalInstallationPin StagePin = new(Stage, Instance, Registration, 1, "etag", Scope,
        AepEnrollmentMode.PairingCode, "fixture", "1.0.0", DateTimeOffset.UnixEpoch.AddDays(15));
    private static readonly BootstrapProvisionalAepCataloguePin Staged = new(StagePin, "fixture", "1.0.0", Digest);
    private static readonly ResourceScopeRef SourceScope = ResourceScopeRef.Tenant(Tenant);

    [TestMethod]
    [DataRow("en-US", "Optional Bootstrap profiles")]
    [DataRow("fr-FR", "Profils Bootstrap facultatifs")]
    public void InstalledExtensionCombinesSelectedUnitsAndProfilesAndTransfersTheExactPlan(string locale, string heading)
    {
        using var culture = new TestCultureScope(locale);
        using var server = new SelectionApi();
        using var http = new HttpClient(server) { BaseAddress = new("https://console.test/") };
        using var context = Context(http);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/extensions/fixture#provisioning");
        var cut = context.Render<BootstrapAepSelectionPanel>(parameters => parameters
            .Add(value => value.ExtensionId, "fixture").Add(value => value.Owner, Scope).Add(value => value.ContextKey, "registration-etag")
            .Add(value => value.InstanceId, Instance).Add(value => value.RegistrationUid, Registration));
        Assert.Contains(heading, cut.Markup);
        Assert.IsEmpty(server.ProfileReads);
        Assert.Contains($"extensionRegistrationUid={Registration:D}", server.Routes.Single(path => path.StartsWith("/api/bootstrap/scoped-applications?", StringComparison.Ordinal)));
        Assert.HasCount(1, cut.FindAll("a[href^='/settings/bootstrap/applications/']"));

        cut.Find("[data-aep-profile='first']").Change(true);
        cut.Find("[data-aep-profile='second']").Change(true);
        cut.Find("[data-testid='aep-dependency-catalogue']").Change(Peer.ToString("D"));
        cut.WaitForElement("[data-resource-name='unit'] input").Change(true);
        cut.WaitForElement("[data-resource-name='peer-unit'][data-resource-state='Required']");
        Assert.HasCount(2, server.ProfileReads);
        Assert.IsTrue(server.ProfileReads.All(profile => profile.Target == Target && profile.Enrolled?.Catalogue == Installed));
        var composition = server.PreviewRequest!.Composition!;
        CollectionAssert.AreEqual(new[] { "first", "second" }, composition.Profiles.Select(profile => profile.Aep!.Name).ToArray());
        Assert.AreEqual(Installed, composition.UnitRoots.Single().Aep);
        Assert.AreEqual(Peer, composition.DependencyCandidates!.Single().Aep!.Installation.InstanceId);
        Assert.AreEqual("Required", cut.Find("[data-resource-name='peer-unit']").GetAttribute("data-resource-state"));
        cut.Find("[data-testid='bootstrap-resource-review']").Click();

        var handoff = Handoff(context, navigation);
        Assert.AreEqual($"/extensions/fixture#provisioning", handoff.ReturnHref);
        Assert.AreEqual(Digest, handoff.Selection.Preview.DeclarativePlan?.Fingerprint);
        CollectionAssert.AreEqual(composition.UnitRoots.ToArray(), handoff.Selection.Selection.Composition!.UnitRoots.ToArray());
        Assert.IsFalse(server.Routes.Contains("/api/bootstrap/applications"));
    }

    [TestMethod]
    public void ProvisionalPanelUsesTheExactStageAndOffersItsExplicitCancellation()
    {
        using var culture = new TestCultureScope("en-US");
        using var server = new SelectionApi(provisional: true);
        using var http = new HttpClient(server) { BaseAddress = new("https://console.test/") };
        using var context = Context(http);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/extensions?tab=enrollments");
        var cancellations = 0;
        var cut = context.Render<BootstrapAepSelectionPanel>(parameters => parameters
            .Add(value => value.ExtensionId, "fixture").Add(value => value.Owner, Scope).Add(value => value.ContextKey, "enrollment-etag")
            .Add(value => value.StageId, Stage).Add(value => value.StageCancelled, () => cancellations++));
        Assert.IsEmpty(cut.FindAll("[data-testid='aep-declaration-target']"));
        Assert.AreEqual(new BootstrapAepCatalogueBrowseRequest(Target, "fixture", StageId: Stage), server.Catalogues.Single());
        cut.Find("[data-aep-profile='first']").Change(true);
        cut.WaitForElement("[data-resource-name='unit'] input").Change(true);
        cut.WaitForAssertion(() => Assert.IsFalse(cut.Find("[data-testid='bootstrap-resource-review']").HasAttribute("disabled")));
        cut.Find("[data-testid='bootstrap-resource-review']").Click();
        var handoff = Handoff(context, navigation);
        Assert.AreEqual(StagePin, handoff.Selection.Selection.Composition!.UnitRoots.Single().ProvisionalAep!.Installation);
        Assert.AreEqual(StagePin, handoff.Selection.Preview.DeclarativePlan!.Actions.Single(action => action.Kind == BootstrapDeclarativeActionKind.Enroll)
            .ProvisionalCatalogues!.Single().Installation);
        Assert.IsFalse(server.Routes.Contains("/api/bootstrap/applications"));

        cut.Find("[data-testid='aep-discard-stage']").Click();
        Assert.AreEqual(new BootstrapAepCatalogueCancellation(Target, StagePin), server.Cancellation);
        Assert.AreEqual(1, cancellations);
    }

    [TestMethod]
    [DataRow(AepEnrollmentMode.PairingCode)]
    [DataRow(AepEnrollmentMode.SharedKeyFile)]
    public async Task EnrollmentOnlyAndStagingUseSeparateExactHttpOperationsAsync(AepEnrollmentMode mode)
    {
        using var server = new SelectionApi(mode: mode);
        using var http = new HttpClient(server) { BaseAddress = new("https://console.test/") };
        var client = new ExtensionsApiClient(http);
        await client.AssignEnrollmentOnlyAsync(Instance, Scope, default);
        var stage = await client.StageEnrollmentCatalogueAsync(Instance, Scope, default);
        Assert.AreEqual(mode, stage.Mode);
        CollectionAssert.AreEqual(new[] { $"/api/aep/enrollments/{Instance:D}/assign-enrollment-only", $"/api/aep/enrollments/{Instance:D}/stage-catalogue" },
            server.Routes.ToArray());
    }

    [TestMethod]
    public void EarlierLegacyAssignmentCannotBeContinuedAsEnrollmentOnly()
    {
        using var culture = new TestCultureScope("en-US");
        using var server = new SelectionApi(legacyAssignment: true);
        using var http = new HttpClient(server) { BaseAddress = new("https://console.test/") };
        using var context = Context(http).WithResourceListContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<IModelProfilesClient>(new ModelProfilesApiClient(http));
        context.Services.AddSingleton(new NotificationState());
        context.Services.GetRequiredService<NavigationManager>().NavigateTo($"/extensions?tab=enrollments&enrollment={Instance:D}");
        var cut = context.Render<Agentstration.Web.Components.Pages.Extensions>();
        var enroll = cut.WaitForElement("[data-testid='aep-enroll-only']");
        Assert.IsTrue(enroll.HasAttribute("disabled"));
        Assert.Contains("earlier provisioning intent", cut.Find("[data-testid='enrollment-card']").TextContent);
        Assert.IsEmpty(server.Routes.Where(path => path.StartsWith($"/api/aep/enrollments/{Instance:D}/", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void AddsOnlyAnExactRetainedSourceSnapshotAsCandidatesInTheSamePanel()
    {
        using var culture = new TestCultureScope("en-US");
        using var server = new SelectionApi();
        using var http = new HttpClient(server) { BaseAddress = new("https://console.test/") };
        using var context = Context(http);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/extensions/fixture#provisioning");
        var cut = context.Render<BootstrapAepSelectionPanel>(parameters => parameters
            .Add(value => value.ExtensionId, "fixture").Add(value => value.Owner, Scope).Add(value => value.ContextKey, "registration-etag")
            .Add(value => value.InstanceId, Instance));
        cut.Find("[data-resource-name='unit'] input").Change(true);
        cut.Find("[data-testid='aep-load-dependency-sources']").Click();
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll("[data-testid='aep-dependency-source'] option")));
        cut.WaitForElement("[data-testid='aep-dependency-source']").Change(SourceUid.ToString("D"));
        cut.WaitForElement("[data-testid='aep-dependency-source-version']").Change(SourceVersionUid.ToString("D"));
        cut.WaitForElement("[data-testid='aep-dependency-snapshot']");
        var snapshot = cut.FindAll("[data-testid='aep-dependency-snapshot'] option")
            .Single(option => option.TextContent.Contains(RetainedSnapshot.ToString("D"), StringComparison.Ordinal));
        cut.Find("[data-testid='aep-dependency-snapshot']").Change(snapshot.GetAttribute("value")!);
        cut.WaitForElement("[data-resource-name='source-unit'][data-resource-state='Required']");

        var composition = server.PreviewRequest!.Composition!;
        Assert.AreEqual(Installed, composition.UnitRoots.Single().Aep);
        var pin = composition.DependencyCandidates!.Single().Source!;
        Assert.AreEqual(SourceScope, pin.Selection.ScopeRef);
        Assert.AreEqual(SourceUid, pin.SourceUid);
        Assert.AreEqual(SourceVersionUid, pin.Selection.SourceVersionUid);
        Assert.AreEqual(RetainedSnapshot, pin.Selection.SnapshotUid);
        Assert.AreEqual(Digest, pin.SnapshotDigest);
        Assert.Contains($"/snapshots/{RetainedSnapshot:D}/catalogs?scopeRef={Uri.EscapeDataString(SourceScope.Value)}",
            server.Routes.Single(path => path.Contains("/snapshots/", StringComparison.Ordinal)));
        Assert.AreEqual("Required", cut.Find("[data-resource-name='source-unit']").GetAttribute("data-resource-state"));
        Assert.IsTrue(navigation.Uri.EndsWith("/extensions/fixture#provisioning", StringComparison.Ordinal));
        cut.Find("[data-testid='aep-dependency-source']").Change(string.Empty);
        Assert.IsEmpty(server.PreviewRequest!.Composition!.DependencyCandidates!);
        Assert.AreEqual(Installed, server.PreviewRequest.Composition.UnitRoots.Single().Aep);
    }

    private static BunitContext Context(HttpClient http)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IBootstrapProfilesApiClient>(new BootstrapProfilesApiClient(http));
        context.Services.AddSingleton<IExtensionsClient>(new ExtensionsApiClient(http));
        context.Services.AddSingleton<ISourceConsoleApiClient>(new SourceConsoleApiClient(http));
        context.Services.AddSingleton<BootstrapAepSelectionHandoff>();
        return context;
    }

    private static BootstrapAepSelectionHandoff.Entry Handoff(BunitContext context, NavigationManager navigation)
    {
        Assert.Contains("/settings/bootstrap?stage=preview&aepSelection=", navigation.Uri);
        return context.Services.GetRequiredService<BootstrapAepSelectionHandoff>().Find(Guid.Parse(navigation.Uri.Split("aepSelection=")[1]))!;
    }

    private sealed class SelectionApi(bool provisional = false, AepEnrollmentMode mode = AepEnrollmentMode.PairingCode,
        bool legacyAssignment = false) : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Routes = new();
        public readonly ConcurrentQueue<BootstrapAepCatalogueBrowseRequest> Catalogues = new();
        public readonly ConcurrentQueue<BootstrapAepProfilePreviewRequest> ProfileReads = new();
        public BootstrapProfilePreviewRequest? PreviewRequest { get; private set; }
        public BootstrapAepCatalogueCancellation? Cancellation { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            var path = message.RequestUri!.AbsolutePath;
            Routes.Enqueue(message.RequestUri.PathAndQuery);
            if (path == "/api/bootstrap/profiles")
                return Json(new BootstrapManagementView(new(null, false, [], []), [new(Tenant, "tenant", "Tenant")],
                    [new(Tenant, "tenant", "Tenant", Workspace, "workspace", "Workspace")], []));
            if (path == "/api/bootstrap/scoped-applications")
                return Json(new[] { Application(Scope), Application(ResourceScopeRef.Instance) });
            if (path == "/api/resource-manifest-catalog") return new(HttpStatusCode.Forbidden);
            if (path == "/api/sources/console")
                return Json(new[] { new SourceConsoleListItem(Source(SourceUid, SourceScope), PublishedSource),
                    new SourceConsoleListItem(Source(Peer, ResourceScopeRef.Workspace(Peer)), PublishedSource) });
            if (path == "/api/sources/console/publisher/distribution")
                return Json(new SourceConsoleDetailView(Source(SourceUid, SourceScope), [PublishedSource], PublishedSource, null!, null!, [], [],
                    [new(new() { Name = "stable", Provider = new() { Binding = "source" }, Configuration = ChannelConfig }, null!,
                        [Snapshot(RetainedSnapshot), Snapshot(CurrentSnapshot)], Snapshot(CurrentSnapshot), null, [], null)]));
            if (path == $"/api/sources/publisher/distribution/versions/{SourceVersionUid:D}/channels/stable/snapshots/{RetainedSnapshot:D}/catalogs")
                return Json(new[] { new SourceCatalogView(new(SourceUid, SourceVersionUid, "1.0.0", "stable", RetainedSnapshot, Digest,
                    SourceCatalogKinds.ResourceManifest, SourceIndex.Pin.Identity.Name, "catalog.yaml"), "Units", null, [], []) { ManifestIndex = SourceIndex } });
            if (path == "/api/extensions/inventory")
                return Json(new ValueResponse<ExtensionInventoryItemResponse>(legacyAssignment
                    ? [new("fixture", null, "default", Scope, Instance, "Fixture", "fixture", "1.0.0", new("https://fixture.test/"),
                        "manual", true, "pending", AepEnrollmentState.Pending, DateTimeOffset.UtcNow, null, [])]
                    : [new("peer", "peer", "default", Scope, Peer, "Peer", "peer", "1.0.0", new("https://peer.test/"),
                        "manual", true, "available", AepEnrollmentState.Available, null, null, [])]));
            if (path == "/api/extensionregistrations") return Json(new ValueResponse<ExtensionRegistrationResource>([]));
            if (path == "/api/aep/enrollments/settings") return Json(new AepEnrollmentSettingsSnapshot(true, true, true, true, null));
            if (path == "/api/aep/enrollments")
                return Json(new[] { new AepEnrollmentRequestResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ExtensionKinds.AepEnrollmentRequest,
                    ScopeRef = Scope,
                    Metadata = new() { Name = Instance.ToString("N") },
                    Definition = new()
                    {
                        InstanceId = Instance, ExtensionId = "fixture", ExtensionName = "Fixture", ExtensionVersion = "1.0.0",
                        Endpoint = new("https://fixture.test/"), TargetScopeRef = Scope, TargetTenantId = Tenant,
                        EnrollmentMode = AepEnrollmentMode.PairingCode, SupportsProvisionalCatalogue = true, State = AepEnrollmentState.Pending
                    }
                } });
            if (path == "/api/bootstrap/aep-catalogue")
            {
                var request = (await message.Content!.ReadFromJsonAsync<BootstrapAepCatalogueBrowseRequest>(token))!;
                Catalogues.Enqueue(request);
                IReadOnlyList<BootstrapAepProfilePreviewRequest> profiles = request.InstanceId == Peer ? []
                    : new[] { "first", "second" }.Select(name => provisional
                        ? new BootstrapAepProfilePreviewRequest(Target, Provisional: new(Staged, name, "1.0.0", "neutral", Digest))
                        : new BootstrapAepProfilePreviewRequest(Target, Enrolled: new(Installed, name, "1.0.0", "neutral", Digest))).ToArray();
                var unit = request.InstanceId == Peer ? Unit("peer-unit") with { Aep = Installed with { Installation = Installed.Installation with { InstanceId = Peer } } }
                    : provisional ? Unit("unit") with { ProvisionalAep = Staged } : Unit("unit") with { Aep = Installed };
                return Json(new BootstrapAepSelectionCatalogue([unit], profiles));
            }
            if (path == "/api/bootstrap/aep-profile")
            {
                var request = (await message.Content!.ReadFromJsonAsync<BootstrapAepProfilePreviewRequest>(token))!;
                ProfileReads.Enqueue(request);
                var name = request.Enrolled?.Name ?? request.Provisional!.Name;
                return Json(new BootstrapProfileSummary(name, $"Profile {name}", null, BootstrapProfileScope.Workspace, 1, 1, Digest, []));
            }
            if (path == "/api/bootstrap/aep-catalogue/cancel")
            {
                Cancellation = await message.Content!.ReadFromJsonAsync<BootstrapAepCatalogueCancellation>(token);
                return Json(true);
            }
            if (path == "/api/bootstrap/profiles/preview")
            {
                PreviewRequest = await message.Content!.ReadFromJsonAsync<BootstrapProfilePreviewRequest>(token);
                return Json(Preview(PreviewRequest!));
            }
            if (path.StartsWith($"/api/aep/enrollments/{Instance:D}/", StringComparison.Ordinal))
            {
                Assert.AreEqual(Scope.Value, message.Headers.GetValues("X-Agentstration-Context").Single());
                var assignment = await message.Content!.ReadFromJsonAsync<JsonElement>(token);
                Assert.AreEqual(Scope.Value, assignment.GetProperty("scopeRef").GetString());
                return path.EndsWith("/stage-catalogue", StringComparison.Ordinal)
                    ? Json(new AepProvisionalEnrollmentSession(Stage, Instance, Scope, mode, StagePin.ExpiresAt)) : new(HttpStatusCode.NoContent);
            }
            throw new InvalidOperationException($"Unexpected request: {path}");
        }

        private BootstrapCompositionPreview Preview(BootstrapProfilePreviewRequest request)
        {
            var composition = request.Composition!;
            var roots = composition.UnitRoots.Select(Evidence).ToArray();
            var references = roots.Length == 0 ? [] : composition.DependencyCandidates!
                .Where(pin => pin.Reference.Manifest.Name is "peer-unit" or "source-unit").Select(Evidence).ToArray();
            var edges = roots.SelectMany(root => references.Select(requirement => new BootstrapCompositionDependencyEdge(root.Target, "required",
                requirement.Target.ToString(), "Declared", true)
            { TargetAddress = requirement.Target })).ToArray();
            var actions = roots.Concat(references).Select(root => new BootstrapDeclarativePlanAction(root.Target.ToString(), BootstrapDeclarativeActionKind.Create,
                root.Target.Address, root.Target.ScopeRef, root, null, null, [], [])).ToList();
            if (provisional) actions.Add(new("stage", BootstrapDeclarativeActionKind.Enroll, null, Scope, null, null, null, [], [])
            { ProvisionalCatalogues = [Staged] });
            return new([], BootstrapProfileScope.Workspace, Target, [], Digest, [])
            {
                Composition = new(BootstrapCompositionContract.Format, Digest, [], roots)
                { Dependencies = new(true, [], references, edges, [], []) },
                DeclarativePlan = new("agentstration-bootstrap-application-plan-v1", Digest, Registration,
                    BootstrapDeclarativeSelectionMode.Explicit, new(BootstrapProfileScope.Workspace, Scope, null), null, 512, [], actions, [])
            };
        }

        private static BootstrapCatalogUnitPin Unit(string name) => new(new(new("fixture", "fixture"),
            new("Parameter", ResourceNamespace.Default, name, "1.0.0")), Digest, Digest, Digest);

        private static SourceView Source(Guid uid, ResourceScopeRef scope) => new(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SourceResourceKinds.Source,
            Uid = uid,
            ScopeRef = scope,
            Metadata = new() { Name = "distribution" },
            Definition = new() { Publisher = "publisher" }
        }, null!, null!, 1);

        private static readonly SourceVersionResource PublishedSource = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SourceResourceKinds.SourceVersion,
            Uid = SourceVersionUid,
            ScopeRef = SourceScope,
            Metadata = new() { Name = "distribution" },
            Definition = new()
            {
                SourceUid = SourceUid,
                SourceName = "distribution",
                Publisher = "publisher",
                Version = "1.0.0",
                ManifestDigest = Digest,
                RawManifest = "{}",
                PublishedDefinition = new() { Version = "1.0.0", Publisher = new() { Name = "publisher" } },
                ImportedAt = DateTimeOffset.UnixEpoch
            }
        };

        private static readonly ResourceManifestCatalogIndex SourceIndex = new(new(new("source.publisher.distribution", "units"), Digest),
            [new() { Identity = Unit("source-unit").Reference.Manifest, Path = "parameter.json", ContentDigest = Digest, CanonicalDigest = Digest }]);

        private static readonly SourceChannelConfiguration ChannelConfig = new()
        { OptionSet = "source", Version = "1.0.0", SchemaDigest = Digest, Values = JsonSerializer.SerializeToElement(new { }) };

        private static SourceChannelSnapshotResource Snapshot(Guid uid) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SourceResourceKinds.SourceChannelSnapshot,
            Uid = uid,
            ScopeRef = SourceScope,
            Metadata = new() { Name = uid.ToString("N") },
            Definition = new()
            {
                SourceUid = SourceUid,
                SourceVersionUid = SourceVersionUid,
                SourceVersion = "1.0.0",
                Channel = "stable",
                RequestedConfiguration = ChannelConfig,
                ResolvedRevision = "revision",
                ResolvedIntegrity = new("sha256", Digest),
                Provider = new() { Uid = Registration, ScopeRef = SourceScope, Namespace = ResourceNamespace.Default, Name = "source", Generation = 1, ContributionId = "source" },
                Artifact = new("artifact", "application/zip", Digest, 1, 1, 1),
                MaterializedAt = DateTimeOffset.UnixEpoch,
                ResourceManifestCatalogs = [SourceIndex]
            }
        };

        private static BootstrapCompositionRootEvidence Evidence(BootstrapCatalogUnitPin pin) => new(
            new(Scope, pin.Reference.Manifest.Namespace, pin.Reference.Manifest.Kind, pin.Reference.Manifest.Name), Digest, pin);

        private static ScopedBootstrapApplication Application(ResourceScopeRef scope) => new(Instance, Instance, scope,
            BootstrapApplicationSource.Manual, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, BootstrapApplicationStatus.Succeeded, [], [], []);

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
