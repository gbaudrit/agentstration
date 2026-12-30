using System.Text.Json;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Console;
using Agentstration.Web.SystemExplorer;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;

namespace Agentstration.Web.Components.ResourceRelations;

public partial class ResourceRelations
{
    [Parameter, EditorRequired] public ResourceScopeRef Context { get; set; }
    [Parameter, EditorRequired] public ResourceNamespace Namespace { get; set; } = ResourceNamespace.Default;
    [Parameter, EditorRequired] public string Root { get; set; } = string.Empty;
    [Parameter] public int InitialDepth { get; set; } = 1;
    [Parameter] public SystemGraphDirection InitialDirection { get; set; } = SystemGraphDirection.Dependencies;
    [Parameter] public EventCallback<SystemGraphNode> SelectedChanged { get; set; }
    [Parameter] public RenderFragment<ResourceRelationsSelection>? SelectedResourceContent { get; set; }
    [Parameter] public EventCallback<SystemGraphNode> OpenResource { get; set; }
    [Parameter] public EventCallback<ResourceRelationsFocus> OpenExplorer { get; set; }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private (ResourceScopeRef Context, ResourceNamespace Namespace, string Root, SystemGraphDirection Direction)? parameters;
    private CancellationTokenSource? cancellation;
    private long requestVersion;
    private bool reload, disposed, loading = true, failed, truncated, diagramFailed, showDiagram = true;
    private bool maximized, inspectorOpen, diagramLoading, filtersOpen, showTechnicalResources;
    private readonly HashSet<string> hiddenKinds = new(StringComparer.Ordinal);
    private HashSet<string>? visibleRepresentations;
    private bool representationsOpen;
    private readonly string titleId = "relations-" + Guid.NewGuid().ToString("N");
    private string? fullscreenLocation;
    private ElementReference maximizeButton, inspectorButton;
    private SystemGraphDiagram? diagram;
    private bool IsGraphView => showDiagram && !diagramFailed;
    private string focusRoot = string.Empty;
    private ResourceNamespace focusNamespace;
    private SystemGraphDirection direction;
    private int depth = 1;
    private SystemGraphPage? observation;
    private ResourceRelationsView? view;
    private SystemGraphNode? selected;
    private SystemExplorerLink? selectedLink;
    private IReadOnlyDictionary<string, string> relationshipLabels = new Dictionary<string, string>();
    private SystemGraphDiagramOptions? diagramOptions;
    private IReadOnlyDictionary<string, string>? rootNote;
    private long diagramKey;
    private string T(string key) => Localizer[key];
    private string Name(SystemGraphNode node) => node.DisplayName
        ?? observation?.Nodes.FirstOrDefault(value => value.Id == SystemGraphIds.Definition(node.Identity.ResourceUid))?.DisplayName
        ?? node.Identity.Name;
    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonOptions);

    private string KindLabel(SystemGraphNode node) => KindLabel(node.DisplayKind);
    private string KindLabel(string kind)
    {
        var label = Localizer["RelationsKind." + kind];
        return label.ResourceNotFound ? kind : label.Value;
    }
    private static string KindIcon(SystemGraphNode node) => node.DisplayKind switch
    {
        "ExternalService" => "cloud",
        "Agent" or "AgentRevision" => "robot",
        "Tool" or "ToolDefinition" or "PrivateMemoryTool" => "tool",
        "ToolSet" => "package",
        "Knowledge" or "KnowledgeVersion" => "brain",
        "Projection" => "route",
        "KnowledgeUnit" => "book",
        "KnowledgeBoundUnit" or "KnowledgeBinding" => "link",
        "Store" or "StoreProfileVersion" or "StoreProfileDefinition" => "database",
        "DataSource" => "database",
        "ConnectedService" or "ToolProvider" => "plug-connected",
        "ModelProfile" or "ModelProvider" => "cpu",
        "RuntimeProfile" or "AgentDeployment" => "server",
        "Flow" or "FlowVersion" => "route",
        "Extension" or "ExtensionInstallation" or "ExtensionRegistration" => "puzzle",
        "System" => "hierarchy",
        _ => "cube"
    };
    protected override void OnInitialized() => Navigation.LocationChanged += LocationChanged;
    private void ToggleMaximized()
    {
        maximized = !maximized;
        if (maximized) fullscreenLocation = Navigation.Uri;
    }
    private void CloseMaximized() => maximized = false;
    private async Task RestoreMaximizeFocusAsync()
    {
        if (disposed || maximized || fullscreenLocation != Navigation.Uri) return;
        try { await maximizeButton.FocusAsync(preventScroll: true); }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
    }
    private void LocationChanged(object? sender, LocationChangedEventArgs args)
    {
        if (!maximized) return;
        _ = InvokeAsync(() => { maximized = false; fullscreenLocation = null; StateHasChanged(); });
    }
    private void ChangePresentation(bool graph) { showDiagram = graph; if (graph) diagramFailed = false; }
    private async Task CloseInspector()
    {
        inspectorOpen = false; selectedLink = null;
        try { await inspectorButton.FocusAsync(preventScroll: true); }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
    }

    protected override void OnParametersSet()
    {
        var next = (Context, Namespace, Root, InitialDirection);
        if (parameters == next) return;
        parameters = next;
        maximized = false; fullscreenLocation = null; hiddenKinds.Clear(); filtersOpen = false; showTechnicalResources = false;
        visibleRepresentations = null; representationsOpen = false;
        cancellation?.Cancel(); ++requestVersion;
        focusRoot = Root; focusNamespace = Namespace;
        direction = InitialDirection; depth = Math.Clamp(InitialDepth, 1, ResourceRelationsPresentation.MaximumDepth);
        Clear(); reload = true;
    }
    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        if (!reload) return Task.CompletedTask;
        reload = false;
        return LoadAsync();
    }
    private void Clear()
    {
        observation = null; view = null; selected = null; selectedLink = null; inspectorOpen = false;
        failed = false; loading = true; truncated = false; diagramFailed = false; ++diagramKey;
    }
    public Task RefreshAsync() => LoadAsync();
    private async Task LoadAsync()
    {
        if (disposed) return;
        cancellation?.Cancel(); cancellation?.Dispose();
        var pending = cancellation = new();
        var current = ++requestVersion;
        Clear();
        if (string.IsNullOrWhiteSpace(focusRoot) || string.IsNullOrWhiteSpace(Context.Value)
            || direction is not (SystemGraphDirection.Dependencies or SystemGraphDirection.Usages))
        { failed = true; loading = false; await InvokeAsync(StateHasChanged); return; }
        var buffer = new SystemGraphStreamBuffer();
        try
        {
            var query = new SystemGraphStreamQuery(focusNamespace, focusRoot, MaximumDepth: 32, Direction: direction) { IncludeRootPublications = true };
            await foreach (var frame in Client.StreamAsync(Context, query, pending.Token))
            {
                if (disposed || current != requestVersion || pending.IsCancellationRequested) return;
                if (!buffer.Apply(frame)) throw new InvalidOperationException("The graph observation was invalidated.");
                if (frame.Kind != "heartbeat")
                {
                    observation = buffer.Page; truncated = buffer.Truncated;
                    RefreshView();
                    await InvokeAsync(StateHasChanged);
                }
            }
            if (!buffer.Complete) throw new InvalidOperationException("The graph observation did not complete.");
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception)
        {
            if (disposed || current != requestVersion) return;
            Clear(); failed = true;
        }
        finally
        {
            if (!disposed && current == requestVersion) { loading = false; await InvokeAsync(StateHasChanged); }
        }
    }
    private void RefreshView()
    {
        if (observation is null) { view = null; return; }
        var next = ResourceRelationsPresentation.Create(observation, focusRoot, direction, depth, hiddenKinds, showTechnicalResources, visibleRepresentations);
        var labels = next.Summary.Links.ToDictionary(link => link.Id, LinkTitle, StringComparer.Ordinal);
        foreach (var node in next.Summary.Graph.Nodes) labels["kind:" + node.DisplayKind] = KindLabel(node);
        // Heartbeats and arrivals outside the displayed neighborhood never restart layout.
        if (view is null || !view.Summary.Graph.Nodes.SequenceEqual(next.Summary.Graph.Nodes)
            || !view.Summary.Graph.Relations.SequenceEqual(next.Summary.Graph.Relations)
            || !view.Roots.SequenceEqual(next.Roots)
            || !relationshipLabels.OrderBy(pair => pair.Key, StringComparer.Ordinal).SequenceEqual(labels.OrderBy(pair => pair.Key, StringComparer.Ordinal)))
        {
            view = next; relationshipLabels = labels;
            diagramOptions = new("resource", next.Roots.FirstOrDefault());
            rootNote = next.Roots.ToDictionary(id => id, _ => T("RelationsRoot"), StringComparer.Ordinal);
        }
        else view = next with { Summary = next.Summary with { Graph = view.Summary.Graph } };
        if ((selected is not null && !next.Summary.Graph.Nodes.Any(node => node.Id == selected.Id))
            || (selectedLink is not null && !next.Summary.Links.Any(link => link.Id == selectedLink.Id)))
            inspectorOpen = false;
        selected = next.Summary.Graph.Nodes.FirstOrDefault(node => node.Id == selected?.Id)
            ?? next.Summary.Graph.Nodes.FirstOrDefault(node => next.Roots.Contains(node.Id));
        selectedLink = next.Summary.Links.FirstOrDefault(link => link.Id == selectedLink?.Id);
    }
    private string LinkTitle(SystemExplorerLink link) => SystemExplorerLinkLabels.Title(link, Localizer, Name);
    private Task ChangeDirectionAsync(SystemGraphDirection value)
    {
        direction = value;
        depth = focusRoot == Root ? Math.Clamp(InitialDepth, 1, ResourceRelationsPresentation.MaximumDepth) : 1;
        return LoadAsync();
    }
    private void ChangeDepth(int value) { depth = Math.Clamp(value, 1, ResourceRelationsPresentation.MaximumDepth); RefreshView(); }
    private void Expand() => ChangeDepth(depth + 1);
    private void ChangeKind(string kind, bool visible)
    {
        if (visible) hiddenKinds.Remove(kind); else hiddenKinds.Add(kind);
        RefreshView();
    }
    private void ChangeRepresentation(string id, bool visible)
    {
        if (view is null) return;
        visibleRepresentations ??= view.Representations.Select(choice => choice.Id).ToHashSet(StringComparer.Ordinal);
        if (visible) visibleRepresentations.Add(id); else visibleRepresentations.Remove(id);
        RefreshView();
    }
    private void ShowDefinitionOnly() { visibleRepresentations = new(StringComparer.Ordinal) { focusRoot }; RefreshView(); }
    private void ResetRepresentations() { visibleRepresentations = null; RefreshView(); }
    private void ChangeTechnicalResources(bool visible) { showTechnicalResources = visible; RefreshView(); }
    private void ResetKinds() { hiddenKinds.Clear(); RefreshView(); }
    private async Task SelectNodeAsync(string id)
    {
        var node = view?.Summary.Graph.Nodes.FirstOrDefault(value => value.Id == id);
        if (node is null || disposed) return;
        selected = node; selectedLink = null; inspectorOpen = true;
        await SelectedChanged.InvokeAsync(node);
    }
    private void SelectLink(string id)
    {
        selectedLink = view?.Summary.Links.FirstOrDefault(link => link.Id == id);
        inspectorOpen = selectedLink is not null;
    }
    private Task RecenterAsync()
    {
        if (selected is null) return Task.CompletedTask;
        visibleRepresentations = null; representationsOpen = false;
        focusRoot = selected.Id; focusNamespace = selected.Identity.Namespace; depth = 1;
        return LoadAsync();
    }
    private Task ResetFocusAsync()
    {
        visibleRepresentations = null; representationsOpen = false;
        focusRoot = Root; focusNamespace = Namespace; depth = Math.Clamp(InitialDepth, 1, ResourceRelationsPresentation.MaximumDepth);
        return LoadAsync();
    }
    private Task OpenExplorerAsync()
    {
        var root = view?.Roots is [var focused] ? focused : focusRoot;
        var ns = view?.Summary.Graph.Nodes.FirstOrDefault(node => node.Id == root)?.Identity.Namespace ?? focusNamespace;
        return OpenExplorer.InvokeAsync(new(Context, ns, root, direction, depth));
    }
    public void Dispose()
    {
        disposed = true; ++requestVersion; cancellation?.Cancel(); cancellation?.Dispose();
        Navigation.LocationChanged -= LocationChanged;
        GC.SuppressFinalize(this);
    }
}
