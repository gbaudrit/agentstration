using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Console;
using Agentstration.Web.SystemExplorer;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Agentstration.Web.Components.Pages;

public partial class SystemExplorer
{
    private bool inspectorOpen, maximized;
    private readonly string workspaceTitleId = "explorer-workspace-" + Guid.NewGuid().ToString("N");
    private SystemExplorerInventoryState inventoryState = new();
    private ElementReference maximizeButton;
    private SystemGraphDiagram? diagram;
    private SystemGraphDiagramOptions? resourceOptions;
    private string? fullscreenLocation;
    private SystemGraphDiagramOptions EffectiveDiagramOptions => diagramOptions ??
        (resourceOptions?.Root == ActiveRoot ? resourceOptions : resourceOptions = new("resource", ActiveRoot));
    private IReadOnlyList<SystemExplorerLink> InventoryLinks => summary?.Links ??
        (page is null ? [] : SystemExplorerSummaries.CreateTechnical(page).Links);
    private IReadOnlyList<SystemGraphNode> SelectedRepresentedNodes => selected is null ? []
        : summary?.RepresentedNodes.GetValueOrDefault(selected.Id) ?? new[] { selected };
    private string NodeExplorerUrl(SystemGraphNode node) => ExplorerUrl(node.Id, node.Identity.Namespace);
    private void CloseInspector() => inspectorOpen = false;
    private void ToggleMaximized() { maximized = !maximized; if (maximized) fullscreenLocation = Navigation.Uri; }
    private void CloseMaximized() => maximized = false;
    private async Task RestoreMaximizeFocusAsync()
    {
        if (maximized || fullscreenLocation != Navigation.Uri) return;
        try { await maximizeButton.FocusAsync(preventScroll: true); }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
    }
}
