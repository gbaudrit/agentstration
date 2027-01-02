using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Console;

public interface IResourceLifecycleClient
{
    Task<ResourceLifecycleSnapshot> GetAsync(Guid uid, string? version, CancellationToken cancellationToken);
    Task<ResourceLifecyclePage> GetPageAsync(ResourceScopeRef scope, int offset, int limit, CancellationToken cancellationToken);
    Task<ResourceLifecycleSnapshot> ChangeAsync(ResourceLifecycleChange change, string? etag, CancellationToken cancellationToken);
}

public sealed class ResourceLifecycleApiClient(HttpClient httpClient) : IResourceLifecycleClient
{
    private const string Path = "api/management/resource-lifecycle";

    public Task<ResourceLifecycleSnapshot> GetAsync(Guid uid, string? version, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ResourceLifecycleSnapshot>(httpClient, $"{Path}/{uid:D}{(version is null ? "" : "?version=" + Uri.EscapeDataString(version))}", cancellationToken);

    public Task<ResourceLifecyclePage> GetPageAsync(ResourceScopeRef scope, int offset, int limit, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ResourceLifecyclePage>(httpClient,
            string.Create(CultureInfo.InvariantCulture, $"{Path}?scopeRef={Uri.EscapeDataString(scope.Value)}&offset={offset}&limit={limit}"), cancellationToken);

    public async Task<ResourceLifecycleSnapshot> ChangeAsync(ResourceLifecycleChange change, string? etag, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{Path}/{change.Target.Uid:D}") { Content = JsonContent.Create(change) };
        if (etag is not null) request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<ResourceLifecycleSnapshot>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty lifecycle response.", Guid.NewGuid().ToString("N"));
    }
}
