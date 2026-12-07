using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Console;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.SystemExplorer;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class SystemExplorerTests
{
    [TestMethod]
    public async Task DockedWorkspaceKeepsTablesOutsideTheStageAndCentersWithoutNavigation()
    {
        using var locale = new TestCultureScope("en-US");
        var client = new StreamClient(); using var context = StreamContext(client);
        var first = StreamNode(client.Owner, "first"); var second = StreamNode(client.Owner, "second");
        client.Photo = new([first, second], [new(first.Id, second.Id, "declared-reference")], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);
        var cut = context.Render<Agentstration.Web.Components.Pages.SystemExplorer>();
        cut.WaitForElement(".explorer-library");
        Assert.IsTrue(cut.Find(".explorer-library").HasAttribute("hidden"));
        await cut.Find(".explorer-library-toggle").ClickAsync();
        Assert.IsFalse(cut.Find(".explorer-library").HasAttribute("hidden"));
        await cut.Find("[aria-label='Move tables below the diagram']").ClickAsync();
        Assert.HasCount(1, cut.FindAll(".explorer-bottom-inventory"));
        Assert.IsEmpty(cut.FindAll(".explorer-stage [data-testid=explorer-resources]"));
        await cut.FindAll("[data-testid=explorer-node]")[1].QuerySelector("button")!.ClickAsync();
        Assert.HasCount(1, cut.FindAll(".explorer-stage [data-testid=explorer-selection]"));
        await cut.Find("[data-selection-maximize]").ClickAsync();
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var location = navigation.Uri;
        await cut.Find("[data-selection-center]").ClickAsync();
        Assert.AreEqual(location, navigation.Uri);
        Assert.HasCount(1, cut.FindAll(".explorer-workspace.is-maximized"));
        var viewport = context.JSInterop.Invocations.Last(call => call.Identifier == "viewport");
        Assert.AreEqual("node", viewport.Arguments[1]);
        Assert.AreEqual(second.Id, viewport.Arguments[2]);
        Assert.HasCount(1, client.Roots);
        Assert.HasCount(1, cut.FindAll(".explorer-modal-host dialog"));
    }

    [TestMethod]
    public async Task WorkspaceKeepsLocalQueriesAndSelectionAcrossFullscreenWithoutRefetching()
    {
        using var locale = new TestCultureScope("en-US");
        var client = new StreamClient(); using var context = StreamContext(client);
        var owner = ResourceScopeRef.Instance;
        var nodes = Enumerable.Range(0, 45).Select(i => StreamNode(owner, $"resource-{i:D2}") with { Evidence = new(3, ETag: "saved") }).ToArray();
        var edge = new SystemGraphRelation(nodes[0].Id, nodes[1].Id, "declared-reference", "definition.model");
        client.Photo = new(nodes, [edge], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);
        var cut = context.Render<Agentstration.Web.Components.Pages.SystemExplorer>();
        cut.WaitForAssertion(() => Assert.HasCount(20, cut.FindAll("[data-testid=explorer-node]")));
        Assert.IsEmpty(cut.FindComponents<Stub<ConsoleResourcePreview>>(), "Previews must load only on selection.");
        var inventory = cut.FindComponent<SystemExplorerInventory>();
        await cut.InvokeAsync(() => inventory.Instance.StateChanged.InvokeAsync(new() { Resources = new() { Search = "resource-4", PageSize = 20 } }));
        cut.WaitForAssertion(() => Assert.HasCount(5, cut.FindAll("[data-testid=explorer-node]")));
        await cut.FindAll("[data-testid=explorer-node]")[0].QuerySelector("button")!.ClickAsync();
        var preview = cut.FindComponent<Stub<ConsoleResourcePreview>>().Instance.Parameters;
        Assert.AreEqual(ScopedResourceAddress.Create(owner, ResourceNamespace.Default, "Agent", "resource-40"), preview.Get(p => p.Address));
        Assert.AreEqual(new ResourcePreviewExpectation(client.Owner, nodes[40].Identity.ResourceUid, 3, "saved"), preview.Get(p => p.Expectation));
        await cut.Find("[data-selection-maximize]").ClickAsync();
        cut.WaitForElement(".explorer-workspace.is-maximized");
        Assert.HasCount(5, cut.FindAll("[data-testid=explorer-node]"));
        Assert.HasCount(1, cut.FindAll("[data-testid=explorer-selection]"));
        await cut.Find(".explorer-maximize").ClickAsync();
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll(".is-maximized")));
        Assert.HasCount(1, client.Roots);
        await cut.Find("[data-selection-close]").ClickAsync();
        await cut.FindAll("[role=tab]")[1].ClickAsync();
        cut.WaitForElement("[data-testid=explorer-link]");
        await cut.Find("[data-testid=explorer-link] button").ClickAsync();
        Assert.IsEmpty(cut.FindComponents<Stub<ConsoleResourcePreview>>());
        Assert.Contains("definition.model", cut.Find("[data-testid=explorer-selection]").TextContent);
        Assert.HasCount(2, cut.FindAll(".explorer-link-endpoints button"));
        await cut.FindAll(".explorer-link-endpoints button")[1].ClickAsync();
        Assert.AreEqual(nodes[1].Identity.ResourceUid, cut.FindComponent<Stub<ConsoleResourcePreview>>().Instance.Parameters.Get(p => p.Expectation)!.Uid);
        await cut.FindAll("[role=tab]")[0].ClickAsync();
        Assert.HasCount(5, cut.FindAll("[data-testid=explorer-node]"));
        Assert.HasCount(1, client.Roots);
    }

    [TestMethod]
    public async Task ExternalSelectionNeverInvokesAFamilyPreviewOrManagedCommands()
    {
        using var locale = new TestCultureScope("en-US");
        var client = new StreamClient(); using var context = StreamContext(client);
        var service = StreamNode(client.Owner, "remote") with { Identity = StreamNode(client.Owner, "remote").Identity with { Kind = "ConnectedService" } };
        service = service with { Id = SystemGraphIds.Definition(service.Identity.ResourceUid) };
        var external = service with { Id = "external-service:declaration", State = "declared-external-service", ExternalService = new("https://public.invalid", "baseUrl") };
        client.Photo = new([service, external], [new(service.Id, external.Id, "declared-external-service")], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);
        var cut = context.Render<Agentstration.Web.Components.Pages.SystemExplorer>();
        cut.WaitForElement("[data-testid=explorer-node]");
        await cut.FindComponent<SystemGraphDiagram>().InvokeAsync(() => cut.FindComponent<SystemGraphDiagram>().Instance.Selected.InvokeAsync(external.Id));
        Assert.IsEmpty(cut.FindComponents<Stub<ConsoleResourcePreview>>());
        Assert.IsEmpty(cut.FindComponents<SystemOperationsPanel>());
        Assert.Contains("https://public.invalid", cut.Find("[data-testid=explorer-selection]").TextContent);
        await cut.Find("[data-testid=explorer-selection]").QuerySelectorAll("button").Single(button => button.TextContent == "Show the declaring service").ClickAsync();
        Assert.AreEqual(service.Identity.ResourceUid, cut.FindComponent<Stub<ConsoleResourcePreview>>().Instance.Parameters.Get(p => p.Expectation)!.Uid);
    }
}
