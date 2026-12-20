using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSpaces;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class DataSpaceDetailsTests
{
    [TestMethod]
    public void CreatesWithSharedIdentityAndOpensTheSavedOverview()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new DataSpaceApi();
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/data-spaces/new?context=%2Finstance");
        var screen = context.Render<DataSpaceDetails>();

        Assert.IsNotNull(screen.Find("form#data-space-create-form"));
        screen.Find("[data-testid='data-space-display-name']").Input("RSS Articles");
        Assert.AreEqual("rss-articles", screen.Find("[data-testid='data-space-name']").GetAttribute("value"));
        screen.Find("[data-testid='data-space-storage']").Change(api.Storage.Uid.ToString());
        screen.Find("[data-testid='data-space-create-submit']").Click();

        Assert.IsNotNull(api.Created);
        Assert.AreEqual("RSS Articles", api.Created.Definition.DisplayName);
        Assert.AreEqual(ResourceScopeRef.Instance, api.Created.ScopeRef);
        Assert.AreEqual(api.Storage.Uid, api.Created.Definition.Storage.StorageUid);
        Assert.AreEqual("/data-spaces/rss-articles?namespace=default&scopeRef=%2Finstance&context=%2Finstance",
            new Uri(navigation.Uri).PathAndQuery + new Uri(navigation.Uri).Fragment);

        SetupSections(context, navigation.Uri);
        screen.Render(parameters => parameters.Add(page => page.Name, api.Created.Name));
        screen.WaitForAssertion(() =>
        {
            Assert.AreEqual("RSS Articles", screen.Find("h1").TextContent.Trim());
            Assert.Contains("No model has been adopted", screen.Markup);
            Assert.IsEmpty(screen.FindAll("form#data-space-adoption-form"));
            Assert.IsNotEmpty(screen.FindAll("a[href$='#definition/identity']"));
            Assert.IsNotEmpty(screen.FindAll("a[href$='#yaml']"));
            Assert.IsEmpty(screen.FindAll(".spinner"));
        });
        screen.Render();
        Assert.AreEqual(1, api.ReadCount);
    }

    [TestMethod]
    public void DisplaysSavedModelEvenWhenTheAdoptionCatalogIsUnavailable()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new DataSpaceApi { RejectCatalog = true };
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/data-spaces/existing?context=%2Finstance#model");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<DataSpaceDetails>(parameters => parameters.Add(page => page.Name, "existing"));

        screen.WaitForAssertion(() =>
        {
            Assert.AreEqual("Existing DataSpace", screen.Find("h1").TextContent.Trim());
            Assert.Contains("publishedAt", screen.Markup);
            Assert.AreEqual(0, api.CatalogReads);
            Assert.IsEmpty(screen.FindAll("form#data-space-adoption-form, .required-fields-note"));
        });
        screen.Find("[data-testid='data-space-open-adoption']").Click();
        screen.WaitForAssertion(() =>
        {
            Assert.Contains("catalog could not be loaded", screen.Find("[role='alert']").TextContent);
            Assert.Contains("publishedAt", screen.Markup);
            Assert.IsEmpty(screen.FindAll(".spinner"));
        });
    }

    [TestMethod]
    public void OverviewLinksToTheAdoptedModelWithItsExactSchemaAndSets()
    {
        using var culture = new TestCultureScope("fr-FR");
        using var api = new DataSpaceApi();
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/data-spaces/existing?context=%2Finstance");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<DataSpaceDetails>(parameters => parameters.Add(page => page.Name, "existing"));

        screen.WaitForAssertion(() =>
        {
            Assert.Contains("Modèle actuel", screen.Markup);
            Assert.Contains("2.0.0", screen.Markup);
            Assert.Contains("default/articles", screen.Markup);
            Assert.Contains("Articles", screen.Markup);
            Assert.IsNotNull(screen.Find(".button-secondary[href$='#model']"));
            Assert.IsEmpty(screen.FindAll("form#data-space-adoption-form, .required-fields-note"));
        });
        Assert.AreEqual(0, api.CatalogReads);
    }

    [TestMethod]
    public void HistoricalSchemaCanBeInspectedWithReadOnlyPermissions()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new DataSpaceApi();
        using var context = Console(api, canWrite: false);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/data-spaces/existing?context=%2Finstance#model");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<DataSpaceDetails>(parameters => parameters.Add(page => page.Name, "existing"));
        screen.WaitForAssertion(() => Assert.Contains("publishedAt", screen.Markup));
        screen.Find("[data-testid='data-space-model-revision']").Change(api.FirstRevision.Uid.ToString());
        screen.WaitForAssertion(() =>
        {
            Assert.Contains("Edm.String", screen.Markup);
            Assert.DoesNotContain("publishedAt", screen.Markup);
            Assert.Contains("$EntityContainer", screen.Find("pre").TextContent);
            Assert.IsEmpty(screen.FindAll("[data-testid='data-space-open-adoption']"));
        });
        Assert.AreEqual(0, api.CatalogReads);
    }

    [TestMethod]
    public void AdoptionIsExplicitAndRefreshesTheCurrentModel()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new DataSpaceApi();
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/data-spaces/existing?context=%2Finstance#model");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<DataSpaceDetails>(parameters => parameters.Add(page => page.Name, "existing"));
        screen.WaitForAssertion(() => Assert.IsEmpty(screen.FindAll("form#data-space-adoption-form")));

        screen.Find("[data-testid='data-space-open-adoption']").Click();
        screen.WaitForElement("[data-testid='data-space-adoption-schema']").Change(api.Schema.Uid.ToString());
        screen.WaitForAssertion(() => Assert.Contains("2026.1", screen.Find("[data-testid='data-space-adoption-schema-version']").TextContent));
        screen.Find("[data-testid='data-space-adoption-schema-version']").Change("2026.1");
        screen.Find("[data-testid='data-space-adoption-model-version']").Change("2.0.0");
        Assert.IsTrue(screen.Find("[data-testid='data-space-adopt-submit']").HasAttribute("disabled"));
        Assert.Contains("has not been adopted yet", screen.Markup);
        screen.Find("[data-testid='data-space-adoption-model-version']").Change("3.0.0");
        Assert.IsNull(api.Adopted);
        screen.Find("form#data-space-adoption-form").Submit();
        screen.WaitForAssertion(() =>
        {
            Assert.IsNotNull(api.Adopted);
            Assert.AreEqual("2026.1", api.Adopted.Model.Reference?.Version);
            Assert.AreEqual("3.0.0", api.Adopted.Version);
            Assert.AreEqual("fixture-schema-digest", api.Adopted.ExpectedSchemaHash);
            Assert.AreEqual("\"1\"", api.AdoptionETag);
            Assert.IsEmpty(screen.FindAll("form#data-space-adoption-form, .required-fields-note"));
            Assert.Contains("3.0.0 · Current", screen.Find("[data-testid='data-space-model-revision']").TextContent);
            Assert.Contains("Model version 3.0.0 adopted.", screen.Markup);
        });
    }

    [TestMethod]
    public void ListUsesContinuationAndRetriesTheRequestedPageWithoutLosingRows()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new DataSpaceApi();
        using var context = Console(api);
        var list = context.Render<Agentstration.Web.Components.Pages.DataSpaces>();
        Assert.AreEqual("DataSpace on page 1", list.Find(".resource-name-link").TextContent.Trim());
        Assert.IsEmpty(list.FindAll(".collection-page-number, input[type=search]"));
        StringAssert.Contains(list.Find(".collection-result-count").TextContent, "loaded");

        list.Find(".collection-pager button:last-child").Click();
        Assert.AreEqual("DataSpace on page 1", list.Find(".resource-name-link").TextContent.Trim());
        list.Find("[role='alert'] button").Click();
        Assert.AreEqual("DataSpace on page 2", list.Find(".resource-name-link").TextContent.Trim());
        CollectionAssert.AreEqual(new[] { 0, 20, 20 }, api.Offsets);
    }

    private static void SetupSections(BunitContext context, string uri)
    {
        var navigation = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        navigation.Setup<string>("currentLocation", _ => true).SetResult(uri);
        navigation.Setup<string>("navigate", _ => true).SetResult(uri.Contains('#') ? uri : uri + "#overview");
    }

    private static BunitContext Console(DataSpaceApi api, bool canWrite = true)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IConsoleContextProvider>(new ContextProvider(canWrite));
        context.Services.AddSingleton<ConsoleContextState>();
        context.Services.AddSingleton(_ => new HttpClient(api, disposeHandler: false) { BaseAddress = new("http://localhost/") });
        context.Services.AddSingleton<IDataSpacesClient, DataSpacesApiClient>();
        context.Services.AddSingleton<IStoragesClient, StoragesApiClient>();
        context.Services.AddSingleton<ISchemasClient, SchemasApiClient>();
        return context;
    }

    private sealed class ContextProvider(bool canWrite) : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new ConsoleContextSnapshot(
            Guid.NewGuid(), "Administrator", "/instance", ConsoleContextKind.Instance, Guid.NewGuid(), "instance", "Instance",
            Guid.NewGuid(), "operations", "Operations", canWrite ? new HashSet<string> { AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.ResourcesWrite }
                : new HashSet<string> { AuthorizationPermissions.ResourcesRead }, [], []));
    }

    private sealed class DataSpaceApi : HttpMessageHandler
    {
        private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
        public bool RejectCatalog { get; init; }
        public int ReadCount { get; private set; }
        public int CatalogReads { get; private set; }
        public AdoptDataSpaceModelRequest? Adopted { get; private set; }
        public string? AdoptionETag { get; private set; }
        public DataSpaceModelRevision FirstRevision { get; } = Revision("1.0.0", Csdl(false));
        private DataSpaceModelRevision LatestRevision { get; } = Revision("2.0.0", Csdl(true));
        public SchemaResource Schema { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SchemaResourceKinds.Schema,
            Uid = Guid.NewGuid(),
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "articles" },
            Generation = 1,
            Definition = new() { DisplayName = "Articles", Format = SchemaFormatIds.CsdlJson, Dialect = "4.01", Content = Csdl(true) }
        };
        public List<int> Offsets { get; } = [];
        public CreateDataSpaceRequest? Created { get; private set; }
        public StorageResource Storage { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            Uid = Guid.NewGuid(),
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "postgresql" },
            Generation = 1,
            Definition = new() { DisplayName = "PostgreSQL", Type = null!, Configuration = Empty, Envelope = Empty }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/storages": return Reply(new { value = new[] { Storage } });
                case "/api/schemas":
                    CatalogReads++;
                    return RejectCatalog ? new(HttpStatusCode.ServiceUnavailable) : Reply(new { value = new[] { Schema } });
                case "/api/schemas/articles/versions":
                    return Reply(new
                    {
                        value = new[] { new SchemaVersionResource
                    {
                        ApiVersion = ResourceApiVersions.CoreV1, Kind = SchemaResourceKinds.SchemaVersion, Uid = Guid.NewGuid(),
                        ScopeRef = ResourceScopeRef.Instance, Metadata = new() { Name = "articles-2026" },
                        SchemaUid = Schema.Uid, SchemaName = Schema.Name, SchemaNamespace = ResourceNamespace.Default,
                        SchemaGeneration = Schema.Generation, Version = "2026.1", Format = SchemaFormatIds.CsdlJson,
                        Dialect = "4.01", Content = Csdl(true), DefinitionHash = "fixture-schema-digest", PublishedAt = DateTimeOffset.UnixEpoch
                    } }
                    });
                case "/api/data-spaces" when request.Method == HttpMethod.Get:
                    var offset = int.Parse(QueryHelpers.ParseQuery(request.RequestUri.Query)["skip"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
                    Offsets.Add(offset);
                    if (Offsets.Count == 2) return new(HttpStatusCode.ServiceUnavailable);
                    var item = ResourceForPage(offset == 0 ? 1 : 2);
                    return Reply(new { value = new[] { item }, nextLink = offset == 0 ? "/api/data-spaces?skip=20&take=20" : null });
                case "/api/data-spaces":
                    Created = await request.Content!.ReadFromJsonAsync<CreateDataSpaceRequest>(cancellationToken);
                    return Reply(Resource(Created!));
                case "/api/data-spaces/rss-articles":
                    ReadCount++;
                    return Reply(Resource(Created!));
                case "/api/data-spaces/existing":
                    return Reply(Existing());
                case "/api/data-spaces/existing/adopt":
                    AdoptionETag = request.Headers.IfMatch.Single().Tag;
                    Adopted = await request.Content!.ReadFromJsonAsync<AdoptDataSpaceModelRequest>(cancellationToken);
                    var current = Existing();
                    return Reply(current with { ModelRevisions = [.. current.ModelRevisions, Revision(Adopted!.Version, Csdl(true))] });
                default: return new(HttpStatusCode.NotFound);
            }
        }

        private DataSpaceResource Existing() => Resource(new("existing", new("Existing DataSpace", new(new(ResourceScopeRef.Instance,
            Storage.Namespace, Storage.Kind, Storage.Name), Storage.Uid, Storage.Generation, "digest")), ResourceScopeRef.Instance))
            with
        { ModelRevisions = [FirstRevision, LatestRevision] };

        private static DataSpaceModelRevision Revision(string version, JsonElement schema) => new(Guid.NewGuid(), version,
            new("/model", SchemaFormatIds.CsdlJson, "4.01", schema, "fixture-schema-digest",
                new() { Name = "articles", Namespace = ResourceNamespace.Default, ScopeRef = ResourceScopeRef.Instance, Version = version }),
            [new(Guid.NewGuid(), "Articles")], DateTimeOffset.UnixEpoch);

        private static JsonElement Csdl(bool withDate) => JsonSerializer.Deserialize<JsonElement>($$"""
            {
              "$Version": "4.01", "$EntityContainer": "Fixture.Container",
              "Fixture": {
                "Article": { "$Kind": "EntityType", "$Key": ["Id"],
                  "Id": { "$Type": "Edm.Guid" }, "title": { "$Type": "Edm.String" }
                  {{(withDate ? """, "publishedAt": { "$Type": "Edm.DateTimeOffset", "$Nullable": true }""" : "")}}
                },
                "Container": { "$Kind": "EntityContainer", "Articles": { "$Collection": true, "$Type": "Fixture.Article" } }
              }
            }
            """);

        private DataSpaceResource ResourceForPage(int page) => Resource(new($"page-{page}", new($"DataSpace on page {page}",
            new(new(ResourceScopeRef.Instance, Storage.Namespace, Storage.Kind, Storage.Name), Storage.Uid, Storage.Generation, "digest")), ResourceScopeRef.Instance));

        private static DataSpaceResource Resource(CreateDataSpaceRequest request) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSpaceResourceKinds.DataSpace,
            Uid = new("02825fe6-fa15-40c1-bc1a-79560c58054a"),
            ScopeRef = request.ScopeRef,
            Metadata = new() { Name = request.Name, Namespace = request.Namespace ?? ResourceNamespace.Default },
            Generation = 1,
            Definition = request.Definition
        };

        private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(value),
            Headers = { ETag = new("\"1\"") }
        };
    }
}
