using System.Net;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components.Pages;

public partial class ResourceLifecycleInventory
{
    [SupplyParameterFromQuery(Name = "uid")] public Guid? Uid { get; set; }
    [SupplyParameterFromQuery(Name = "version")] public string? Version { get; set; }

    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? pending;
    private ResourceScopeRef? scope;
    private ResourceLifecyclePage page = new([], null);
    private ResourceLoadState loadState = new(ResourceLoadStatus.Loading);
    private CollectionQuery query = new() { PageSize = 50 };
    private readonly List<int> offsets = [0];
    private bool initialized;
    private bool disposed;
    private bool HasUid => Uid is { } uid && uid != Guid.Empty;
    private bool CanWrite => Context.HasPermission(AuthorizationPermissions.ResourcesWrite);
    private CollectionPagination Pagination => new(query.Page, query.PageSize, page.NextOffset is not null) { PageSizes = [50] };

    protected override async Task OnParametersSetAsync()
    {
        if (!initialized)
        {
            initialized = true;
            Context.Changed += ContextChanged;
            await Context.EnsureLoadedAsync(lifetime.Token);
        }
        if (!disposed && !HasUid) await LoadAsync();
    }

    private async Task ChangeQueryAsync(CollectionQuery next)
    {
        if (next.PageSize != 50 || next.Page < 1 || next.Page > offsets.Count + 1) return;
        if (next.Page == offsets.Count + 1)
        {
            if (page.NextOffset is not { } offset) return;
            offsets.Add(offset);
        }
        query = next;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (disposed || HasUid) return;
        pending?.Cancel();
        pending?.Dispose();
        pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = pending.Token;
        ResourceScopeRef? target = ResourceScopeRef.TryParse(Context.Current?.SelectedScopeRef, out var current) ? current : null;
        if (target != scope)
        {
            scope = target;
            page = new([], null);
            offsets.Clear();
            offsets.Add(0);
            query = new() { PageSize = 50 };
        }
        if (Context.Error is not null || !CanWrite || scope is null)
        {
            page = new([], null);
            loadState = new(Context.Error is null ? ResourceLoadStatus.Forbidden : ResourceLoadStatus.Failed);
            return;
        }
        loadState = new(ResourceLoadStatus.Loading);
        try
        {
            var result = await Client.GetPageAsync(scope.Value, offsets[query.Page - 1], query.PageSize, token);
            if (token.IsCancellationRequested) return;
            page = result;
            loadState = new(ResourceLoadStatus.Ready) { HasContent = true };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or AgentstrationApiException or OperationCanceledException)
        {
            if (token.IsCancellationRequested) return;
            page = new([], null);
            var forbidden = ex is AgentstrationApiException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized };
            loadState = new(forbidden ? ResourceLoadStatus.Forbidden : ResourceLoadStatus.Failed);
        }
    }

    private async Task RetryAsync()
    {
        if (Context.Error is not null) await Context.LoadAsync(lifetime.Token);
        await LoadAsync();
    }

    private void ContextChanged()
    {
        if (initialized && !disposed)
            _ = InvokeAsync(async () => { await LoadAsync(); StateHasChanged(); });
    }

    public void Dispose()
    {
        disposed = true;
        Context.Changed -= ContextChanged;
        pending?.Cancel();
        pending?.Dispose();
        lifetime.Cancel();
        lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
