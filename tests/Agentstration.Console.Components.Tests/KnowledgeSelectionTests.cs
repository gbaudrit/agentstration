using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed partial class KnowledgeSelectionTests
{
    [TestMethod]
    [DataRow(HttpStatusCode.Forbidden)]
    [DataRow(HttpStatusCode.NotFound)]
    [DataRow(HttpStatusCode.OK)]
    public async Task FailedOrReplacedSelectionClearsTheEditableTargetUntilTheNextSuccessfulRead(HttpStatusCode status)
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/knowledge/definitions/{api.Alpha.Name}?uid={api.Alpha.Uid:D}#versions");
        var page = context.Render<KnowledgeDefinitionDetails>(parameters => parameters.Add(c => c.Name, api.Alpha.Name));
        await page.FindAll("button").Single(button => button.TextContent == "Open binding").ClickAsync(new());
        Assert.HasCount(1, page.FindComponents<KnowledgeLocalBindings>());

        api.BravoResponse = Task.FromResult(status is HttpStatusCode.OK
            ? Reply(api.Bravo with { Uid = Guid.NewGuid() })
            : new HttpResponseMessage(status) { Content = JsonContent.Create(new { title = "Unavailable" }) });
        navigation.NavigateTo($"/knowledge/definitions/{api.Bravo.Name}?uid={api.Bravo.Uid:D}#overview");
        page.Render(parameters => parameters.Add(c => c.Name, api.Bravo.Name));
        Assert.IsEmpty(page.FindComponents<KnowledgeLocalBindings>());
        Assert.IsEmpty(page.FindAll("#knowledge-definition-form"));
        Assert.IsEmpty(api.Writes);

        navigation.NavigateTo($"/knowledge/definitions/{api.Alpha.Name}?uid={api.Alpha.Uid:D}#definition/configuration");
        page.Render(parameters => parameters.Add(c => c.Name, api.Alpha.Name));
        Assert.IsNotEmpty(page.FindAll("#knowledge-definition-form"));
    }

    [TestMethod]
    public async Task LateResponseCannotReplaceTheMoreRecentSelectionOrItsETag()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = new KnowledgeApi { BravoResponse = pending.Task };
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/knowledge/definitions/bravo#overview");
        var page = context.Render<KnowledgeDefinitionDetails>(parameters => parameters.Add(c => c.Name, api.Bravo.Name));
        Assert.IsEmpty(page.FindAll("#knowledge-definition-form"));
        navigation.NavigateTo("/knowledge/definitions/alpha#definition/configuration");
        page.Render(parameters => parameters.Add(c => c.Name, api.Alpha.Name));
        var renders = page.RenderCount;
        pending.SetResult(Reply(api.Bravo, "bravo"));
        page.WaitForAssertion(() => Assert.IsGreaterThan(renders, page.RenderCount));
        await page.InvokeAsync(() => page.Find("[data-testid=knowledge-unit-description]")
            .InputAsync(new() { Value = "Edited unit" }));
        await page.Find("#knowledge-definition-form").SubmitAsync(new());
        Assert.AreEqual(("/api/knowledge/alpha", "\"alpha\""), api.Writes.Single());
    }

    [TestMethod]
    [DataRow("en-US", "Active", "Historical", "Retired")]
    [DataRow("fr-FR", "Active", "Historique", "Retirée")]
    public async Task MajorStateChangesRequireConfirmationAndTheLatestDefinitionETag(
        string culture, string active, string historical, string retired)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new KnowledgeApi { WithRelease = true };
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/knowledge/definitions/alpha#versions");
        var page = context.Render<KnowledgeDefinitionDetails>(parameters => parameters.Add(c => c.Name, api.Alpha.Name));
        string State() => page.Find("[data-testid=knowledge-major-state]").TextContent;
        StringAssert.Contains(State(), active);
        await page.Find("[data-testid=knowledge-major-toggle]").ClickAsync(new());
        Assert.IsEmpty(api.Writes);
        await page.Find("[data-testid=knowledge-major-confirm]").ClickAsync(new());
        StringAssert.Contains(State(), historical);
        Assert.AreEqual(("/api/knowledge/alpha/majors/1", "\"alpha\""), api.Writes.Single());
        await page.Find("[data-testid=knowledge-major-retire]").ClickAsync(new());
        Assert.HasCount(1, api.Writes);
        await page.Find("[data-testid=knowledge-major-confirm]").ClickAsync(new());
        StringAssert.Contains(State(), retired);
        Assert.AreEqual(("/api/knowledge/alpha/majors/1", "\"Historical\""), api.Writes.Last());
        Assert.IsEmpty(page.FindAll("[data-testid=knowledge-major-toggle]"));
    }

    [TestMethod]
    public void ListLinksToTheExactKnowledgeDefinition()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var page = context.Render<KnowledgeDefinitionsPage>();

        var link = page.FindAll("a").Single(anchor => anchor.TextContent.Trim() == "alpha");
        StringAssert.Contains(link.GetAttribute("href")!, "/knowledge/definitions/alpha?");
        StringAssert.Contains(link.GetAttribute("href")!, api.Alpha.Uid.ToString("D"));
        Assert.IsEmpty(page.FindAll("#knowledge-definition-form, #knowledge-create-form"));
    }

    [TestMethod]
    [DataRow("address", "en-US", "does not match")]
    [DataRow("uid", "fr-FR", "ne correspond pas")]
    [DataRow("digest", "en-US", "does not match")]
    public void OnlyTheExactPublicationCanSupplyBindingReadinessAndToolOffers(string difference, string culture, string message)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new KnowledgeApi();
        using var context = Console(api);
        api.BindingVersion = difference switch
        {
            "address" => api.Version with { Address = api.Version.Address with { Name = "bravo-v1" } },
            "uid" => api.Version with { Uid = Guid.NewGuid() },
            _ => api.Version with { Digest = "other-digest" }
        };
        var component = RenderBindings(context, api);
        StringAssert.Contains(component.Find("[role=alert]").TextContent, message);
        Assert.IsEmpty(component.FindAll("[role=status]"));
        Assert.AreEqual(0, api.StatusReads);
        Assert.IsTrue(component.Find("button.button-primary").HasAttribute("disabled"));
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    public async Task APreviewFromAnotherBindingCannotBePublishedEvenAfterAValidPreview()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var component = RenderVersions(context, api);
        DataSourceScreenTestSupport.Select(component, OfferPath);
        Assert.Contains("Publish Tool offer", component.Markup);
        DataSourceScreenTestSupport.Select(component, "versions");
        api.OtherPreview = true;
        DataSourceScreenTestSupport.Select(component, OfferPath);
        Assert.IsNotEmpty(component.FindAll("[role=alert]"));
        Assert.DoesNotContain("Publish Tool offer", component.Markup);
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    public async Task TheReviewedBindingCanBePublishedUntilItsDraftChanges()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var component = RenderVersions(context, api);
        DataSourceScreenTestSupport.Select(component, OfferPath);
        await component.FindAll("button").Single(item => item.TextContent == "Publish Tool offer").ClickAsync(new());
        Assert.AreEqual(("/api/knowledge-bindings/local/tool-offers", "\"binding\""), api.Writes.Single());

        DataSourceScreenTestSupport.Select(component, "definition/configuration");
        await BindingEditor(component).Find("select:not([data-testid=knowledge-binding-select])").ChangeAsync(new() { Value = nameof(InitiatorIsolationMode.PerInitiatorIdentity) });
        DataSourceScreenTestSupport.Select(component, OfferPath);
        Assert.DoesNotContain("Publish Tool offer", component.Markup);
        Assert.Contains("Save or discard binding changes", component.Markup);
        Assert.HasCount(1, api.Writes);
    }

    [TestMethod]
    public async Task ReviewingAPublishedOfferPreservesItsInclusionAndNamesAndCanChangeTheSelection()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi { WithOfferOperations = true };
        using var context = Console(api);
        var component = RenderVersions(context, api);
        DataSourceScreenTestSupport.Select(component, OfferPath);
        Assert.Contains("Tool offer published.", component.Markup);
        var switches = component.FindAll("input[role=switch][aria-label^='Include in offer · ']");
        Assert.HasCount(2, switches);
        Assert.AreEqual("Include in offer · alpha_published_query", switches[0].GetAttribute("aria-label"));
        Assert.AreEqual("Include in offer · alpha_recall", switches[1].GetAttribute("aria-label"));
        Assert.IsTrue(switches[0].HasAttribute("checked"));
        Assert.IsFalse(switches[0].HasAttribute("disabled"));
        Assert.IsFalse(switches[1].HasAttribute("checked"));
        Assert.Contains("published_query", component.Markup);
        await component.Find(EditOffer).ClickAsync();
        Assert.Contains("Published description", component.Markup);
        await component.Find("[data-testid=knowledge-close-offer]").ClickAsync();
        Assert.Contains("alpha_published_query", component.Markup);
        Assert.Contains("alpha_recall", component.Markup);

        await component.FindAll("input[role=switch][aria-label^='Include in offer · ']")[0].ChangeAsync(false);
        Assert.Contains("Draft offer.", component.Markup);
        await component.FindAll("input[role=switch][aria-label^='Include in offer · ']")[1].ChangeAsync(true);
        await component.FindAll("button").Single(button => button.TextContent == "Publish Tool offer").ClickAsync(new());
        Assert.Contains("Tool offer published.", component.Markup);
        Assert.DoesNotContain("Draft offer.", component.Markup);
        var selected = api.Review?.Operations.Single();
        Assert.IsNotNull(selected);
        Assert.AreEqual("recall", selected.Operation.Operation);
        Assert.AreEqual("recall", selected.Name);

        switches = component.FindAll("input[role=switch][aria-label^='Include in offer · ']");
        Assert.IsFalse(switches[0].HasAttribute("checked"));
        Assert.IsTrue(switches[1].HasAttribute("checked"));
    }

    [TestMethod]
    public async Task AgentCanRestrictAFollowingOperationToTheOriginalReleaseWithoutChangingTheSharedOffer()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi { WithOfferOperations = true, WithRelease = true };
        using var context = Console(api);
        var binding = api.VisibleBinding;
        var offer = binding.ToolOfferPublications.Single();
        var operation = offer.Operations.Single();
        var model = new AgentEditorModel
        {
            Knowledge = [new("support", true, new(new(ResourceScopeRef.Instance, binding.Namespace, binding.Kind, binding.Name), binding.Uid),
                ToolOfferDigest: offer.Digest, Operations: [new(operation.UnitUid, operation.Name)])]
        };
        var page = context.Render<AgentKnowledgeConfiguration>(p => p.Add(c => c.Model, model)
            .Add(c => c.Scope, ResourceScopeRef.Instance));
        var toggle = "[data-testid=knowledge-snapshot-offer] input[role=switch]";
        Assert.IsFalse(page.Find(toggle).HasAttribute("checked"));
        await page.Find(toggle).ChangeAsync(true);
        var updated = model.Knowledge.Single();
        Assert.AreEqual(offer.Digest, updated.ToolOfferDigest);
        Assert.IsTrue(updated.Operations!.Single().PinKnowledgeRelease);
        StringAssert.Contains(page.Find("[data-testid=knowledge-snapshot-offer]").TextContent, "Use Knowledge 1.0.0 only");
        Assert.IsTrue(operation.Contract.Snapshot!.FollowMajor);
        Assert.IsEmpty(api.Writes);
        await page.Find(".selection input[role=switch]").ChangeAsync(false);
        Assert.IsEmpty(model.Knowledge.Single().Operations!);
        Assert.IsEmpty(page.FindAll(toggle));
    }

    [TestMethod]
    [DataRow("en-US", "Preview Tools", "Select a local binding", "No Tools are exposed")]
    [DataRow("fr-FR", "Prévisualiser les Tools", "Sélectionnez une liaison locale", "Cette configuration n’expose aucun Tool")]
    public async Task UnboundKnowledgeDistinguishesRequiredInputFromAnEmptyPreview(
        string culture, string action, string required, string empty)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var model = new AgentEditorModel { Name = "reader", Knowledge = [new("support", true, null)] };
        var page = context.Render<AgentKnowledgeConfiguration>(p => p.Add(c => c.Model, model)
            .Add(c => c.Scope, ResourceScopeRef.Instance));
        StringAssert.Contains(page.Find("[role=alert]").TextContent, required);
        Assert.IsFalse(page.FindAll("button").Any(button => button.TextContent == action));
        await page.Find(".assignment-actions .button-secondary").ClickAsync(new());
        await page.Find("dialog input[role=switch]").ChangeAsync(false);
        Assert.IsTrue(model.Knowledge.Single().Required);
        await page.Find("dialog .button-primary").ClickAsync(new());
        Assert.IsEmpty(page.FindAll("[role=alert]"));
        StringAssert.Contains(page.Find("[role=status]").TextContent, empty);
        await page.Find(".assignment-actions .button-secondary").ClickAsync(new());
        await page.Find("dialog input[role=switch]").ChangeAsync(true);
        await page.Find("dialog .button-primary").ClickAsync(new());
        StringAssert.Contains(page.Find("dialog [role=alert]").TextContent, required);
        Assert.IsFalse(model.Knowledge.Single().Required);
    }

    [TestMethod]
    public async Task DiscoveryIsAnIndependentBindingChoiceAndCanBeRemovedWithoutChangingTheQuery()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi { WithRelease = true, WithDiscovery = true };
        using var context = Console(api);
        var page = RenderBindings(context, api);
        var identity = page.FindAll("small[id$='-help']").Single(item => item.TextContent.Contains("default/news", StringComparison.Ordinal));
        StringAssert.Contains(identity.TextContent, "/instance · default/news");
        Assert.IsNotNull(page.Find($"select[aria-describedby='{identity.Id}']"));
        var discovery = "input[role=switch][aria-label='List Snapshots by publication date']";
        Assert.IsFalse(page.Find(discovery).HasAttribute("checked"));
        Assert.IsEmpty(page.FindAll("[data-testid=binding-discovery-tool]"));
        Assert.Contains("default/read-titles", page.Find("[data-testid=binding-query-tool]").TextContent);
        Assert.IsEmpty(page.FindAll("input[value=read-titles]"));
        await page.Find(discovery).ChangeAsync(true);
        var save = page.FindAll("button").Single(button => button.TextContent == "Save binding");
        Assert.IsFalse(save.HasAttribute("disabled"));
        Assert.IsEmpty(page.FindAll("[data-testid=binding-discovery-tool]"));
        await page.FindAll("button").Single(button => button.TextContent == "Save binding").ClickAsync(new());
        var unit = api.SavedBinding!.Units.Single();
        Assert.AreEqual("list-news", unit.PublishedDiscoveryTool?.Name);
        Assert.AreEqual("read-titles", unit.PublishedQueryTool?.Name);
        Assert.HasCount(2, unit.Operations);
        await page.Find(discovery).ChangeAsync(false);
        await page.FindAll("button").Single(button => button.TextContent == "Save binding").ClickAsync(new());
        unit = api.SavedBinding!.Units.Single();
        Assert.IsNull(unit.PublishedDiscoveryTool);
        Assert.AreEqual("read-titles", unit.PublishedQueryTool?.Name);
        Assert.AreEqual("query", unit.Operations.Single().Operation);
    }

    [TestMethod]
    public async Task ClearingTheTargetRemovesThePreviousResourceLinkAndHelp()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi { WithRelease = true, WithDiscovery = true };
        using var context = Console(api);
        var page = RenderBindings(context, api);
        var link = "a.resource-name-link";
        var select = page.FindAll("select").Single(control => control.TextContent.Contains("default/news", StringComparison.Ordinal));
        var help = select.GetAttribute("aria-describedby");
        Assert.IsNotNull(help);
        StringAssert.Contains(page.Find(link).GetAttribute("href")!, "/data-sources/news");
        await select.ChangeAsync("");
        Assert.IsEmpty(page.FindAll(link));
        Assert.IsEmpty(page.FindAll($"[id='{help}']"));
        await page.FindAll("button").Single(button => button.TextContent == "Save binding").ClickAsync(new());
        Assert.IsEmpty(api.SavedBinding!.Units);
        Assert.IsEmpty(page.FindAll(link));
    }

    [TestMethod]
    public void DirectProjectionOffersStatusUntilAHistoricalSnapshotIsSelected()
    {
        using var api = new KnowledgeApi();
        using var context = Console(api);
        context.Services.AddSingleton<IKnowledgeSourcesClient, KnowledgeSourcesApiClient>();
        var flow = new ResolvedKnowledgeFlowBinding("project", ResourceNamespace.Default, "1.0.0", false, null, null, "contract");
        var source = new ProjectionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ProjectionKinds.Projection,
            Uid = Guid.NewGuid(),
            Generation = 2,
            Metadata = new() { Name = "direct" },
            Definition = new() { DisplayName = "Direct" },
            Composition = new() { ProjectionFlow = flow, DependencyHash = "composition" }
        };
        var snapshot = new KnowledgeSnapshotResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Metadata = new() { Name = "historical" },
            KnowledgeSourceUid = source.Uid,
            KnowledgeSourceName = source.Name,
            KnowledgeSourceNamespace = source.Namespace,
            KnowledgeSourceGeneration = 1,
            RequestHash = "request",
            PublishedAt = DateTimeOffset.UnixEpoch,
            PublishedBy = Guid.NewGuid(),
            ProjectionId = "projection",
            ProjectionUid = Guid.NewGuid(),
            ProjectionFlow = flow,
            ProjectionFlowRunId = "flow-run"
        };
        var component = context.Render<KnowledgeContentAccess>(p => p.Add(c => c.SourceName, source.Name)
            .Add(c => c.Source, source).Add(c => c.Snapshots, [new(snapshot, KnowledgeSnapshotLifecycleState.Superseded)]));

        Assert.HasCount(1, component.FindAll("[data-testid=knowledge-retrieval-operation] option"));
        Assert.IsNotNull(component.Find("[data-testid=knowledge-retrieval-operation] option[value=get_status]"));
        component.Find("[data-testid=knowledge-retrieval-snapshot]").Change(snapshot.Name);
        Assert.HasCount(3, component.FindAll("[data-testid=knowledge-retrieval-operation] option"));
        component.Find("[data-testid=knowledge-retrieval-operation]").Change("read");
        component.Find("[data-testid=knowledge-retrieval-snapshot]").Change(string.Empty);
        Assert.HasCount(1, component.FindAll("[data-testid=knowledge-retrieval-operation] option"));
        Assert.IsEmpty(component.FindAll("[data-testid=knowledge-read-size]"));
    }

    private static BunitContext Console(KnowledgeApi api)
    {
        var context = new BunitContext().WithCollectionPresentation().WithResourceListContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api, disposeHandler: false) { BaseAddress = new("https://agentstration.test/") };
        context.Services.AddSingleton(_ => http);
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<KnowledgeDefinitionsApiClient>();
        context.Services.AddSingleton<IStoresClient, StoresApiClient>();
        context.Services.AddSingleton<IDataSourcesClient, DataSourcesApiClient>();
        return context;
    }

    private static IRenderedComponent<KnowledgeLocalBindings> RenderBindings(BunitContext context, KnowledgeApi api) =>
        context.Render<KnowledgeLocalBindings>(p => p.Add(v => v.Owner, ResourceScopeRef.Instance)
            .Add(v => v.CanEdit, true).Add(v => v.Publication, api.Publication).Add(v => v.Existing, api.VisibleBinding));

    private static HttpResponseMessage Reply<T>(T value, string etag = "binding") => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(value),
        Headers = { ETag = new($"\"{etag}\"") }
    };

    private static HttpResponseMessage Failure(HttpStatusCode status) =>
        new(status) { Content = JsonContent.Create(new { title = "Unavailable" }) };

    private sealed class KnowledgeApi : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Preview { get; set; }
        public KnowledgeResource Alpha { get; } = Definition("alpha");
        public KnowledgeResource Bravo { get; } = Definition("bravo");
        public Task<HttpResponseMessage>? AlphaResponse { get; set; }
        public int AlphaReads { get; private set; }
        public HttpStatusCode? AlphaWriteFailure { get; set; }
        public HttpResponseMessage? BindingWriteFailure { get; set; }
        public HttpResponseMessage? ProfileVersionFailure { get; init; }
        public string? ProfileVersionRequest { get; private set; }
        public HttpResponseMessage? MajorFailure { get; init; }
        public TaskCompletionSource? MajorRelease { get; init; }
        public ResourceGovernance BindingGovernance { get; init; } = ResourceGovernance.User;
        public bool WithSecondVersion { get; init; }
        public Guid SecondVersionUid { get; } = Guid.NewGuid();
        public HttpStatusCode? VersionsFailure { get; set; }
        public Task<HttpResponseMessage>? BravoResponse { get; set; }
        public List<(string Path, string ETag)> Writes { get; } = [];
        public int StatusReads { get; private set; }
        public bool OtherPreview { get; set; }
        public bool WithRelease { get; init; }
        public bool WithDiscovery { get; init; }
        public KnowledgeBindingDefinition? SavedBinding { get; private set; }
        private readonly Guid newsUid = Guid.NewGuid();
        public bool WithOfferOperations { get; init; }
        public KnowledgeToolOfferReview? Review { get; private set; }
        private KnowledgeToolOfferPublication? publication;
        private readonly Guid bindingUid = Guid.NewGuid();
        private readonly Guid unitUid = Guid.NewGuid();
        private readonly Guid toolUid = Guid.NewGuid();
        private readonly Guid providerUid = Guid.NewGuid();
        public KnowledgeVersionReference Version { get; } = new(
            new(ResourceScopeRef.Instance, ResourceNamespace.Default, KnowledgeKinds.Version, "alpha-v1"), Guid.NewGuid(), "digest");
        public KnowledgeVersionReference? BindingVersion { get; set; }
        public KnowledgeVersionResource Publication => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = ResourceScopeRef.Instance,
            Kind = KnowledgeKinds.Version,
            Uid = Version.Uid,
            Metadata = new() { Name = Version.Address.Name },
            Digest = Version.Digest,
            Manifest = WithRelease ? new([new("alpha", "titles", "1.0.0", "definition", "contract", "model",
                [new("title")], ["news"], true, true, WithDiscovery
                    ? [new("list-news", "1.0.0", "digest", false, false) { Discovery = true }] : []) { Discovery = WithDiscovery }]) : null,
            Components = WithDiscovery ? [new("alpha", "titles", Guid.NewGuid(), Guid.NewGuid(), "defaults") { SourceUid = newsUid }] : null,
            Version = "1.0.0",
            Knowledge = new(ResourceScopeRef.Instance, ResourceNamespace.Default, KnowledgeKinds.Knowledge, Alpha.Name),
            KnowledgeUid = Alpha.Uid,
            DisplayName = Alpha.Name,
            PublishedAt = DateTimeOffset.UnixEpoch,
            Units = [new(unitUid, WithDiscovery
                ? Alpha.Definition.Units.Single() with { Requirements = new([new("query")]) }
                : Alpha.Definition.Units.Single())]
        };

        private IReadOnlyList<KnowledgeUnitToolOffer> Offered => WithOfferOperations
            ? [Operation("query"), Operation("recall")] : [];

        private KnowledgeUnitToolOffer Operation(string name)
        {
            var tool = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default, "Tool", name);
            var provider = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default, "ToolProvider", "provider");
            var source = new KnowledgeOperationToolReference(tool, toolUid, 1, provider, providerUid, 1, name);
            return new(unitUid, "alpha", new(name), name, "Proposed description",
                new(source, "mapping", JsonSerializer.SerializeToElement(new { type = "object" }), null,
                    name, "Proposed description", false, null, new(false, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)))
                {
                    Snapshot = WithRelease && name == "query" ? new("ReadNews", "1.0.0", "1.0.0", ["news"], true, true) : null
                });
        }

        private KnowledgeToolOfferPublication? ActiveOffer => publication ?? (WithOfferOperations
            ? new("offer", 1, Version, DateTimeOffset.UnixEpoch, [Operation("query") with
                { Name = "published_query", Description = "Published description" }])
            : null);

        public StoreProfileDefinitionResource Profile { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = ResourceScopeRef.Instance,
            Kind = StoreProfileKinds.Definition,
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "articles" },
            Definition = new("Articles",
                new(new(ResourceScopeRef.Instance, ResourceNamespace.Default, StorageResourceKinds.Storage, "backend"), Guid.NewGuid(), 1, "digest"),
                new("documents", "1.0.0", "version"), JsonSerializer.SerializeToElement(new { }), [])
        };

        public KnowledgeBindingResource VisibleBinding => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Binding,
            Governance = BindingGovernance,
            Uid = bindingUid,
            Metadata = new() { Name = "local" },
            ScopeRef = ResourceScopeRef.Instance,
            Generation = 1,
            ActiveToolOffer = ActiveOffer?.Digest,
            ToolOfferPublications = ActiveOffer is { } offer ? [offer] : [],
            Definition = SavedBinding ?? new(Version, new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None),
                WithDiscovery ? [new(unitUid, [new("query")],
                    DataSource: new(new(ResourceScopeRef.Instance, ResourceNamespace.Default, DataSourceResourceKinds.DataSource, "news"), newsUid, 1),
                    PublishedQueryTool: new("read-titles", ResourceScopeRef.Instance, ResourceNamespace.Default))] : [])
        };

        private static KnowledgeResource Definition(string name) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Knowledge,
            ScopeRef = ResourceScopeRef.Instance,
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = name },
            Definition = new(name, [new(name, "Unit", false, new([]))])
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/agents/knowledge-preview")
            {
                if (Preview is not null) return await Preview(request, token);
                return Reply(new Agentstration.Agents.AgentKnowledgePreview([], [], []));
            }
            if (request.Method != HttpMethod.Get) Writes.Add((path, request.Headers.IfMatch.Single().Tag));
            if (request.Method == HttpMethod.Get && path.StartsWith("/api/store-profiles/articles/versions/", StringComparison.Ordinal)
                && ProfileVersionFailure is { } profileFailure)
            {
                ProfileVersionRequest = request.RequestUri!.PathAndQuery;
                return profileFailure;
            }
            if (path == "/api/knowledge-bindings/local" && request.Method == HttpMethod.Put)
            {
                if (BindingWriteFailure is not null) return BindingWriteFailure;
                SavedBinding = await request.Content!.ReadFromJsonAsync<KnowledgeBindingDefinition>(token);
                return Reply(VisibleBinding);
            }
            if (path == "/api/knowledge/alpha/majors/1")
            {
                if (MajorFailure is not null) return MajorFailure;
                if (MajorRelease is not null) await MajorRelease.Task.WaitAsync(token);
                var change = await request.Content!.ReadFromJsonAsync<SetKnowledgeMajorStateRequest>(token);
                Assert.IsNotNull(change);
                return Reply(Alpha with { MajorStates = new Dictionary<int, KnowledgeMajorState> { [1] = change.State } },
                    change.State.ToString());
            }
            if (path == "/api/knowledge/alpha")
            {
                if (request.Method == HttpMethod.Get)
                {
                    AlphaReads++;
                    if (AlphaResponse is not null) return await AlphaResponse;
                }
                else if (AlphaWriteFailure is { } failure) return Failure(failure);
                return Reply(Alpha, "alpha");
            }
            if (path == "/api/knowledge/bravo" && BravoResponse is not null) return await BravoResponse;
            if (path == "/api/knowledge-bindings/local/tool-offers")
            {
                if (BindingWriteFailure is not null) return BindingWriteFailure;
                Review = await request.Content!.ReadFromJsonAsync<KnowledgeToolOfferReview>(token);
                Assert.IsNotNull(Review);
                var operations = Review.Operations.Select(choice => Operation(choice.Operation.Operation) with
                {
                    Name = choice.Name!,
                    Description = choice.Description
                }).ToArray();
                publication = new("updated-offer", 1, Version, DateTimeOffset.UnixEpoch, operations);
                return Reply(publication);
            }
            if (path == "/api/knowledge-bindings/local/readiness") StatusReads++;
            return path switch
            {
                "/api/knowledge" => Reply(new PagedResponse<KnowledgeResource>([Alpha, Bravo], null)),
                "/api/knowledge/alpha/versions" when VersionsFailure is { } status => Failure(status),
                "/api/knowledge/alpha/versions" => Reply(new PagedResponse<KnowledgeVersionResource>(WithSecondVersion
                    ? [Publication, Publication with { Uid = SecondVersionUid, Metadata = new() { Name = "alpha-v2" }, Version = "2.0.0", Digest = "other" }]
                    : [Publication], null)),
                "/api/knowledge/alpha/versions/1.0.0" => Reply(Publication),
                "/api/datasources" => Reply<DataSourceResource[]>(WithDiscovery ? [new()
                {
                    ApiVersion = ResourceApiVersions.CoreV1, ScopeRef = ResourceScopeRef.Instance,
                    Kind = DataSourceResourceKinds.DataSource, Uid = newsUid, Generation = 1,
                    Metadata = new() { Name = "news" }, Definition = new()
                    { DisplayName = "News", Enabled = true, Profile = new("web-builtin", ResourceScopeRef.Instance) }
                }] : []),
                "/api/datasourcequeries/tools" => Reply<DataSourceQueryToolPublication[]>([
                    new(new("read-titles", ResourceScopeRef.Instance, ResourceNamespace.Default), Guid.NewGuid(), "titles", "1.0.0", null, null),
                    new(new("another-query", ResourceScopeRef.Instance, ResourceNamespace.Default), Guid.NewGuid(), "another", "1.0.0", null, null),
                    new(new("list-news", ResourceScopeRef.Instance, ResourceNamespace.Default), Guid.NewGuid(), "titles", "1.0.0", null, null)
                    {
                        Snapshot = new("list-news", "1.0.0", "1.0.0", ["news"], false, false) { Discovery = true }
                    }
                ]),
                "/api/stores" => Reply(new PagedResponse<StoreResource>([], null)),
                "/api/store-profiles" => Reply(new PagedResponse<StoreProfileDefinitionResource>(
                    ProfileVersionFailure is null ? [] : [Profile], null)),
                "/api/knowledge-bindings" => Reply(new PagedResponse<KnowledgeBindingResource>([VisibleBinding], null)),
                "/api/knowledge-bindings/local" => Reply(VisibleBinding with
                {
                    Definition = VisibleBinding.Definition with { Version = BindingVersion ?? Version }
                }),
                "/api/knowledge-bindings/local/readiness" => Reply(new KnowledgeBindingStatus(true, [])),
                "/api/knowledge-bindings/local/tool-offers/preview" => Reply(new KnowledgeToolOfferProposal(
                    OtherPreview ? Guid.NewGuid() : bindingUid, 1, Version, "proposal", Offered, [])),
                _ => throw new AssertFailedException(path)
            };
        }
    }
}
