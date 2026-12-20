using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.SystemExplorer;
using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class ResourceRelationsTests
{
    [TestMethod]
    public void OverviewLabelsAnExtensionAsTheSupplierOfTheRecordedType()
    {
        using var locale = new TestCultureScope("fr-FR");
        var storage = Node("rss-2-0-postgresql");
        storage = storage with { Identity = storage.Identity with { Kind = "Storage" } };
        var type = Node("postgresql.jsonb") with { State = "publication", Evidence = new(Publication: "1.1.0") };
        var extension = Node("paired-postgresql") with { DisplayName = "PostgreSQL structured storage" };
        extension = extension with { Identity = extension.Identity with { Kind = "ExtensionRegistration" } };
        var client = new Client([storage, type, extension],
            [
                new(storage.Id, type.Id, "exact-dependency") { Role = SystemGraphRelationRoles.ImplementationType },
                new(type.Id, extension.Id, "exact-dependency") { Role = SystemGraphRelationRoles.ExtensionProvider }
            ]);
        using var context = Context(client);
        var page = context.Render<ResourceRelationshipMapCard>(parameters => parameters
            .Add(component => component.Client, client)
            .Add(component => component.Context, ResourceScopeRef.Instance)
            .Add(component => component.Namespace, ResourceNamespace.Default)
            .Add(component => component.Root, storage.Id)
            .Add(component => component.RelationsHref, "/storages/rss-2-0-postgresql#relations"));
        page.WaitForAssertion(() =>
        {
            var diagram = page.FindComponent<SystemGraphDiagram>().Instance;
            Assert.AreEqual(storage.Id, diagram.Page.Nodes.Single().Id);
            Assert.AreEqual("Type fourni par PostgreSQL structured storage", diagram.RelationshipLabels["provider:" + storage.Id]);
        });
    }

    [TestMethod]
    public async Task OverviewExpandsTheToolsOnTheExistingGraphLinkAndCollapsesThemOnSecondClick()
    {
        using var locale = new TestCultureScope("fr-FR");
        var agent = Node("Nantes");
        agent = agent with { Identity = agent.Identity with { Kind = "Agent" } };
        var knowledge = Node("Nantes – Alertes") with { State = "publication", Evidence = new(Publication: "1.0.0") };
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
        var client = new Client([agent, knowledge, tool, unit, extension], [relation, provider]);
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
        Assert.AreEqual("Fourni par Nantes Knowledge", diagram.RelationshipLabels["provider:" + knowledge.Id]);
        Assert.IsFalse(diagram.Page.Nodes.Any(node => node.Id == extension.Id));
        Assert.AreEqual("/agents/nantes#relations", page.Find("a").GetAttribute("href"));
        Assert.IsEmpty(page.FindAll(".graph-path-endpoint"));
        Assert.AreEqual("false", page.Find(".map-links-toggle").GetAttribute("aria-expanded"));
        Assert.IsTrue(page.Find(".relationship-map-list").HasAttribute("hidden"));
        Assert.IsTrue(client.Calls.Single().Query.IncludeRootPublications);
        await page.InvokeAsync(() => page.Find("button[aria-label='Agrandir']").ClickAsync());
        var viewport = context.JSInterop.Invocations.Last(call => call.Identifier == "viewport");
        Assert.AreEqual("in", viewport.Arguments[1]);

        await page.InvokeAsync(() => diagram.SelectLink(link.Kind));
        Assert.HasCount(2, page.FindAll(".graph-path-endpoint"));
        Assert.Contains("nantes_alertes_query", page.Find(".graph-path-endpoint code").TextContent);
        Assert.Contains("alertes", page.FindAll(".graph-path-endpoint")[1].TextContent);
        await page.Find(".map-links-toggle").ClickAsync();
        Assert.IsFalse(page.Find(".relationship-map-list").HasAttribute("hidden"));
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
