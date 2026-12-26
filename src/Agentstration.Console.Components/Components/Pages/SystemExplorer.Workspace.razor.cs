using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Console;
using Agentstration.Web.SystemExplorer;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Agentstration.Web.Components.Pages;

public partial class SystemExplorer
{
    private bool inspectorOpen, maximized, libraryOpen, inventoryBelow;
    private string? pendingCenter;
    private bool localExploration;
    private string? explorationRoot;
    private ResourceNamespace? explorationNamespace;
    private SystemExplorerPaneSizes paneSizes = new();
    private async Task ExploreNodeAsync(string id)
    {
        var node = page?.Nodes.FirstOrDefault(value => value.Id == id);
        if (node is null || loading) return;
        localExploration = true; explorationRoot = node.Id; explorationNamespace = node.Identity.Namespace;
        showDiagram = true; pendingCenter = node.Id;
        await LoadAsync(preserveWorkspace: true);
    }
    private async Task ExploreAllAsync()
    {
        if (loading) return;
        localExploration = true; explorationRoot = null; explorationNamespace = resourceNamespace;
        await LoadAsync(preserveWorkspace: true);
    }
    private bool HasCanvas => showDiagram && !diagramFailed && page?.Nodes.Count > 0
        && (Perspective != "deployment" || configuration is not null && (diagramOptions?.Mode != "observed" || HasPlacement));
    private readonly string workspaceTitleId = "explorer-workspace-" + Guid.NewGuid().ToString("N");
    private SystemExplorerInventoryState inventoryState = new();
    private ElementReference maximizeButton;
    private SystemGraphDiagram? diagram;
    private SystemGraphDiagramOptions? resourceOptions;
    private string? fullscreenLocation;
    private SystemGraphDiagramOptions EffectiveDiagramOptions => diagramOptions ??
        (resourceOptions?.Root == ActiveRoot ? resourceOptions : resourceOptions = new("resource", ActiveRoot));
    private IReadOnlyList<SystemExplorerLink> InventoryLinks => summary?.Links ??
        (page is null ? [] : SystemGraphResourceVisibility.Apply(SystemExplorerSummaries.CreateTechnical(page), showTechnicalResources, ActiveRoot).Links);
    private IReadOnlyList<SystemGraphNode> SelectedRepresentedNodes => selected is null ? []
        : summary?.RepresentedNodes.GetValueOrDefault(selected.Id) ?? new[] { selected };
    private string NodeExplorerUrl(SystemGraphNode node) => ExplorerUrl(node.Id, node.Identity.Namespace);
    private void ToggleInventoryDock() { inventoryBelow = !inventoryBelow; libraryOpen = true; }
    private async Task RecenterSelectedAsync()
    {
        if (selected is null || page is null) return;
        var target = summary?.RepresentedNodes.FirstOrDefault(pair => pair.Value.Any(node => node.Id == selected.Id)).Key ?? selected.Id;
        if (visualPage?.Nodes.Any(node => node.Id == target) == true)
        {
            if (diagram is not null) await diagram.FocusNodeAsync(target);
            return;
        }
        var candidates = VisibleInventoryNodes.Where(node => node.Id != ActiveRoot).ToArray();
        var index = Array.FindIndex(candidates, node => node.Id == target);
        if (index < 0) return;
        windowOffset = index / WindowCapacity * WindowCapacity;
        RefreshWindow();
        if (visualPage?.Nodes.Any(node => node.Id == target) != true) { technicalDiagram = true; RefreshSummary(); target = selected.Id; }
        pendingCenter = target;
    }
    private async Task DiagramLoadingChanged(bool loadingDiagram)
    {
        if (loadingDiagram || pendingCenter is not { } target || diagram is null) return;
        pendingCenter = null;
        await diagram.FocusNodeAsync(target);
    }
    private void ToggleInspector()
    {
        if (inspectorOpen) CloseInspector();
        else inspectorOpen = true;
    }
    private void CloseInspector() { inspectorOpen = false; ResetOperations(); }
    private void ToggleMaximized() { ResetOperations(); maximized = !maximized; if (maximized) fullscreenLocation = Navigation.Uri; }
    private void CloseMaximized() { ResetOperations(); maximized = false; }
    private async Task RestoreMaximizeFocusAsync()
    {
        if (maximized || fullscreenLocation != Navigation.Uri) return;
        try { await maximizeButton.FocusAsync(preventScroll: true); }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
    }
}
