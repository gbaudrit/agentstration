using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.SystemExplorer;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class SystemExplorerTests
{
    [TestMethod]
    [DataRow("en-US", "Show technical resources")]
    [DataRow("fr-FR", "Afficher les ressources techniques")]
    public async Task TechnicalVisibilityIsSharedByGraphInventoryAndFullscreenWithoutReadingAgain(string culture, string label)
    {
        using var locale = new TestCultureScope(culture);
        var client = new StreamClient(); var storage = StreamNode(client.Owner, "Storage"); storage = storage with { Identity = storage.Identity with { Kind = "Storage" } };
        var type = StreamNode(client.Owner, "manual-type"); type = type with { Identity = type.Identity with { Kind = "StorageType" } };
        client.Photo = new([storage, type], [new(storage.Id, type.Id, "exact-dependency", "definition.type")], "s", DateTimeOffset.UnixEpoch, "partial", false, false, null);
        using var context = StreamContext(client);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/system-explorer?root=" + Uri.EscapeDataString(storage.Id));
        var cut = context.Render<Agentstration.Web.Components.Pages.SystemExplorer>();
        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll("[data-testid=explorer-node]")));
        Assert.Contains(label, cut.Find(".graph-technical-filter").TextContent);
        Assert.HasCount(1, cut.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes);
        await cut.Find(".graph-technical-filter input").ChangeAsync(true);
        Assert.HasCount(2, cut.FindAll("[data-testid=explorer-node]"));
        Assert.HasCount(2, cut.FindComponent<SystemGraphDiagram>().Instance.Page.Nodes);
        await cut.InvokeAsync(() => cut.FindComponent<SystemGraphDiagram>().Instance.Selected.InvokeAsync(type.Id));
        Assert.HasCount(1, cut.FindAll("[data-testid=explorer-selection]"));
        await cut.Find(".explorer-maximize").ClickAsync();
        Assert.IsTrue(cut.FindComponent<ModalFrame>().Instance.IsOpen);
        await cut.Find(".graph-technical-filter input").ChangeAsync(false);
        Assert.IsTrue(cut.FindComponent<ModalFrame>().Instance.IsOpen);
        Assert.IsEmpty(cut.FindAll("[data-testid=explorer-selection]"));
        Assert.HasCount(1, client.Roots);
        await cut.FindAll(".explorer-display-controls button")[1].ClickAsync();
        Assert.HasCount(1, cut.FindAll("[data-testid=explorer-node]"));
    }
}
