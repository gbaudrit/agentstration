using System.Net;
using System.Net.Http.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Components.Bootstrap;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed class BootstrapResourceSelectorTests
{
    private static readonly Guid Tenant = Guid.Parse("98055a51-8cef-4290-9e90-0ddc32906842");
    private static readonly Guid Workspace = Guid.Parse("1f6227a5-6d3d-4c44-882c-cb05a4270e4d");
    private static readonly Guid Installation = Guid.Parse("a224c3a9-f5b0-4c5a-9ea1-a3682e1cd4aa");
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Workspace);
    private static readonly SourceCatalogContentSelection Origin = new(ResourceScopeRef.Tenant(Tenant), "publisher", "distribution",
        Guid.Parse("23076e89-0070-44bb-884a-a47370b9a2c6"), "stable", Guid.Parse("a3221d78-64e3-4806-a6b8-da6adb3a0c42"),
        SourceCatalogKinds.ResourceManifest, "units");
    private static readonly BootstrapCatalogUnitPin Left = Pin("left");
    private static readonly BootstrapCatalogUnitPin Right = Pin("right");
    private static readonly BootstrapCatalogUnitPin Shared = Pin("shared", source: true);
    private static readonly ScopedResourceAddress Installed = new(ResourceScopeRef.Instance, ResourceNamespace.Default, "ModelProvider", "present-provider");
    private static readonly string Fingerprint = "sha256:" + new string('a', 64);

    [TestMethod]
    [DataRow("en-US", "Required by", "Already installed")]
    [DataRow("fr-FR", "Requise par", "Déjà installée")]
    public void RendersOneRequiredDiamondNodeAndKeepsOnlyStillNeededOrExplicitRoots(string locale, string required, string installed)
    {
        using var culture = new TestCultureScope(locale);
        var requests = new List<BootstrapProfileSelection>();
        using var context = Context(new PreviewClient((request, _) =>
        {
            requests.Add(request);
            var roots = request.Composition!.UnitRoots;
            var consumers = roots.Where(pin => pin != Shared).ToArray();
            return Task.FromResult(Preview(request, consumers.Length == 0 || roots.Contains(Shared) ? [] : [Shared],
                consumers.Select(pin => Edge(Address(pin), Address(Shared), "shared-parameter"))
                    .Concat(consumers.Select(pin => Edge(Address(pin), Installed, "provider", persisted: true))).ToArray()));
        }));
        var cut = context.Render<BootstrapResourceSelector>(parameters => parameters.Add(value => value.Selection, Request())
            .Add(value => value.Target, Scope).Add(value => value.Catalogue, [Left, Right, Shared, Shared]));

        Assert.AreEqual("checkbox", RootToggle(cut, "left").GetAttribute("type"));
        Assert.IsFalse(RootToggle(cut, "left").HasAttribute("tabindex"));
        RootToggle(cut, "left").Change(true);
        RootToggle(cut, "right").Change(true);
        Assert.HasCount(1, cut.FindAll("[data-resource-name='shared']"));
        Assert.AreEqual("Required", Row(cut, "shared").GetAttribute("data-resource-state"));
        Assert.IsTrue(RootToggle(cut, "shared").HasAttribute("checked"));
        Assert.IsTrue(RootToggle(cut, "shared").HasAttribute("disabled"));
        Assert.HasCount(2, Row(cut, "shared").QuerySelectorAll("li"));
        Assert.Contains(required, Row(cut, "shared").TextContent);
        Assert.Contains("publisher/distribution", Row(cut, "shared").TextContent);
        Assert.Contains(installed, Row(cut, "present-provider").TextContent);
        Assert.AreEqual("Installed", Row(cut, "present-provider").GetAttribute("data-resource-state"));
        CollectionAssert.AreEqual(new[] { Left, Right }, requests[^1].Composition!.UnitRoots.ToArray());
        CollectionAssert.AreEqual(new[] { Shared }, requests[^1].Composition!.DependencyCandidates!.ToArray());

        RootToggle(cut, "left").Change(false);
        Assert.HasCount(1, Row(cut, "shared").QuerySelectorAll("li"));
        RootToggle(cut, "right").Change(false);
        Assert.AreEqual("Available", Row(cut, "shared").GetAttribute("data-resource-state"));
        Assert.IsEmpty(cut.FindAll("[data-resource-name='present-provider']"));
        RootToggle(cut, "shared").Change(true);
        RootToggle(cut, "left").Change(true);
        RootToggle(cut, "left").Change(false);
        Assert.AreEqual("Explicit", Row(cut, "shared").GetAttribute("data-resource-state"));
        CollectionAssert.AreEqual(new[] { Shared }, requests[^1].Composition!.UnitRoots.ToArray());
        cut.Find("input[type=search]").Input("publisher/distribution");
        Assert.HasCount(1, cut.FindAll("[data-resource-name]"));
    }

    [TestMethod]
    public void RefusedClosureHidesUnavailableTargetsAndDoesNotProduceAReview()
    {
        using var culture = new TestCultureScope("en-US");
        var requested = Request([Left], [new("1.0.0", Fingerprint, "profile-peer")]);
        BootstrapProfileSelection? observed = null;
        using var context = Context(new PreviewClient((request, _) =>
        {
            observed = request;
            return Task.FromResult(Preview(request, [],
                [new(Address(Left), "peer", "foreign-origin-private-value", "Unavailable", false)],
                [new(Address(Left), "peer", "definition.provider", "ModelProvider", "catalog-reference-ambiguous")]));
        }));
        var reviewCount = 0;
        var cut = context.Render<BootstrapResourceSelector>(parameters => parameters.Add(value => value.Selection, requested)
            .Add(value => value.Target, Scope).Add(value => value.Catalogue, [Left, Shared]).Add(value => value.Review, _ => reviewCount++));

        Assert.Contains("Several publications", cut.Markup);
        Assert.Contains("peer (ModelProvider)", cut.Markup);
        Assert.DoesNotContain("foreign-origin-private-value", cut.Markup);
        Assert.IsTrue(cut.Find("[data-testid='bootstrap-resource-review']").HasAttribute("disabled"));
        Assert.AreEqual(0, reviewCount);
        Assert.AreEqual("profile-peer", observed?.Composition?.Profiles.Single().LocalProfile);
    }

    [TestMethod]
    public void ProfileMembershipKeepsADeduplicatedResourceWhenItsExplicitRootIsRemoved()
    {
        using var culture = new TestCultureScope("en-US");
        var requested = Request([Shared], [new("1.0.0", Fingerprint, "profile-peer")]);
        BootstrapProfileSelection? observed = null;
        using var context = Context(new PreviewClient((request, _) =>
        {
            observed = request;
            var preview = Preview(request with { Composition = request.Composition! with { UnitRoots = [Shared] } });
            var plan = preview.DeclarativePlan!;
            return Task.FromResult(preview with { DeclarativePlan = plan with { Actions = [plan.Actions.Single() with { Reasons = ["profile:profile-peer"] }] } });
        }));
        var cut = context.Render<BootstrapResourceSelector>(parameters => parameters.Add(value => value.Selection, requested)
            .Add(value => value.Target, Scope).Add(value => value.Catalogue, [Shared, Shared]));

        Assert.AreEqual("Explicit", Row(cut, "shared").GetAttribute("data-resource-state"));
        RootToggle(cut, "shared").Change(false);
        Assert.HasCount(1, cut.FindAll("[data-resource-name='shared']"));
        Assert.AreEqual("Required", Row(cut, "shared").GetAttribute("data-resource-state"));
        Assert.IsTrue(RootToggle(cut, "shared").HasAttribute("disabled"));
        Assert.Contains("Included in profile profile-peer", Row(cut, "shared").TextContent);
        Assert.IsEmpty(observed!.Composition!.UnitRoots);
        Assert.HasCount(1, observed.Composition.Profiles);
    }

    [TestMethod]
    public async Task OutOfOrderPreviewCannotRestoreAnObsoleteClosureAsync()
    {
        using var culture = new TestCultureScope("en-US");
        var first = new TaskCompletionSource<BootstrapCompositionPreview>(TaskCreationOptions.RunContinuationsAsynchronously);
        BootstrapProfileSelection? stale = null;
        var superseded = CancellationToken.None;
        using var context = Context(new PreviewClient((request, cancellationToken) =>
        {
            if (request.Composition!.UnitRoots.Count == 1)
            {
                stale = request;
                superseded = cancellationToken;
                return first.Task;
            }
            return Task.FromResult(Preview(request));
        }));
        var cut = context.Render<BootstrapResourceSelector>(parameters => parameters.Add(value => value.Selection, Request())
            .Add(value => value.Target, Scope).Add(value => value.Catalogue, [Left, Right, Shared]));
        var oldChange = RootToggle(cut, "left").ChangeAsync(new() { Value = true });
        cut.WaitForAssertion(() => Assert.IsNotNull(stale));
        await RootToggle(cut, "right").ChangeAsync(new() { Value = true });
        Assert.IsTrue(superseded.IsCancellationRequested);
        first.SetResult(Preview(stale!, [Shared], [Edge(Address(Left), Address(Shared), "obsolete")],
            [new(Address(Left), "obsolete", "definition.parameter", "Parameter", "reference-unavailable")]));
        await oldChange;

        Assert.AreEqual("Available", Row(cut, "shared").GetAttribute("data-resource-state"));
        Assert.DoesNotContain("obsolete", cut.Markup);
        Assert.IsFalse(cut.Find("[data-testid='bootstrap-resource-review']").HasAttribute("disabled"));
    }

    [TestMethod]
    public void BootstrapOpensAnExactLocalAndSourcePlanWithoutSubmittingAnApplication()
    {
        using var culture = new TestCultureScope("en-US");
        using var server = new CatalogueApi();
        using var http = new HttpClient(server) { BaseAddress = new("https://console.test/") };
        using var context = Context(new BootstrapProfilesApiClient(http));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo($"/settings/bootstrap?units=true&sourceScope={Uri.EscapeDataString(Origin.ScopeRef.Value)}"
            + $"&publisher={Origin.SourcePublisher}&source={Origin.SourceName}&versionUid={Origin.SourceVersionUid:D}&channel={Origin.Channel}&snapshotUid={Origin.SnapshotUid:D}&catalog={Origin.CatalogName}");
        var cut = context.Render<BootstrapProfiles>();
        cut.Find("[data-testid='bootstrap-unit-target']").Change(Workspace.ToString("D"));
        RootToggle(cut, "left").Change(true);
        Assert.AreEqual(Left, server.PreviewRequest!.Composition!.UnitRoots.Single());
        Assert.AreEqual(Shared, server.PreviewRequest.Composition.DependencyCandidates!.Single());
        Assert.AreEqual(new BootstrapApplicationTarget(Tenant, Workspace), server.PreviewRequest.Target);
        Assert.AreEqual(BootstrapDeclarativeSelectionMode.Explicit, server.PreviewRequest.DeclarativePlanOptions?.Mode);
        Assert.Contains($"/snapshots/{Origin.SnapshotUid:D}/catalogs?scopeRef={Uri.EscapeDataString(Origin.ScopeRef.Value)}",
            server.Paths.Single(path => path.StartsWith("/api/sources/", StringComparison.Ordinal)));
        cut.Find("[data-testid='bootstrap-resource-review']").Click();
        Assert.Contains(Fingerprint, cut.Find("[data-testid='bootstrap-declarative-plan']").TextContent);
        Assert.IsFalse(cut.Find("[data-testid='bootstrap-workspace-approval-open']").HasAttribute("disabled"));
        Assert.IsFalse(server.Paths.Contains("/api/bootstrap/applications"));
    }

    private static BunitContext Context(IBootstrapProfilesApiClient client)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton(client);
        return context;
    }

    private static BootstrapProfileSelection Request(IReadOnlyList<BootstrapCatalogUnitPin>? roots = null, IReadOnlyList<BootstrapPinnedProfile>? profiles = null) =>
        new([], new(Tenant, Workspace))
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, profiles ?? [], roots ?? []),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 512)
        };

    private static BootstrapCatalogUnitPin Pin(string name, bool source = false) => new(
        new(new(source ? "source.publisher.distribution" : "local", "units"), new("Parameter", ResourceNamespace.Default, name, "1.0.0")),
        new string('1', 64), new string('2', 64), new string('3', 64), source ? null : Installation,
        source ? new(Origin, Installation, new string('4', 64)) : null);

    private static ScopedResourceAddress Address(BootstrapCatalogUnitPin pin) => new(Scope, pin.Reference.Manifest.Namespace,
        pin.Reference.Manifest.Kind, pin.Reference.Manifest.Name);

    private static BootstrapCompositionDependencyEdge Edge(ScopedResourceAddress consumer, ScopedResourceAddress target, string reason, bool persisted = false) =>
        new(consumer, reason, target.ToString(), persisted ? "Persisted" : "Declared", !persisted,
            persisted ? new(Installation, 1, "etag", null) : null)
        { TargetAddress = target };

    private static BootstrapCompositionPreview Preview(BootstrapProfileSelection selection,
        IReadOnlyList<BootstrapCatalogUnitPin>? dependencies = null, IReadOnlyList<BootstrapCompositionDependencyEdge>? edges = null,
        IReadOnlyList<BootstrapCompositionDependencyIssue>? issues = null)
    {
        var roots = selection.Composition!.UnitRoots.Select(pin => new BootstrapCompositionRootEvidence(Address(pin), pin.ContentDigest, pin)).ToArray();
        var discovered = (dependencies ?? []).Select(pin => new BootstrapCompositionRootEvidence(Address(pin), pin.ContentDigest, pin)).ToArray();
        var actions = roots.Concat(discovered).Select(root => new BootstrapDeclarativePlanAction(root.Target.ToString(), BootstrapDeclarativeActionKind.Create,
            root.Target.Address, root.Target.ScopeRef, root, null, null, [], [])).ToList();
        if (edges?.Any(edge => edge.TargetAddress == Installed) == true)
            actions.Add(new(Installed.ToString(), BootstrapDeclarativeActionKind.Retain, Installed.Address, Installed.ScopeRef, null,
                new(Installation, 1, "etag", null), null, [], []));
        var profiles = selection.Composition.Profiles.Select(pin => new BootstrapProfileRevisionEvidence(pin.LocalProfile!, pin.Version,
            pin.Digest, pin.Digest, null, [])).ToArray();
        var conflicts = issues ?? [];
        return new([], BootstrapProfileScope.Workspace, selection.Target, [], Fingerprint, [])
        {
            Composition = new(BootstrapCompositionContract.Format, Fingerprint, profiles, roots)
            { Dependencies = new(conflicts.Count == 0, roots.Concat(discovered).Select(root => root.Target).ToArray(), discovered, edges ?? [], conflicts, []) },
            DeclarativePlan = new("agentstration-bootstrap-application-plan-v1", Fingerprint, Installation, BootstrapDeclarativeSelectionMode.Explicit,
                new(BootstrapProfileScope.Workspace, Scope, null), null, 512, profiles, actions, conflicts.Select(issue => new BootstrapDeclarativePlanIssue(issue.Code)).ToArray())
        };
    }

    private static AngleSharp.Dom.IElement Row<T>(IRenderedComponent<T> cut, string name) where T : IComponent =>
        cut.Find($"[data-resource-name='{name}']");

    private static AngleSharp.Dom.IElement RootToggle<T>(IRenderedComponent<T> cut, string name) where T : IComponent =>
        Row(cut, name).QuerySelector("input[type=checkbox]")!;

    private sealed class PreviewClient(Func<BootstrapProfileSelection, CancellationToken, Task<BootstrapCompositionPreview>> preview) : IBootstrapProfilesApiClient
    {
        public Task<BootstrapCompositionPreview> PreviewAsync(BootstrapProfileSelection selection, CancellationToken cancellationToken) => preview(selection, cancellationToken);
        public Task<BootstrapProfileFiles> GetFilesAsync(BootstrapProfileFilesRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BootstrapManagementView> GetAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BootstrapProfileSummary> GetSourceProfileAsync(BootstrapSourceProfileSelection selection, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<BootstrapBindingTargetOption>> GetBindingTargetsAsync(BootstrapBindingTargetsRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BootstrapWorkspaceDestination> PreviewWorkspaceDestinationAsync(BootstrapWorkspaceDestinationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BootstrapApplicationResource> ApplyAsync(BootstrapProfileSelection selection, string expectedDigest, CancellationToken cancellationToken, Guid? requestId = null) => throw new NotSupportedException();
        public Task<BootstrapApplicationResource> CancelAsync(string applicationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BootstrapApplicationResource?> GetApplicationAsync(string applicationId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class CatalogueApi : HttpMessageHandler
    {
        public BootstrapProfilePreviewRequest? PreviewRequest { get; private set; }
        public List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(request.RequestUri.PathAndQuery);
            if (path == "/api/bootstrap/profiles")
                return Json(new BootstrapManagementView(new(null, false, [], []), [new(Tenant, "tenant", "Tenant")],
                    [new(Tenant, "tenant", "Tenant", Workspace, "workspace", "Workspace")], []));
            if (path == "/api/resource-manifest-catalog")
            {
                var response = Json(Index(Left));
                response.Headers.Add("X-Agentstration-Installation-Uid", Installation.ToString("D"));
                return response;
            }
            if (path.StartsWith("/api/sources/", StringComparison.Ordinal))
                return Json(new[] { new SourceCatalogView(new(Installation, Origin.SourceVersionUid, "1.0.0", Origin.Channel,
                    Origin.SnapshotUid, Shared.Source!.SnapshotDigest, Origin.CatalogKind, Origin.CatalogName, "catalog.yaml"), "Units", null, [], [])
                { ManifestIndex = Index(Shared) } });
            if (path == "/api/bootstrap/profiles/preview")
            {
                PreviewRequest = await request.Content!.ReadFromJsonAsync<BootstrapProfilePreviewRequest>(cancellationToken);
                return Json(Preview(new([], PreviewRequest!.Target) { Composition = PreviewRequest.Composition }, [Shared],
                    [Edge(Address(Left), Address(Shared), "parameter")]));
            }
            throw new InvalidOperationException($"Unexpected request: {path}");
        }

        private static ResourceManifestCatalogIndex Index(BootstrapCatalogUnitPin pin) => new(new(pin.Reference.Catalog, pin.IndexDigest),
            [new() { Identity = pin.Reference.Manifest, Path = "unit.json", ContentDigest = pin.ContentDigest, CanonicalDigest = pin.CanonicalDigest }]);

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
