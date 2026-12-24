using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed class KnowledgeSelectionTests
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
        await page.Find("[data-testid=knowledge-unit-description]").InputAsync(new() { Value = "Edited unit" });
        await page.Find("#knowledge-definition-form").SubmitAsync(new());
        Assert.AreEqual(("/api/knowledge/alpha", "\"alpha\""), api.Writes.Single());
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
        var component = RenderBindings(context, api);
        await component.FindAll("button").Single(item => item.TextContent == "Review Tool offer").ClickAsync(new());
        Assert.Contains("Publish Tool offer", component.Markup);
        api.OtherPreview = true;
        await component.FindAll("button").Single(item => item.TextContent == "Review Tool offer").ClickAsync(new());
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
        var component = RenderBindings(context, api);
        await component.FindAll("button").Single(item => item.TextContent == "Review Tool offer").ClickAsync(new());
        await component.FindAll("button").Single(item => item.TextContent == "Publish Tool offer").ClickAsync(new());
        Assert.AreEqual(("/api/knowledge-bindings/local/tool-offers", "\"binding\""), api.Writes.Single());

        await component.FindAll("button").Single(item => item.TextContent == "Review Tool offer").ClickAsync(new());
        await component.Find("select").ChangeAsync(new() { Value = nameof(InitiatorIsolationMode.PerInitiatorIdentity) });
        Assert.DoesNotContain("Publish Tool offer", component.Markup);
        Assert.DoesNotContain("Review Tool offer", component.Markup);
        Assert.IsEmpty(component.FindAll("[role=status]"));
    }

    [TestMethod]
    public async Task ReviewingAPublishedOfferPreservesItsInclusionAndNamesAndCanChangeTheSelection()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi { WithOfferOperations = true };
        using var context = Console(api);
        var component = RenderBindings(context, api);

        await component.FindAll("button").Single(button => button.TextContent == "Review Tool offer").ClickAsync(new());
        var switches = component.FindAll("input[role=switch][aria-label='Include in offer']");
        Assert.HasCount(2, switches);
        Assert.IsTrue(switches[0].HasAttribute("checked"));
        Assert.IsFalse(switches[0].HasAttribute("disabled"));
        Assert.IsFalse(switches[1].HasAttribute("checked"));
        Assert.Contains("published_query", component.Markup);
        Assert.Contains("Published description", component.Markup);
        Assert.Contains("alpha_published_query", component.Markup);
        Assert.Contains("alpha_recall", component.Markup);

        await switches[0].ChangeAsync(false);
        await component.FindAll("input[role=switch][aria-label='Include in offer']")[1].ChangeAsync(true);
        await component.FindAll("button").Single(button => button.TextContent == "Publish Tool offer").ClickAsync(new());
        var selected = api.Review?.Operations.Single();
        Assert.IsNotNull(selected);
        Assert.AreEqual("recall", selected.Operation.Operation);
        Assert.AreEqual("recall", selected.Name);

        await component.FindAll("button").Single(button => button.TextContent == "Review Tool offer").ClickAsync(new());
        switches = component.FindAll("input[role=switch][aria-label='Include in offer']");
        Assert.IsFalse(switches[0].HasAttribute("checked"));
        Assert.IsTrue(switches[1].HasAttribute("checked"));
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

    private sealed class KnowledgeApi : HttpMessageHandler
    {
        public KnowledgeResource Alpha { get; } = Definition("alpha");
        public KnowledgeResource Bravo { get; } = Definition("bravo");
        public Task<HttpResponseMessage>? BravoResponse { get; set; }
        public List<(string Path, string ETag)> Writes { get; } = [];
        public int StatusReads { get; private set; }
        public bool OtherPreview { get; set; }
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
            Version = "1.0.0",
            Knowledge = new(ResourceScopeRef.Instance, ResourceNamespace.Default, KnowledgeKinds.Knowledge, Alpha.Name),
            KnowledgeUid = Alpha.Uid,
            DisplayName = Alpha.Name,
            PublishedAt = DateTimeOffset.UnixEpoch,
            Units = [new(unitUid, Alpha.Definition.Units.Single())]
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
                    name, "Proposed description", false, null, new(false, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5))));
        }

        private KnowledgeToolOfferPublication? ActiveOffer => publication ?? (WithOfferOperations
            ? new("offer", 1, Version, DateTimeOffset.UnixEpoch, [Operation("query") with
                { Name = "published_query", Description = "Published description" }])
            : null);

        public KnowledgeBindingResource VisibleBinding => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Binding,
            Uid = bindingUid,
            Metadata = new() { Name = "local" },
            ScopeRef = ResourceScopeRef.Instance,
            Generation = 1,
            ActiveToolOffer = ActiveOffer?.Digest,
            ToolOfferPublications = ActiveOffer is { } offer ? [offer] : [],
            Definition = new(Version, new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None), [])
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
            if (request.Method != HttpMethod.Get) Writes.Add((path, request.Headers.IfMatch.Single().Tag));
            if (path == "/api/knowledge/bravo" && BravoResponse is not null) return await BravoResponse;
            if (path == "/api/knowledge-bindings/local/tool-offers")
            {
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
                "/api/knowledge/alpha" => Reply(Alpha, "alpha"),
                "/api/knowledge/alpha/versions" => Reply(new PagedResponse<KnowledgeVersionResource>([Publication], null)),
                "/api/knowledge/alpha/versions/1.0.0" => Reply(Publication),
                "/api/datasources" => Reply(Array.Empty<DataSourceResource>()),
                "/api/stores" => Reply(new PagedResponse<StoreResource>([], null)),
                "/api/store-profiles" => Reply(new PagedResponse<StoreProfileDefinitionResource>([], null)),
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
