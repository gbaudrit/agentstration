using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.SystemExplorer;
using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class ResourceRelationsTests
{
    [TestMethod]
    public async Task DefinitionAndPublicationsAreIndependentChoicesForTheGraphAndList()
    {
        using var locale = new TestCultureScope("fr-FR");
        var root = Node("Ma connaissance");
        var first = Node("Première publication") with { State = "publication", Evidence = new(Publication: "1.0") };
        var second = Node("Deuxième publication") with { State = "publication", Evidence = new(Publication: "2.0") };
        var client = new Client([root, first, second], [new(root.Id, first.Id, "publication"), new(root.Id, second.Id, "publication")]);
        using var context = Context(client);
        var page = Render(context, root, ResourceScopeRef.Instance);
        page.WaitForAssertion(() => Assert.AreEqual("false", page.Find("section.resource-relations").GetAttribute("aria-busy")));
        Assert.HasCount(3, page.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes);
        await page.InvokeAsync(() => page.Find(".relations-representation-toggle").ClickAsync());

        async Task Choose(string label, bool visible) => await page.FindAll(".relations-representation-filters label")
            .Single(option => option.TextContent.Trim() == label).QuerySelector("input")!.ChangeAsync(visible);

        await page.FindAll(".relations-representation-actions button")
            .Single(button => button.TextContent.Trim() == "Définition uniquement").ClickAsync();
        Assert.AreEqual(root.Id, page.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes.Single().Id);

        await Choose("Définition", false);
        Assert.Contains("Aucune représentation sélectionnée", page.Markup);
        await Choose("Version publiée 1.0", true);
        Assert.AreEqual(first.Id, page.FindComponent<SystemGraphDiagram>().Instance.Options!.Root);
        await Choose("Version publiée 2.0", true);
        await page.Find(".relations-view-switch button:nth-child(2)").ClickAsync();
        Assert.HasCount(2, page.FindAll(".relations-list li"));
        await page.Find(".relations-maximize").ClickAsync();
        Assert.HasCount(2, page.FindAll(".relations-list li"));
        Assert.IsTrue(client.Calls.Single().Query.IncludeRootPublications);
    }

    [TestMethod]
    [DataRow("en-US", "Types", "Tool")]
    [DataRow("fr-FR", "Types", "Outil")]
    public async Task CompactToolbarFiltersWithoutRefetchingAndPreservesFiltersAcrossFullscreen(string culture, string filterLabel, string toolLabel)
    {
        using var locale = new TestCultureScope(culture);
        var root = Node("root");
        var tool = Node("tool"); tool = tool with { Identity = tool.Identity with { Kind = "Tool" } };
        var provider = Node("provider"); provider = provider with { Identity = provider.Identity with { Kind = "ModelProvider" } };
        var extension = Node("extension"); extension = extension with { Identity = extension.Identity with { Kind = "ExtensionRegistration" } };
        var client = new Client([root, tool, provider, extension], [new(root.Id, tool.Id, "declared-reference"),
            new(tool.Id, provider.Id, "declared-reference"), new(provider.Id, extension.Id, "declared-reference")]);
        using var context = Context(client); var page = Render(context, root, ResourceScopeRef.Instance);
        page.WaitForAssertion(() => Assert.AreEqual("false", page.Find("section.resource-relations").GetAttribute("aria-busy")));
        await page.Find(".graph-technical-filter input").ChangeAsync(true);
        Assert.IsEmpty(page.FindAll(".relations-header, .relations-focus-name"));
        Assert.HasCount(1, page.FindAll(".relations-toolbar .relations-maximize"));
        Assert.HasCount(1, page.FindAll(".relations-toolbar .relations-count"));
        await page.Find("select").ChangeAsync("3");
        await page.InvokeAsync(() => page.FindComponent<SystemGraphDiagram>().Instance.Selected.InvokeAsync(tool.Id));
        Assert.HasCount(1, page.FindAll(".relations-inspector"));
        Assert.Contains(filterLabel, page.Find(".relations-filter-toggle").TextContent);
        await page.Find(".relations-filter-toggle").ClickAsync();
        await page.FindAll(".relations-kind-option").Single(label => label.TextContent.Trim() == toolLabel).QuerySelector("input")!.ChangeAsync(false);
        Assert.HasCount(3, page.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes);
        Assert.IsTrue(page.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes.Any(node => node.Id == extension.Id));
        Assert.IsEmpty(page.FindAll(".relations-inspector"));
        Assert.Contains("3 / 4", page.Find(".relations-count").TextContent);
        Assert.HasCount(1, client.Calls);
        await page.Find(".relations-maximize").ClickAsync();
        Assert.IsTrue(page.FindComponent<ModalFrame>().Instance.IsOpen);
        Assert.IsFalse(page.FindAll(".relations-kind-option").Single(label => label.TextContent.Trim() == toolLabel).QuerySelector("input")!.HasAttribute("checked"));
        Assert.HasCount(3, page.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes);
        Assert.HasCount(1, client.Calls);
        await page.Find(".relations-kind-filters > button").ClickAsync();
        Assert.HasCount(4, page.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes);
        await page.FindAll(".relations-kind-option").Single(label => label.TextContent.Trim() == (culture == "fr-FR" ? "Source de données" : "Data source")).QuerySelector("input")!.ChangeAsync(false);
        Assert.IsTrue(page.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes.Any(node => node.Id == root.Id));
        page.Render(p => p.Add(c => c.Context, ResourceScopeRef.Workspace(Guid.NewGuid())));
        page.WaitForAssertion(() => Assert.HasCount(2, client.Calls));
        Assert.IsEmpty(page.FindAll(".relations-kind-filters, .relations-filter-count"));
        Assert.IsFalse(page.FindComponent<ModalFrame>().Instance.IsOpen);
    }
}
