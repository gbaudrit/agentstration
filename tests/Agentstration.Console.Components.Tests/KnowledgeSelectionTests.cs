using System.Net;
using System.Net.Http.Json;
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
        await page.FindAll("button").Single(button => button.TextContent == "Read version").ClickAsync(new());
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
    public async Task OnlyTheExactPublicationCanSupplyBindingReadinessAndToolOffers(string difference, string culture, string message)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var component = RenderBindings(context, api);
        api.BindingVersion = difference switch
        {
            "address" => api.Version with { Address = api.Version.Address with { Name = "bravo-v1" } },
            "uid" => api.Version with { Uid = Guid.NewGuid() },
            _ => api.Version with { Digest = "other-digest" }
        };
        await ReadBindingAsync(component);
        StringAssert.Contains(component.Find("[role=alert]").TextContent, message);
        Assert.IsEmpty(component.FindAll("[role=status]"));
        Assert.AreEqual(0, api.StatusReads);
        Assert.HasCount(1, component.FindAll("button.button-secondary"));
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
        await ReadBindingAsync(component);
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
        await ReadBindingAsync(component);
        await component.FindAll("button").Single(item => item.TextContent == "Review Tool offer").ClickAsync(new());
        await component.FindAll("button").Single(item => item.TextContent == "Publish Tool offer").ClickAsync(new());
        Assert.AreEqual(("/api/knowledge-bindings/local/tool-offers", "\"binding\""), api.Writes.Single());

        await component.FindAll("button").Single(item => item.TextContent == "Review Tool offer").ClickAsync(new());
        await component.Find("select").ChangeAsync(new() { Value = nameof(InitiatorIsolationMode.PerInitiatorIdentity) });
        Assert.DoesNotContain("Publish Tool offer", component.Markup);
        Assert.DoesNotContain("Review Tool offer", component.Markup);
        Assert.IsEmpty(component.FindAll("[role=status]"));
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
            .Add(v => v.CanEdit, true).Add(v => v.Publication, api.Publication));

    private static async Task ReadBindingAsync(IRenderedComponent<KnowledgeLocalBindings> component)
    {
        await component.Find("input[type=text]").InputAsync(new() { Value = "local" });
        await component.Find("button.button-secondary").ClickAsync(new());
    }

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
        private readonly Guid bindingUid = Guid.NewGuid();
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
            Units = [new(Guid.NewGuid(), Alpha.Definition.Units.Single())]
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

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method != HttpMethod.Get) Writes.Add((path, request.Headers.IfMatch.Single().Tag));
            if (path == "/api/knowledge/bravo" && BravoResponse is not null) return BravoResponse;
            if (path == "/api/knowledge-bindings/local/readiness") StatusReads++;
            return Task.FromResult(path switch
            {
                "/api/knowledge" => Reply(new PagedResponse<KnowledgeResource>([Alpha, Bravo], null)),
                "/api/knowledge/alpha" => Reply(Alpha, "alpha"),
                "/api/knowledge/alpha/versions/1.0.0" => Reply(Publication),
                "/api/datasources" => Reply(Array.Empty<DataSourceResource>()),
                "/api/stores" => Reply(new PagedResponse<StoreResource>([], null)),
                "/api/store-profiles" => Reply(new PagedResponse<StoreProfileDefinitionResource>([], null)),
                "/api/knowledge-bindings/local" => Reply(new KnowledgeBindingResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = KnowledgeKinds.Binding,
                    Uid = bindingUid,
                    Metadata = new() { Name = "local" },
                    ScopeRef = ResourceScopeRef.Instance,
                    Generation = 1,
                    Definition = new(BindingVersion ?? Version, new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None), [])
                }),
                "/api/knowledge-bindings/local/readiness" => Reply(new KnowledgeBindingStatus(true, [])),
                "/api/knowledge-bindings/local/tool-offers/preview" => Reply(new KnowledgeToolOfferProposal(
                    OtherPreview ? Guid.NewGuid() : bindingUid, 1, Version, "proposal", [], [])),
                "/api/knowledge-bindings/local/tool-offers" => Reply(new KnowledgeToolOfferPublication("offer", 1, Version, DateTimeOffset.UnixEpoch, [])),
                _ => throw new AssertFailedException(path)
            });
        }
    }
}
