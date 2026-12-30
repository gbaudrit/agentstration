using Agentstration.Agents;
using Agentstration.Resources;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components;

public partial class AgentResourcePreview
{
    [Parameter, EditorRequired] public ScopedResourceAddress Address { get; set; }
    [Parameter] public ResourcePreviewExpectation? Expectation { get; set; }
    [Parameter, EditorRequired] public string OverviewHref { get; set; } = string.Empty;
    [Parameter, EditorRequired] public string DefinitionHref { get; set; } = string.Empty;
    [Parameter, EditorRequired] public string RunHref { get; set; } = string.Empty;

    private AgentResource? resource;
    private ResourceLoadState loadState = new(ResourceLoadStatus.Loading);
    private CancellationTokenSource? pending;
    private string? requestedKey;
    private long revision;
    private bool disposed;
    private string SelectionKey => $"{Context.Current?.UserId:D}|{Context.Current?.SelectedScopeRef}|{(Address.ScopeRef == default ? string.Empty : Address.ScopeRef.Value)}|{Address.Namespace}|{Address.Kind}|{Address.Name}|{Expectation}";
    [CascadingParameter] internal ResourceQuickActionPreview? QuickActionPreview { get; set; }

    protected override void OnInitialized() => Context.Changed += ContextChanged;
    private void ContextChanged() => _ = InvokeAsync(async () => { if (disposed) return; await LoadAsync(); if (!disposed) StateHasChanged(); });

    protected override Task OnParametersSetAsync()
    {
        if (requestedKey == SelectionKey) return Task.CompletedTask;
        return LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (disposed) return;
        var target = Address;
        var key = requestedKey = SelectionKey;
        var requestRevision = ++revision;
        pending?.Cancel();
        pending?.Dispose();
        pending = new CancellationTokenSource();
        var token = pending.Token;
        resource = null;
        QuickActionPreview?.Clear();
        loadState = new(ResourceLoadStatus.Loading);
        var (saved, state) = await ConsoleResourceQuickActions.ReadAsync(target, AgentResourceKinds.Agent, Context, Expectation,
            ct => Client.GetAgentAsync(target.Namespace, target.Name, target.ScopeRef, ct), token);
        if (disposed || requestRevision != revision || key != SelectionKey) return;
        resource = saved;
        loadState = state;
        QuickActionPreview?.Set(Expectation, Context.Current, saved);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Context.Changed -= ContextChanged;
        revision++;
        pending?.Cancel();
        pending?.Dispose();
        GC.SuppressFinalize(this);
    }
}
