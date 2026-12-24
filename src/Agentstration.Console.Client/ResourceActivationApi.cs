using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Web.Console;

internal static class ResourceActivationApi
{
    public static async Task<ResourceActivationResponse> GetAsync(HttpClient client, ResourceAccessIdentity resource, CancellationToken token)
    {
        using var response = await client.GetAsync(Path(resource.Uid), token);
        return await ReadAsync(response, resource, token);
    }

    public static async Task<ResourceActivationResponse> PutAsync(HttpClient client, ResourceAccessIdentity resource,
        bool enabled, string? etag, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Path(resource.Uid))
        { Content = JsonContent.Create(new ResourceActivationRequest(resource, enabled)) };
        if (etag is not null) request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await client.SendAsync(request, token);
        return await ReadAsync(response, resource, token);
    }

    private static async Task<ResourceActivationResponse> ReadAsync(HttpResponseMessage response, ResourceAccessIdentity resource, CancellationToken token)
    {
        await ApiResponse.EnsureSuccessAsync(response, token);
        var value = await response.Content.ReadFromJsonAsync<ResourceActivationResponse>(token);
        if (value is null || value.Resource.Uid != resource.Uid || value.Resource.OwnerScopeRef != resource.OwnerScopeRef
            || value.Resource.Namespace != resource.Namespace || value.Resource.Kind != resource.Kind)
            throw new InvalidOperationException("The operational activation response does not match the requested resource.");
        return value;
    }

    private static string Path(Guid uid) => $"api/resource-access-policies/{uid:D}/activation";
}
