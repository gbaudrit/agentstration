using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.SystemOperations.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Agentstration.Web.SystemExplorer;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class SystemExplorerTests
{
    [TestMethod]
    [DataRow("en-US", "Fit diagram to view", "Managed resource", "External service")]
    [DataRow("fr-FR", "Ajuster le diagramme à la vue", "Ressource gérée", "Service externe")]
    public async Task FittedDiagramAndLocalizedControlsHaveSeparateLayoutRegions(string culture, string fit, string managed, string external)
    {
        using var locale = new TestCultureScope(culture);
        var client = new StreamClient(); using var context = StreamContext(client);
        client.Photo = new([StreamNode(client.Owner, "diagram-fixture")], [], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);
        var cut = context.Render<Agentstration.Web.Components.Pages.SystemExplorer>();
        cut.WaitForElement(".explorer-canvas > [role=region]");
        var footer = cut.Find(".explorer-canvas > .explorer-canvas-footer");
        Assert.HasCount(3, footer.QuerySelectorAll(".explorer-viewport button[aria-label]"));
        CollectionAssert.AreEqual(new[] { managed, external },
            footer.QuerySelectorAll(".explorer-legend span").Select(label => label.TextContent.Trim()).ToArray());
        Assert.IsNull(footer.QuerySelector("[role=region]"));
        await cut.Find($".explorer-viewport button[aria-label='{fit}']").ClickAsync();
        Assert.AreEqual("fit", context.JSInterop.Invocations.Last(call => call.Identifier == "viewport").Arguments[1]);
    }

    [TestMethod]
    public async Task FailedInternalExplorationKeepsTheModalAndClearsThePreviousObservation()
    {
        using var locale = new TestCultureScope("en-US");
        var client = new StreamClient(); using var context = StreamContext(client);
        var node = StreamNode(client.Owner, "previous-private-observation"); var epoch = Guid.NewGuid();
        var cut = context.Render<Agentstration.Web.Components.Pages.SystemExplorer>();
        await client.Push(client.Owner, new(epoch, 1, "start", DateTimeOffset.UnixEpoch, [], [], []));
        await client.Push(client.Owner, new(epoch, 2, "append", DateTimeOffset.UnixEpoch, [node], [], []));
        await client.Push(client.Owner, new(epoch, 3, "complete", DateTimeOffset.UnixEpoch, [], [], []));
        client.For(client.Owner).Writer.TryComplete();
        cut.WaitForAssertion(() => Assert.AreEqual("false", cut.Find(".explorer-workspace").GetAttribute("aria-busy")));
        await cut.Find(".explorer-library-toggle").ClickAsync();
        await cut.Find("[data-inventory-dock]").ClickAsync();
        await cut.Find(".explorer-maximize").ClickAsync();
        await cut.Find(".explorer-explore").ClickAsync();
        cut.WaitForAssertion(() => { Assert.HasCount(2, client.Roots); Assert.IsEmpty(cut.FindAll("[data-testid=explorer-node]")); });
        Assert.HasCount(1, cut.FindAll(".is-maximized"));
        Assert.DoesNotContain("previous-private-observation", cut.Markup, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ExplorationAndPanelSizingPreserveFullscreenActorAndExactNamespace()
    {
        using var locale = new TestCultureScope("en-US");
        var client = new StreamClient(); using var context = StreamContext(client);
        var node = StreamNode(ResourceScopeRef.Instance, "same-name");
        node = node with { Identity = node.Identity with { Namespace = new("qualified") } };
        client.Photo = new([node], [], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);
        var cut = context.Render<Agentstration.Web.Components.Pages.SystemExplorer>();
        cut.WaitForElement("[data-testid=explorer-node]");
        await cut.Find(".explorer-library-toggle").ClickAsync();
        await cut.Find("[data-inventory-dock]").ClickAsync();
        await cut.Find(".explorer-maximize").ClickAsync();
        var url = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri;
        await cut.Find(".explorer-explore").ClickAsync();
        cut.WaitForAssertion(() => { Assert.HasCount(2, client.Roots); Assert.AreEqual("false", cut.Find(".explorer-workspace").GetAttribute("aria-busy")); });
        Assert.AreEqual(node.Id, client.Roots[^1]);
        Assert.AreEqual(node.Identity.Namespace, client.RootNamespaces[^1]);
        Assert.AreEqual(url, context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri);
        Assert.HasCount(1, cut.FindAll(".is-maximized"));
        Assert.HasCount(1, cut.FindAll(".explorer-maximize"));
        Assert.IsEmpty(cut.FindAll(".explorer-workspace-toolbar [data-inventory-dock]"));
        var behavior = cut.FindComponent<SystemExplorerWorkspaceBehavior>();
        await behavior.InvokeAsync(() => behavior.Instance.ResizePane("inspector", 430));
        Assert.Contains("--explorer-inspector-width:430px", cut.Find(".explorer-workspace").GetAttribute("style")!);
        await cut.Find(".explorer-maximize").ClickAsync();
        Assert.Contains("--explorer-inspector-width:430px", cut.Find(".explorer-workspace").GetAttribute("style")!);
        await cut.Find(".explorer-all").ClickAsync();
        cut.WaitForAssertion(() => Assert.HasCount(3, client.Roots));
        Assert.IsNull(client.Roots[^1]);
    }

    [TestMethod]
    public void PaneSizingBoundsAreIndependentAndUnknownHandlesDoNotChangeLayout()
    {
        var sizes = new SystemExplorerPaneSizes();
        Assert.AreEqual(new SystemExplorerPaneSizes(520, 352, 288), sizes.Resize("library", int.MaxValue));
        Assert.AreEqual(new SystemExplorerPaneSizes(272, 280, 288), sizes.Resize("inspector", int.MinValue));
        Assert.AreEqual(new SystemExplorerPaneSizes(272, 352, 600), sizes.Resize("bottom", 10000));
        Assert.AreSame(sizes, sizes.Resize("arbitrary", 450));
    }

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
        await cut.Find(".explorer-maximize").ClickAsync();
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
    [DataRow("[aria-label='Hide information panel']")]
    [DataRow("[data-selection-close]")]
    [DataRow(".explorer-technical-toggle")]
    [DataRow(".explorer-maximize")]
    public async Task OperationalNotesBelongToTheOpenInspector(string control)
    {
        using var locale = new TestCultureScope("en-US");
        var client = new StreamClient();
        using var context = StreamContext(client);
        var node = StreamNode(client.Owner, "agent");
        client.Photo = new([node], [], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);
        var cut = context.Render<Agentstration.Web.Components.Pages.SystemExplorer>();
        cut.WaitForElement("[data-testid=explorer-node]");
        await cut.Find("[data-testid=explorer-node] button").ClickAsync();
        var previous = cut.FindComponent<SystemOperationsPanel>().Instance.Changed;
        var facts = new SystemOperationalFacts(node.Id, node.Identity, "definition", "unknown", "unknown", "unknown",
            null, [], client.Owner, client.Owner, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "attested-window", false, []);
        await cut.InvokeAsync(() => previous.InvokeAsync(facts));
        Assert.IsTrue(cut.FindComponent<SystemGraphDiagram>().Instance.OverlayNotes!.ContainsKey(node.Id));

        await cut.Find(control).ClickAsync();
        Assert.IsNull(cut.FindComponent<SystemGraphDiagram>().Instance.OverlayNotes);
        if (control != ".explorer-maximize")
        {
            Assert.IsEmpty(cut.FindComponents<SystemOperationsPanel>());
            await cut.Find("[aria-label='Show information panel']").ClickAsync();
        }

        // Reopening the same node must not accept either data or a clear from the previous subscription.
        var current = cut.FindComponent<SystemOperationsPanel>().Instance.Changed;
        await cut.InvokeAsync(() => previous.InvokeAsync(facts));
        Assert.IsNull(cut.FindComponent<SystemGraphDiagram>().Instance.OverlayNotes);
        await cut.InvokeAsync(() => current.InvokeAsync(facts));
        await cut.InvokeAsync(() => previous.InvokeAsync(null));
        Assert.IsTrue(cut.FindComponent<SystemGraphDiagram>().Instance.OverlayNotes!.ContainsKey(node.Id));
        await cut.InvokeAsync(() => current.InvokeAsync(null));
        Assert.IsNull(cut.FindComponent<SystemGraphDiagram>().Instance.OverlayNotes);
        Assert.HasCount(1, client.Roots);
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
        await cut.Find(".explorer-maximize").ClickAsync();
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
