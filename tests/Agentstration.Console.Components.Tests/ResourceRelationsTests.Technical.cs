using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.SystemExplorer;
using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class ResourceRelationsTests
{
    [TestMethod]
    [DataRow("en-US", "Show technical resources", "Technical resources hidden: 1")]
    [DataRow("fr-FR", "Afficher les ressources techniques", "Ressources techniques masquées : 1")]
    public async Task TechnicalResourcesStartHiddenAndToggleWithoutRefetchOrLosingFullscreen(string culture, string label, string count)
    {
        using var locale = new TestCultureScope(culture);
        var root = Node("storage"); root = root with { Identity = root.Identity with { Kind = "Storage" } };
        var type = Node("custom-type"); type = type with { Identity = type.Identity with { Kind = "StorageType" } };
        var client = new Client([root, type], [new(root.Id, type.Id, "exact-dependency")]);
        using var context = Context(client); var cut = Render(context, root, ResourceScopeRef.Instance);
        cut.WaitForAssertion(() => Assert.AreEqual("false", cut.Find("section.resource-relations").GetAttribute("aria-busy")));
        Assert.Contains(label, cut.Find(".graph-technical-filter").TextContent);
        Assert.AreEqual(count, cut.Find(".graph-technical-hidden").TextContent);
        Assert.HasCount(1, cut.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes);
        await cut.Find(".graph-technical-filter input").ChangeAsync(true);
        Assert.HasCount(2, cut.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes);
        await cut.InvokeAsync(() => cut.FindComponent<SystemGraphDiagram>().Instance.Selected.InvokeAsync(type.Id));
        Assert.HasCount(1, cut.FindAll(".relations-inspector"));
        await cut.Find(".relations-maximize").ClickAsync();
        Assert.IsTrue(cut.FindComponent<ModalFrame>().Instance.IsOpen);
        Assert.IsTrue(cut.Find(".graph-technical-filter input").HasAttribute("checked"));
        await cut.Find(".graph-technical-filter input").ChangeAsync(false);
        Assert.IsTrue(cut.FindComponent<ModalFrame>().Instance.IsOpen);
        Assert.IsEmpty(cut.FindAll(".relations-inspector")); Assert.HasCount(1, client.Calls);
        await cut.Find(".relations-view-switch button:nth-child(2)").ClickAsync();
        Assert.HasCount(1, cut.FindAll(".relations-list li"));
        await cut.InvokeAsync(cut.Instance.RefreshAsync);
        Assert.HasCount(2, client.Calls); Assert.HasCount(1, cut.FindAll(".relations-list li"));
    }
}
