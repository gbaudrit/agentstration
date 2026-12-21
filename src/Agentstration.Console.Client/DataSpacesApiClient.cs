using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agentstration.Api.Contracts;
using Agentstration.DataSpaces;
using Agentstration.Resources;

namespace Agentstration.Web.Console;

public interface IDataSpacesClient
{
    Task<PagedResponse<DataSpaceResource>> ListAsync(int skip, int take, CancellationToken ct);
    Task<ResourceSnapshot<DataSpaceResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct);
    Task<ResourceSnapshot<DataSpaceResource>> CreateAsync(CreateDataSpaceRequest request, CancellationToken ct);
    Task<ResourceSnapshot<DataSpaceResource>> AdoptAsync(ScopedResourceAddress address, AdoptDataSpaceModelRequest request, string etag, CancellationToken ct);
}

public sealed class DataSpacesApiClient(HttpClient httpClient) : IDataSpacesClient
{
    public Task<PagedResponse<DataSpaceResource>> ListAsync(int skip, int take, CancellationToken ct) =>
        ApiResponse.ReadAsync<PagedResponse<DataSpaceResource>>(httpClient, $"api/data-spaces?skip={skip}&take={take}", ct);

    public Task<ResourceSnapshot<DataSpaceResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, Path(address), null, null, ct);

    public Task<ResourceSnapshot<DataSpaceResource>> CreateAsync(CreateDataSpaceRequest request, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "api/data-spaces", request, null, ct);

    public Task<ResourceSnapshot<DataSpaceResource>> AdoptAsync(ScopedResourceAddress address, AdoptDataSpaceModelRequest request,
        string etag, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, Path(address, "/adopt"), request, etag, ct);

    private async Task<ResourceSnapshot<DataSpaceResource>> SendAsync(
        HttpMethod method, string path, object? body, string? etag, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (etag is not null) request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(request, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return new(await response.Content.ReadFromJsonAsync<DataSpaceResource>(ct)
            ?? throw new InvalidOperationException("The DataSpace response was empty."),
            response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("The DataSpace ETag was absent."));
    }

    private static string Path(ScopedResourceAddress address, string suffix = "") =>
        $"api/data-spaces/{Uri.EscapeDataString(address.Name)}{suffix}?scopeRef={Uri.EscapeDataString(address.ScopeRef.Value)}&resourceNamespace={Uri.EscapeDataString(address.Namespace.Value)}";
}
