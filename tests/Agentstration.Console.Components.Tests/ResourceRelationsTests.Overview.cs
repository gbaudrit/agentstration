using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.SystemExplorer;
using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class ResourceRelationsTests
{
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
        var client = new Client([agent, knowledge, tool, unit], [relation]);
        using var context = Context(client);
        var page = context.Render<ResourceRelationshipMapCard>(parameters => parameters
            .Add(component => component.Client, client)
            .Add(component => component.Context, ResourceScopeRef.Instance)
            .Add(component => component.Namespace, ResourceNamespace.Default)
            .Add(component => component.Root, agent.Id)
            .Add(component => component.RelationsHref, "/agents/nantes#relations"));
        page.WaitForAssertion(() => Assert.AreEqual("false", page.Find("[data-testid=resource-relationship-map]").GetAttribute("aria-busy")));
        var diagram = page.FindComponent<SystemGraphDiagram>().Instance;
        var link = diagram.Page.Relations.Single();
        Assert.AreEqual("Exploite via 1 outil", diagram.RelationshipLabels[link.Kind]);
        Assert.AreEqual("/agents/nantes#relations", page.Find("a").GetAttribute("href"));
        Assert.IsEmpty(page.FindAll(".graph-path-endpoint"));
        Assert.IsTrue(client.Calls.Single().Query.IncludeRootPublications);
        await page.InvokeAsync(() => page.Find("button[aria-label='Agrandir']").ClickAsync());
        var viewport = context.JSInterop.Invocations.Last(call => call.Identifier == "viewport");
        Assert.AreEqual("in", viewport.Arguments[1]);

        await page.InvokeAsync(() => diagram.SelectLink(link.Kind));
        Assert.HasCount(2, page.FindAll(".graph-path-endpoint"));
        Assert.Contains("nantes_alertes_query", page.Find(".graph-path-endpoint code").TextContent);
        Assert.Contains("alertes", page.FindAll(".graph-path-endpoint")[1].TextContent);
        await page.InvokeAsync(() => diagram.SelectLink(link.Kind));
        Assert.IsEmpty(page.FindAll(".graph-path-endpoint"));
    }
}
