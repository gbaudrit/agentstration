using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agentstration.Agents;
using Agentstration.Agents.Contracts;
using Agentstration.Api.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Console;

public sealed class KnowledgeDefinitionsApiClient(HttpClient http)
{
    public Task<PagedResponse<KnowledgeResource>> ListAsync(int skip, int take, CancellationToken ct) =>
        ApiResponse.ReadAsync<PagedResponse<KnowledgeResource>>(http, $"api/knowledge?skip={skip}&take={take}", ct);

    public Task<ResourceSnapshot<KnowledgeResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct) =>
        SendAsync<KnowledgeResource>(HttpMethod.Get, Path(address), null, null, ct);

    public Task<ResourceSnapshot<KnowledgeResource>> SaveAsync(CreateKnowledgeRequest request, ScopedResourceAddress? address,
        string? etag, CancellationToken ct) => address is { } exact
        ? SendAsync<KnowledgeResource>(HttpMethod.Put, Path(exact), request.Definition, etag, ct)
        : SendAsync<KnowledgeResource>(HttpMethod.Post, "api/knowledge", request, null, ct);

    public Task<ResourceSnapshot<KnowledgeResource>> SetMajorStateAsync(ScopedResourceAddress address, int major,
        KnowledgeMajorState state, string etag, CancellationToken ct) =>
        SendAsync<KnowledgeResource>(HttpMethod.Put, Path(address, major: major), new SetKnowledgeMajorStateRequest(state), etag, ct);

    public Task<ResourceSnapshot<KnowledgeVersionResource>> PublishAsync(ScopedResourceAddress address, string version, string etag,
        CancellationToken ct) => SendAsync<KnowledgeVersionResource>(HttpMethod.Post, Path(address, version), null, etag, ct);

    public Task<PagedResponse<KnowledgeVersionResource>> ListVersionsAsync(ScopedResourceAddress address, int skip, int take,
        CancellationToken ct) => ApiResponse.ReadAsync<PagedResponse<KnowledgeVersionResource>>(http,
            $"api/knowledge/{Uri.EscapeDataString(address.Name)}/versions?scopeRef={Uri.EscapeDataString(address.ScopeRef.Value)}&resourceNamespace={Uri.EscapeDataString(address.Namespace.Value)}&skip={skip}&take={take}", ct);

    public Task<PagedResponse<KnowledgeVersionResource>> ListProjectionReleasesAsync(ProjectionResource projection,
        int skip, int take, CancellationToken ct) => ApiResponse.ReadAsync<PagedResponse<KnowledgeVersionResource>>(http,
            $"api/knowledge/projections/{Uri.EscapeDataString(projection.Name)}/releases?uid={projection.Uid:D}&scopeRef={Uri.EscapeDataString(projection.ScopeRef!.Value.Value)}&resourceNamespace={Uri.EscapeDataString(projection.Namespace.Value)}&skip={skip}&take={take}", ct);

    public Task<ResourceSnapshot<KnowledgeVersionResource>> ReadVersionAsync(ScopedResourceAddress address, string version, CancellationToken ct) =>
        SendAsync<KnowledgeVersionResource>(HttpMethod.Get, Path(address, version), null, null, ct);

    public Task<ResourceSnapshot<KnowledgeBindingResource>> GetBindingAsync(ScopedResourceAddress address, CancellationToken ct) =>
        SendAsync<KnowledgeBindingResource>(HttpMethod.Get, BindingPath(address), null, null, ct);

    public Task<PagedResponse<KnowledgeBindingResource>> ListBindingsAsync(int skip, int take, CancellationToken ct) =>
        ApiResponse.ReadAsync<PagedResponse<KnowledgeBindingResource>>(http, $"api/knowledge-bindings?skip={skip}&take={take}", ct);

    public async Task<AgentKnowledgePreview> PreviewAgentKnowledgeAsync(AgentResourceRequest draft, ResourceScopeRef scope, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync($"api/agents/knowledge-preview?scopeRef={Uri.EscapeDataString(scope.Value)}", draft, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<AgentKnowledgePreview>(ct)
            ?? throw new InvalidOperationException("The Agent Knowledge preview was empty.");
    }

    public Task<ResourceSnapshot<KnowledgeBindingResource>> SaveBindingAsync(CreateKnowledgeBindingRequest request,
        ScopedResourceAddress? address, string? etag, CancellationToken ct) => address is { } exact
        ? SendAsync<KnowledgeBindingResource>(HttpMethod.Put, BindingPath(exact), request.Definition, etag, ct)
        : SendAsync<KnowledgeBindingResource>(HttpMethod.Post, "api/knowledge-bindings", request, null, ct);

    public Task<KnowledgeBindingStatus> GetBindingStatusAsync(ScopedResourceAddress address, CancellationToken ct) =>
        ApiResponse.ReadAsync<KnowledgeBindingStatus>(http, BindingPath(address, "/readiness"), ct);

    public Task<KnowledgeToolOfferProposal> ReviewToolsAsync(ScopedResourceAddress address, CancellationToken ct) =>
        ApiResponse.ReadAsync<KnowledgeToolOfferProposal>(http, BindingPath(address, "/tool-offers/preview"), ct);

    public async Task<KnowledgeToolOfferPublication> PublishToolsAsync(ScopedResourceAddress address, KnowledgeToolOfferReview review,
        string etag, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BindingPath(address, "/tool-offers")) { Content = JsonContent.Create(review) };
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await http.SendAsync(request, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<KnowledgeToolOfferPublication>(ct)
            ?? throw new InvalidOperationException("The Tool offer publication was empty.");
    }

    private async Task<ResourceSnapshot<T>> SendAsync<T>(HttpMethod method, string path, object? body, string? etag, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (etag is not null) request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await http.SendAsync(request, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        var value = await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new InvalidOperationException("The Knowledge response was empty.");
        return new(value, response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("The Knowledge ETag was absent."));
    }

    private static string Path(ScopedResourceAddress address, string? version = null, int? major = null)
    {
        var suffix = major is not null ? $"/majors/{major}" : version is null ? "" : "/versions/" + Uri.EscapeDataString(version);
        return $"api/knowledge/{Uri.EscapeDataString(address.Name)}{suffix}?scopeRef={Uri.EscapeDataString(address.ScopeRef.Value)}&resourceNamespace={Uri.EscapeDataString(address.Namespace.Value)}";
    }

    private static string BindingPath(ScopedResourceAddress address, string suffix = "") =>
        $"api/knowledge-bindings/{Uri.EscapeDataString(address.Name)}{suffix}?scopeRef={Uri.EscapeDataString(address.ScopeRef.Value)}&resourceNamespace={Uri.EscapeDataString(address.Namespace.Value)}";
}
