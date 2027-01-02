using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agentstration.Api.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Web.Console;

public interface IStoresClient
{
    Task<PagedResponse<StoreResource>> ListAsync(int skip, int take, CancellationToken ct);
    Task<PagedResponse<StoreResource>> ListSelectableModelsAsync(int skip, int take, CancellationToken ct);
    Task<ResourceSnapshot<StoreResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct);
    Task<ResourceSnapshot<StoreResource>> CreateAsync(CreateStoreRequest request, CancellationToken ct);
    Task<IReadOnlyList<StoreProfileTypeOption>> ListCompatibleTypesAsync(StorageRevisionReference storage, ResourceScopeRef scope, CancellationToken ct);
    Task<PagedResponse<StoreProfileDefinitionResource>> ListProfilesAsync(int skip, int take, CancellationToken ct);
    Task<StoreProfileVersionResource> GetProfileVersionAsync(ScopedResourceAddress profile, string version, CancellationToken ct);
    Task<StoreBindingPreview> PreviewBindingAsync(ManualStoreBindingRequest request, CancellationToken ct);
    Task<StoreResource> ApplyBindingAsync(ManualStoreBindingRequest request, CancellationToken ct);
    Task<StoreRetirementPreview> GetRetirementAsync(ScopedResourceAddress address, CancellationToken ct);
    Task<ResourceSnapshot<StoreResource>> RetireAsync(ScopedResourceAddress address, string etag, CancellationToken ct);
    Task<StoreProducerInventory> GetProducersAsync(ScopedResourceAddress address, CancellationToken ct);
    Task<StoreProducerCandidate[]> GetProducerCandidatesAsync(ScopedResourceAddress address, CancellationToken ct);
    Task<ResourceSnapshot<StoreResource>> SaveProducerAsync(ScopedResourceAddress address, Guid id, StoreProducerBindingInput input, string etag, CancellationToken ct);
    Task<StoreProducerStatus> RefreshProducerAsync(ScopedResourceAddress address, Guid id, CancellationToken ct);
    Task<StoreModelAdoptionPreview> PreviewAdoptionAsync(ScopedResourceAddress address, AdoptStoreModelRequest request, string etag, CancellationToken ct);
    Task<ResourceSnapshot<StoreResource>> AdoptAsync(ScopedResourceAddress address, AdoptStoreModelRequest request, string etag, CancellationToken ct);
}

public sealed class StoresApiClient(HttpClient httpClient) : IStoresClient
{
    public Task<PagedResponse<StoreResource>> ListAsync(int skip, int take, CancellationToken ct) =>
        ApiResponse.ReadAsync<PagedResponse<StoreResource>>(httpClient, $"api/stores?skip={skip}&take={take}", ct);

    public Task<PagedResponse<StoreResource>> ListSelectableModelsAsync(int skip, int take, CancellationToken ct) =>
        ApiResponse.ReadAsync<PagedResponse<StoreResource>>(httpClient, $"api/stores?skip={skip}&take={take}&selectable=true", ct);

    public Task<ResourceSnapshot<StoreResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, Path(address), null, null, ct);

    public Task<ResourceSnapshot<StoreResource>> CreateAsync(CreateStoreRequest request, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "api/stores", request, null, ct);

    public async Task<IReadOnlyList<StoreProfileTypeOption>> ListCompatibleTypesAsync(StorageRevisionReference storage,
        ResourceScopeRef scope, CancellationToken ct)
    {
        using var response = await httpClient.PostAsJsonAsync($"api/store-profiles/compatible-types?scopeRef={Uri.EscapeDataString(scope.Value)}", storage, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<StoreProfileTypeOption[]>(ct)
            ?? throw new InvalidOperationException("The compatible Store type response was empty.");
    }

    public Task<PagedResponse<StoreProfileDefinitionResource>> ListProfilesAsync(int skip, int take, CancellationToken ct) =>
        ApiResponse.ReadAsync<PagedResponse<StoreProfileDefinitionResource>>(httpClient, $"api/store-profiles?skip={skip}&take={take}", ct);

    public Task<StoreProfileVersionResource> GetProfileVersionAsync(ScopedResourceAddress profile, string version, CancellationToken ct) =>
        ApiResponse.ReadAsync<StoreProfileVersionResource>(httpClient,
            $"api/store-profiles/{Uri.EscapeDataString(profile.Name)}/versions/{Uri.EscapeDataString(version)}?scopeRef={Uri.EscapeDataString(profile.ScopeRef.Value)}&resourceNamespace={Uri.EscapeDataString(profile.Namespace.Value)}", ct);

    public Task<StoreBindingPreview> PreviewBindingAsync(ManualStoreBindingRequest request, CancellationToken ct) =>
        PostBindingAsync<StoreBindingPreview>("api/stores/bindings/preview", request, ct);

    public Task<StoreResource> ApplyBindingAsync(ManualStoreBindingRequest request, CancellationToken ct) =>
        PostBindingAsync<StoreResource>("api/stores/bindings", request, ct);

    public Task<StoreRetirementPreview> GetRetirementAsync(ScopedResourceAddress address, CancellationToken ct) =>
        ApiResponse.ReadAsync<StoreRetirementPreview>(httpClient, Path(address, "/retirement"), ct);

    public Task<ResourceSnapshot<StoreResource>> RetireAsync(ScopedResourceAddress address, string etag, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, Path(address, "/retirement"), null, etag, ct);

    public Task<StoreProducerInventory> GetProducersAsync(ScopedResourceAddress address, CancellationToken ct) =>
        ApiResponse.ReadAsync<StoreProducerInventory>(httpClient, Path(address, "/producers"), ct);

    public Task<StoreProducerCandidate[]> GetProducerCandidatesAsync(ScopedResourceAddress address, CancellationToken ct) =>
        ApiResponse.ReadAsync<StoreProducerCandidate[]>(httpClient, Path(address, "/producer-candidates"), ct);

    public Task<ResourceSnapshot<StoreResource>> SaveProducerAsync(ScopedResourceAddress address, Guid id,
        StoreProducerBindingInput input, string etag, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, Path(address, $"/producers/{id:D}"), input, etag, ct);

    public async Task<StoreProducerStatus> RefreshProducerAsync(ScopedResourceAddress address, Guid id, CancellationToken ct)
    {
        using var response = await httpClient.PostAsync(Path(address, $"/producers/{id:D}/refresh"), null, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<StoreProducerStatus>(ct)
            ?? throw new InvalidOperationException("The Store producer refresh response was empty.");
    }

    private async Task<T> PostBindingAsync<T>(string path, ManualStoreBindingRequest request, CancellationToken ct)
    {
        using var response = await httpClient.PostAsJsonAsync(path, request, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new InvalidOperationException("The Store binding response was empty.");
    }

    public async Task<StoreModelAdoptionPreview> PreviewAdoptionAsync(ScopedResourceAddress address, AdoptStoreModelRequest request,
        string etag, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, Path(address, "/adopt/preview")) { Content = JsonContent.Create(request) };
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<StoreModelAdoptionPreview>(ct)
            ?? throw new InvalidOperationException("The Store model adoption preview was empty.");
    }

    public Task<ResourceSnapshot<StoreResource>> AdoptAsync(ScopedResourceAddress address, AdoptStoreModelRequest request,
        string etag, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, Path(address, "/adopt"), request, etag, ct);

    private async Task<ResourceSnapshot<StoreResource>> SendAsync(
        HttpMethod method, string path, object? body, string? etag, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (etag is not null) request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(request, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return new(await response.Content.ReadFromJsonAsync<StoreResource>(ct)
            ?? throw new InvalidOperationException("The Store response was empty."),
            response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("The Store ETag was absent."));
    }

    private static string Path(ScopedResourceAddress address, string suffix = "") =>
        $"api/stores/{Uri.EscapeDataString(address.Name)}{suffix}?scopeRef={Uri.EscapeDataString(address.ScopeRef.Value)}&resourceNamespace={Uri.EscapeDataString(address.Namespace.Value)}";
}
