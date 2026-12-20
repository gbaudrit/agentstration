using Agentstration.DataSources.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.State;
using Agentstration.Web.SystemExplorer;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class ResourceRelationsTests
{
    [TestMethod]
    [DataRow("DataSource")]
    [DataRow("Knowledge")]
    public async Task ResourceOverviewMountsTheSharedMapForTheSavedIdentity(string kind)
    {
        var root = Node("saved", ns: "related");
        root = root with { Identity = root.Identity with { Kind = kind } };
        var client = new Client([root], []);
        using var context = Context(client);
        var actor = ResourceScopeRef.Workspace(Guid.NewGuid());
        context.Services.AddSingleton<IConsoleNavigationContext>(new OverviewNavigation(actor));
        const string url = "http://localhost/resources/saved";
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(url + "#overview");
        var route = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        route.Setup<string>("navigate", call => Equals(call.Arguments[0], url + "#definition/configuration"))
            .SetResult(url + "#definition/configuration");
        Resource resource = kind == "DataSource"
            ? new DataSourceResource { ApiVersion = ResourceApiVersions.CoreV1, Definition = new() { DisplayName = "Saved" } }
            : new KnowledgeResource { ApiVersion = ResourceApiVersions.CoreV1, Definition = new("Saved", []) };
        resource = resource with
        {
            Kind = kind, Uid = root.Identity.ResourceUid, ScopeRef = root.Identity.OwnerScope,
            Metadata = new() { Name = root.Identity.Name, Namespace = root.Identity.Namespace }
        };
        var page = context.Render<ConsoleResourceDetailsTemplate>(p =>
        {
            p.Add(c => c.Name, "Saved").Add(c => c.ResourceType, kind).Add(c => c.Resource, resource)
                .Add(c => c.DefinitionContent, _ => builder => builder.AddContent(0, "Definition"))
                .Add(c => c.Yaml, "kind: " + kind);
            if (resource is DataSourceResource source)
                p.Add(c => c.OverviewSummary, identity => builder =>
                {
                    builder.OpenComponent<DataSourceResourceSummary>(0);
                    builder.AddAttribute(1, nameof(DataSourceResourceSummary.Resource), source);
                    builder.AddAttribute(2, nameof(DataSourceResourceSummary.Identity), identity);
                    builder.CloseComponent();
                });
            else
                p.Add(c => c.OverviewConfiguration, "<p>Saved settings</p>");
        });

        page.WaitForAssertion(() => Assert.HasCount(1, client.Calls));
        Assert.HasCount(1, page.FindComponents<ResourceRelationshipMapCard>());
        Assert.AreEqual(actor, client.Calls.Single().Context);
        Assert.AreEqual(root.Id, client.Calls.Single().Query.Root);
        Assert.AreEqual(root.Identity.Namespace, client.Calls.Single().Query.Namespace);
        await page.InvokeAsync(() => page.FindComponent<ResourceNavigation>().Instance.NavigateSection("definition/configuration"));
        Assert.IsEmpty(page.FindComponents<ResourceRelationshipMapCard>());
    }

    private sealed class OverviewNavigation(ResourceScopeRef actor) : IConsoleNavigationContext
    {
        public string ScopeRef => actor.Value;
        public string AddToUri(string uri) => uri;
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
