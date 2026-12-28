using System.Net;
using System.Net.Http.Json;
using Agentstration.Agents;
using Agentstration.Api.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Agentstration.Web.SystemExplorer;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class ResourceRelationsTests
{
    [TestMethod]
    public async Task DataSourceOverviewMountsTheSharedMapForTheSavedIdentity()
    {
        var root = Node("saved", ns: "related");
        var client = new Client([root], []);
        using var context = Context(client);
        var actor = ResourceScopeRef.Workspace(Guid.NewGuid());
        context.Services.AddSingleton<IConsoleNavigationContext>(new OverviewNavigation(actor));
        const string url = "http://localhost/resources/saved";
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(url + "#overview");
        var route = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        route.Setup<string>("navigate", call => Equals(call.Arguments[0], url + "#definition/configuration"))
            .SetResult(url + "#definition/configuration");
        var resource = new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Definition = new() { DisplayName = "Saved" },
            Kind = root.Identity.Kind,
            Uid = root.Identity.ResourceUid,
            ScopeRef = root.Identity.OwnerScope,
            Metadata = new() { Name = root.Identity.Name, Namespace = root.Identity.Namespace }
        };
        var page = context.Render<ConsoleResourceDetailsTemplate>(p =>
        {
            p.Add(c => c.Name, "Saved").Add(c => c.ResourceType, root.Identity.Kind).Add(c => c.Resource, resource)
                .Add(c => c.DefinitionContent, _ => builder => builder.AddContent(0, "Definition"))
                .Add(c => c.Yaml, "kind: DataSource")
                .Add(c => c.OverviewSummary, identity => builder =>
                {
                    builder.OpenComponent<DataSourceResourceSummary>(0);
                    builder.AddAttribute(1, nameof(DataSourceResourceSummary.Resource), resource);
                    builder.AddAttribute(2, nameof(DataSourceResourceSummary.Identity), identity);
                    builder.CloseComponent();
                });
        });

        page.WaitForAssertion(() => Assert.HasCount(1, client.Calls));
        Assert.HasCount(1, page.FindComponents<ResourceRelationshipMapCard>());
        Assert.AreEqual(actor, client.Calls.Single().Context);
        Assert.AreEqual(root.Id, client.Calls.Single().Query.Root);
        Assert.AreEqual(root.Identity.Namespace, client.Calls.Single().Query.Namespace);
        await page.InvokeAsync(() => page.FindComponent<ResourceNavigation>().Instance.NavigateSection("definition/configuration"));
        Assert.IsEmpty(page.FindComponents<ResourceRelationshipMapCard>());
    }

    [TestMethod]
    [DataRow(null, "2.0.0")]
    [DataRow("1.0.0", "1.0.0")]
    [DataRow("missing", null)]
    public async Task KnowledgeUsesTheSelectedPublicationAsTheRootAcrossSections(string? requested, string? initial)
    {
        using var locale = new TestCultureScope("fr-FR");
        var owner = ResourceScopeRef.Instance;
        var knowledge = new KnowledgeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Knowledge,
            Uid = Guid.NewGuid(),
            ScopeRef = owner,
            Metadata = new() { Name = "saved" },
            Definition = new("Saved", [])
        };
        var address = new ScopedResourceAddress(owner, knowledge.Namespace, knowledge.Kind, knowledge.Name);
        var versions = new[] { "2.0.0", "1.0.0" }.Select(version => new KnowledgeVersionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Version,
            Uid = Guid.NewGuid(),
            ScopeRef = owner,
            Metadata = new() { Name = "saved-" + version },
            Knowledge = address,
            KnowledgeUid = knowledge.Uid,
            Version = version,
            DisplayName = "Saved",
            Digest = "fixture-" + version,
            Units = [],
            PublishedAt = DateTimeOffset.UnixEpoch
        }).ToArray();
        string Root(string version) => SystemGraphIds.Definition(versions.Single(item => item.Version == version).Uid);
        var client = new Client([], []);
        using var context = Context(client).WithResourceListContext();
        context.Services.AddSingleton<IConsoleNavigationContext>(new OverviewNavigation(owner));
        using var handler = new KnowledgeVersionsHandler(knowledge, versions);
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        context.Services.AddSingleton(new KnowledgeDefinitionsApiClient(http));
        var url = "http://localhost/knowledge/definitions/saved" + (requested is null ? "" : "?version=" + Uri.EscapeDataString(requested));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(url + "#overview");
        var navigation = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        navigation.Setup<string>("navigate", call => Equals(call.Arguments[0], url + "#relations")).SetResult(url + "#relations");
        var page = context.Render<KnowledgeDefinitionDetails>(p => p.Add(c => c.Name, knowledge.Name));
        const string pickerSelector = "button[data-testid=knowledge-relationship-version]";
        const string popoverSelector = ".relationship-version-popover";
        var picker = page.Find(".relationship-map-actions " + pickerSelector);
        Assert.AreEqual(initial is null ? "Version demandée indisponible" : $"Version {initial}", picker.TextContent.Trim());
        var popover = page.Find(popoverSelector);
        Assert.AreEqual(picker.GetAttribute("popovertarget"), popover.Id);
        Assert.AreEqual("auto", popover.GetAttribute("popover"));
        Assert.HasCount(initial is null ? 0 : 1, popover.QuerySelectorAll("button[aria-pressed=true]"));
        if (initial is not null)
        {
            Assert.AreEqual(initial, popover.QuerySelector("button[aria-pressed=true]")!.TextContent.Trim());
            page.WaitForAssertion(() => Assert.AreEqual(Root(initial), client.Calls.Single().Query.Root));
        }
        else
        {
            Assert.IsEmpty(client.Calls);
            Assert.AreEqual(string.Empty, page.FindComponent<ResourceRelationshipMapCard>().Instance.Root);
        }

        IRenderedComponent<ResourceRelationshipMapCard> ReadyMap()
        {
            var card = page.FindComponent<ResourceRelationshipMapCard>();
            card.WaitForAssertion(() => Assert.AreEqual("false",
                card.Find("[data-testid=resource-relationship-map]").GetAttribute("aria-busy")), TimeSpan.FromSeconds(10));
            return card;
        }

        Task ChooseAsync(string version)
        {
            var card = ReadyMap();
            return card.InvokeAsync(() => card.FindAll(popoverSelector + " button")
                .Single(option => option.TextContent.Trim() == version).ClickAsync());
        }

        var next = initial == "1.0.0" ? "2.0.0" : "1.0.0";
        await ChooseAsync(next);
        page.WaitForAssertion(() => Assert.AreEqual(Root(next), client.Calls.Last().Query.Root));
        ReadyMap();
        await page.InvokeAsync(() => page.Find("button[aria-label='Plein écran']").ClickAsync());
        var alternate = next == "1.0.0" ? "2.0.0" : "1.0.0";
        await ChooseAsync(alternate);
        page.WaitForAssertion(() => Assert.AreEqual(Root(alternate), client.Calls.Last().Query.Root));
        ReadyMap();
        Assert.AreEqual($"Version {alternate}", page.Find("dialog " + pickerSelector).TextContent.Trim());
        await page.InvokeAsync(() => page.Find("dialog .relationship-map-toolbar button[aria-label='Quitter le plein écran']").ClickAsync());
        await ChooseAsync(next);
        await page.InvokeAsync(() => page.FindComponent<ResourceNavigation>().Instance.NavigateSection("relations"));
        var detail = page.FindComponent<ConsoleResourceRelations>().Instance;
        Assert.AreEqual(Root(next), detail.Root);
        Assert.IsEmpty(page.FindComponents<ResourceRelationshipMapCard>());
        Assert.HasCount(1, page.FindAll(pickerSelector));
        Assert.AreEqual($"Version {next}", page.Find(pickerSelector).TextContent.Trim());
        Assert.AreEqual(1, handler.VersionReads, "The views reuse the same version list.");
    }

    private sealed class KnowledgeVersionsHandler(KnowledgeResource knowledge, IReadOnlyList<KnowledgeVersionResource> versions) : HttpMessageHandler
    {
        public int VersionReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/knowledge/saved/versions") VersionReads++;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = path switch
                {
                    "/api/knowledge/saved" => JsonContent.Create(knowledge),
                    "/api/knowledge/saved/versions" => JsonContent.Create(new PagedResponse<KnowledgeVersionResource>(versions, null)),
                    _ => throw new InvalidOperationException($"Unexpected request: {path}")
                }
            };
            response.Headers.ETag = new("\"saved\"");
            return Task.FromResult(response);
        }
    }

    private sealed class OverviewNavigation(ResourceScopeRef actor) : IConsoleNavigationContext
    {
        public string ScopeRef => actor.Value;
        public string AddToUri(string uri) => uri;
    }

    [TestMethod]
    [DataRow("Agent", "agent-private-store", 3)]
    [DataRow("DataSource", "store-producer-output", 2)]
    public async Task OverviewAndPreviewShareExactAuthorizedActions(string kind, string link, int actionCount)
    {
        var root = Node("saved") with { Evidence = new(1, ETag: "\"saved\"") };
        root = root with { Identity = root.Identity with { Kind = kind } };
        var store = Node("store");
        store = store with { Identity = store.Identity with { Kind = "Store" } };
        var client = new Client([root, store], [new(root.Id, store.Id, link)]);
        var owner = root.Identity.OwnerScope;
        Resource saved = kind == "Agent"
            ? new AgentResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Definition = new() { DisplayName = "Saved", Instructions = "Fixture", ModelProfile = new("default", owner) }
            }
            : new DataSourceResource { ApiVersion = ResourceApiVersions.CoreV1, Definition = new() { DisplayName = "Saved" } };
        saved = saved with { Kind = kind, Uid = root.Identity.ResourceUid, Generation = 1, ScopeRef = owner, Metadata = new() { Name = "saved" } };
        using var handler = new OverviewSavedResourceHandler(saved);
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        var actor = new ResourceListContextProvider
        {
            Scope = owner.Value,
            Permissions = new HashSet<string> { AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.ResourcesWrite, AuthorizationPermissions.RunsExecute }
        };
        using var context = Context(client).WithResourceListContext(actor);
        context.Services.AddSingleton<IManagementApiClient>(new ManagementApiClient(http));
        context.Services.AddSingleton<IDataSourcesClient>(new DataSourcesApiClient(http));
        var state = context.Services.GetRequiredService<ConsoleContextState>();
        await state.EnsureLoadedAsync(CancellationToken.None);
        var page = context.Render<ResourceRelationshipMapCard>(p => p.Add(c => c.Client, client)
            .Add(c => c.Root, root.Id).Add(c => c.Context, owner).Add(c => c.Namespace, ResourceNamespace.Default));
        page.WaitForAssertion(() => Assert.AreEqual("false", page.Find("[data-testid=resource-relationship-map]").GetAttribute("aria-busy")));
        var diagram = page.FindComponent<SystemGraphDiagram>().Instance;
        Assert.AreEqual(0, handler.Reads, "Loading the map does not read resource snapshots.");
        Assert.IsEmpty(await page.InvokeAsync(() => diagram.GetOverviewActions(store.Id)));
        var onDemand = await page.InvokeAsync(() => diagram.GetOverviewActions(root.Id));
        Assert.HasCount(actionCount, onDemand);
        Assert.AreEqual(1, handler.Reads);

        await page.InvokeAsync(() => diagram.SelectNode(root.Id));
        page.WaitForAssertion(() => Assert.HasCount(actionCount, page.FindAll(".resource-quick-actions-buttons a")));
        var rendered = page.FindAll(".resource-quick-actions-buttons a");
        Assert.AreEqual(2, handler.Reads);
        var actions = await page.InvokeAsync(() => diagram.GetOverviewActions(root.Id));
        CollectionAssert.AreEqual(onDemand.ToArray(), actions.ToArray());
        CollectionAssert.AreEqual(rendered.Select(anchor => anchor.GetAttribute("href")).ToArray(), actions.Select(action => action.Href).ToArray());
        CollectionAssert.AreEqual(rendered.Select(anchor => anchor.TextContent.Trim()).ToArray(), actions.Select(action => action.Label).ToArray());
        Assert.AreEqual(2, handler.Reads, "The card reuses the saved resource already loaded by the inspector.");

        actor.Permissions = new HashSet<string> { AuthorizationPermissions.ResourcesRead };
        await page.InvokeAsync(() => state.LoadAsync(CancellationToken.None));
        Assert.AreEqual("open", (await page.InvokeAsync(() => diagram.GetOverviewActions(root.Id))).Single().Id);
        actor.Scope = ResourceScopeRef.Workspace(Guid.NewGuid()).Value;
        await page.InvokeAsync(() => state.LoadAsync(CancellationToken.None));
        Assert.IsEmpty(await page.InvokeAsync(() => diagram.GetOverviewActions(root.Id)));
    }

    private sealed class OverviewSavedResourceHandler(Resource resource) : HttpMessageHandler
    {
        public int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Reads++;
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual(resource.Kind == "Agent" ? "/api/agents/saved" : "/api/datasources/saved", request.RequestUri!.AbsolutePath);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(resource, resource.GetType()) };
            response.Headers.ETag = new("\"saved\"");
            return Task.FromResult(response);
        }
    }

    [TestMethod]
    public async Task OverviewShowsDeclaredOriginsOnTheConnectedServiceAndInItsPreview()
    {
        using var locale = new TestCultureScope("fr-FR");
        var storage = Node("rss-storage");
        storage = storage with { Identity = storage.Identity with { Kind = "Storage" } };
        var service = Node("rss-google-news");
        service = service with { DisplayName = "RSS 2.0 - Google News", Identity = service.Identity with { Kind = "ConnectedService" } };
        var endpoint = service with
        {
            Id = "external-service:news",
            State = "declared-external-service",
            Evidence = null,
            ExternalService = new("https://news.google.com", "base-url")
        };
        var client = new Client([storage, service, endpoint],
            [new(storage.Id, service.Id, "exact-dependency", "definition.connectedService"), new(service.Id, endpoint.Id, "declared-external-service")]);
        using var context = Context(client);
        context.ComponentFactories.AddStub<ConsoleResourcePreview>();
        var page = context.Render<ResourceRelationshipMapCard>(p => p.Add(c => c.Client, client)
            .Add(c => c.Root, storage.Id).Add(c => c.Context, ResourceScopeRef.Instance).Add(c => c.Namespace, ResourceNamespace.Default));
        page.WaitForAssertion(() => Assert.AreEqual("false", page.Find("[data-testid=resource-relationship-map]").GetAttribute("aria-busy")));
        var diagram = page.FindComponent<SystemGraphDiagram>().Instance;
        Assert.HasCount(2, diagram.Page.Nodes);
        Assert.HasCount(1, diagram.Page.Relations);
        var card = diagram.Options!.OverviewCards![service.Id];
        Assert.AreEqual("news.google.com", card.Subtitle);
        Assert.AreEqual("https://news.google.com", card.SubtitleTooltip);
        Assert.Contains("/connected-services/", card.DetailsHref!);
        await page.InvokeAsync(() => diagram.SelectNode(service.Id));
        Assert.Contains("https://news.google.com", page.Find(".map-detail-content dd").TextContent);
    }

    [TestMethod]
    public async Task OverviewExpandsTheToolsOnTheExistingGraphLinkAndCollapsesThemOnSecondClick()
    {
        using var locale = new TestCultureScope("fr-FR");
        var agent = Node("Nantes");
        agent = agent with { Identity = agent.Identity with { Kind = "Agent" } };
        var workspace = ResourceScopeRef.Workspace(Guid.NewGuid());
        var definition = Node("nantes-alertes", workspace, "veille");
        definition = definition with { Identity = definition.Identity with { Kind = "Knowledge" } };
        var knowledge = Node("Nantes – Alertes", workspace, "veille") with { State = "publication", Evidence = new(Publication: "1.0.0") };
        knowledge = knowledge with { Identity = knowledge.Identity with { Kind = "KnowledgeVersion" } };
        var tool = Node("Alertes Nantes");
        tool = tool with { Identity = tool.Identity with { Kind = "Tool" } };
        var unit = Node("alertes") with { PartKind = "KnowledgeUnit" };
        var relation = new SystemGraphRelation(agent.Id, knowledge.Id, SystemGraphRelationKinds.AgentKnowledgeExploitation)
        { Path = new(tool.Id, unit.Id, "nantes_alertes_query", "agent-knowledge-version") };
        var extension = Node("paired-123") with { DisplayName = "Nantes Knowledge" };
        extension = extension with { Identity = extension.Identity with { Kind = "ExtensionRegistration" } };
        var provider = new SystemGraphRelation(knowledge.Id, extension.Id, "declared-reference")
        { Role = SystemGraphRelationRoles.ExtensionProvider };
        var publication = new SystemGraphRelation(definition.Id, knowledge.Id, "knowledge-publication");
        var client = new Client([agent, knowledge, tool, unit, extension, definition], [relation, provider, publication]);
        using var context = Context(client);
        var page = context.Render<ResourceRelationshipMapCard>(parameters => parameters
            .Add(component => component.Client, client)
            .Add(component => component.Context, ResourceScopeRef.Instance)
            .Add(component => component.Namespace, ResourceNamespace.Default)
            .Add(component => component.Root, agent.Id)
            .Add(component => component.RootDisplayName, "Veille Nantes")
            .Add(component => component.RelationsHref, "/agents/nantes#relations"));
        page.WaitForAssertion(() => Assert.AreEqual("false", page.Find("[data-testid=resource-relationship-map]").GetAttribute("aria-busy")));
        var diagram = page.FindComponent<SystemGraphDiagram>().Instance;
        Assert.AreEqual("Veille Nantes", diagram.Page.Nodes.Single(node => node.Id == agent.Id).DisplayName);
        var link = diagram.Page.Relations.Single();
        Assert.AreEqual("Exploite via 1 outil", diagram.RelationshipLabels[link.Kind]);
        Assert.IsFalse(diagram.RelationshipLabels.ContainsKey("provider:" + knowledge.Id));
        Assert.IsFalse(diagram.Page.Nodes.Any(node => node.Id == extension.Id));
        Assert.IsFalse(diagram.Page.Nodes.Any(node => node.Id == definition.Id));
        var cards = diagram.Options!.OverviewCards!;
        Assert.AreEqual("I", cards[agent.Id].ScopeMarker);
        Assert.AreEqual("W", cards[knowledge.Id].ScopeMarker);
        Assert.AreEqual("Espace de travail", cards[knowledge.Id].ScopeLabel);
        Assert.AreEqual($"/knowledge/definitions/nantes-alertes?context=%2Finstance&scopeRef={Uri.EscapeDataString(workspace.Value)}&namespace=veille&version=1.0.0&uid={definition.Identity.ResourceUid}#versions",
            cards[knowledge.Id].DetailsHref);
        Assert.AreEqual("/agents/nantes#relations", page.Find("a").GetAttribute("href"));
        Assert.IsEmpty(page.FindAll(".graph-path-endpoint"));
        Assert.AreEqual("false", page.Find(".map-links-toggle").GetAttribute("aria-expanded"));
        Assert.IsTrue(page.Find(".relationship-map-list").HasAttribute("hidden"));
        Assert.IsTrue(client.Calls.Single().Query.IncludeRootPublications);
        Assert.IsTrue(client.Calls.Single().Query.IncludePublicationOwners);
        await page.InvokeAsync(() => page.Find("button[aria-label='Agrandir']").ClickAsync());
        var viewport = context.JSInterop.Invocations.Last(call => call.Identifier == "viewport");
        Assert.AreEqual("in", viewport.Arguments[1]);

        await page.InvokeAsync(() => diagram.SelectLink(link.Kind));
        Assert.HasCount(2, page.FindAll(".graph-path-endpoint"));
        Assert.Contains("nantes_alertes_query", page.Find(".graph-path-endpoint code").TextContent);
        Assert.Contains("alertes", page.FindAll(".graph-path-endpoint")[1].TextContent);
        await page.Find(".map-links-toggle").ClickAsync();
        Assert.IsFalse(page.Find(".relationship-map-list").HasAttribute("hidden"));
        Assert.AreEqual(page.Find(".relationship-map-list").Id, page.Find(".map-links[role=separator]").GetAttribute("aria-controls"));
        Assert.AreEqual(page.Find(".relationship-map-detail").Id, page.Find(".map-inspector[role=separator]").GetAttribute("aria-controls"));
        await page.Find(".relationship-map-list button").ClickAsync();
        Assert.IsEmpty(page.FindAll(".graph-path-endpoint"));
        await page.Find(".relationship-map-list button").ClickAsync();
        Assert.AreEqual("true", page.Find(".relationship-map-list button").GetAttribute("aria-pressed"));
        Assert.HasCount(2, page.FindAll(".relationship-map-detail .graph-path-endpoint"));
        await page.Find("button[aria-label='Plein écran']").ClickAsync();
        Assert.HasCount(1, page.FindAll("dialog .relationship-map"));
        Assert.HasCount(2, page.FindAll("dialog .relationship-map-detail .graph-path-endpoint"));
        await page.Find("dialog .relationship-map-toolbar .icon-button").ClickAsync();
        Assert.IsEmpty(page.FindAll("dialog"));
        Assert.HasCount(2, page.FindAll(".relationship-map-detail .graph-path-endpoint"));
        Assert.HasCount(1, client.Calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OverviewShowsAuthorizedLinksBeforeCompletionAndClearsAnInvalidStream(bool incomplete)
    {
        using var locale = new TestCultureScope("en-US");
        var agent = Node("Agent");
        agent = agent with { Identity = agent.Identity with { Kind = "Agent" } };
        var flow = Node("Flow") with { State = "publication" };
        flow = flow with { Identity = flow.Identity with { Kind = "Flow" } };
        var client = new Client([agent, flow], [new(flow.Id, agent.Id, "exact-dependency")])
        {
            HoldFirstTail = true,
            Incomplete = incomplete
        };
        using var context = Context(client);
        var page = context.Render<ResourceRelationshipMapCard>(parameters => parameters
            .Add(component => component.Client, client)
            .Add(component => component.Context, ResourceScopeRef.Instance)
            .Add(component => component.Namespace, ResourceNamespace.Default)
            .Add(component => component.Root, agent.Id)
            .Add(component => component.RelationsHref, "/agents/example#relations"));
        try
        {
            page.WaitForAssertion(() =>
            {
                Assert.HasCount(1, page.FindAll(".relationship-map-list button"));
                Assert.AreEqual("true", page.Find(".relationship-map").GetAttribute("aria-busy"));
                Assert.Contains("Finding more relationships", page.Find(".relationship-map-status").TextContent);
            });
            await page.Find(".map-links-toggle").ClickAsync();
            await page.Find(".relationship-map-list button").ClickAsync();
            Assert.HasCount(1, page.FindAll(".relationship-map-detail"));
        }
        finally
        {
            client.Release.TrySetResult();
        }
        page.WaitForAssertion(() =>
        {
            Assert.AreEqual("false", page.Find(".relationship-map").GetAttribute("aria-busy"));
            if (incomplete)
            {
                Assert.IsEmpty(page.FindAll(".relationship-map-list button, .relationship-map-detail"));
                Assert.Contains("Try again", page.Find(".relationship-map-state button").TextContent);
            }
            else
            {
                Assert.HasCount(1, page.FindAll(".relationship-map-detail"));
                Assert.IsEmpty(page.FindAll(".relationship-map-status"));
            }
        });
    }
}
