using System.Net.Http.Json;
using Agentstration.Api.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.Web.Console;

public interface IKnowledgeSourcesClient
{
    IKnowledgeSourcesClient WithOwner(ResourceScopeRef? owner) => this;
    Task<IReadOnlyList<ProjectionResource>> GetAsync(CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<ProjectionResource>> GetAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<ProjectionResource>> GetAsync(ResourceScopeRef owner, ResourceNamespace ns, string name, CancellationToken ct = default) =>
        throw new NotSupportedException("This client does not support exact scoped Knowledge Source reads.");
    Task<ResourceSnapshot<ProjectionResource>> CreateAsync(CreateProjectionRequest request, CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<ProjectionResource>> UpdateAsync(ResourceNamespace @namespace, string name,
        PutKnowledgeSourceRequest request, string etag, CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<ProjectionResource>> SetEnabledAsync(ResourceNamespace @namespace, string name,
        bool enabled, string etag, CancellationToken cancellationToken = default);
    Task DeleteAsync(ResourceNamespace @namespace, string name, string etag, CancellationToken cancellationToken = default);
    Task<KnowledgeSourceReadiness> GetReadinessAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default);
    Task<KnowledgeSourceToolProposal?> GetToolProposalAsync(ResourceNamespace ns, string name, CancellationToken ct = default) => Task.FromResult<KnowledgeSourceToolProposal?>(null);
    Task<KnowledgeSourceToolExposureResource?> GetExposureAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<KnowledgeSourceToolExposureResource>> PublishExposureAsync(ResourceNamespace @namespace, string name,
        PublishKnowledgeSourceToolExposureRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KnowledgeProjectionResource>> GetProjectionsAsync(ResourceNamespace @namespace, string name,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<KnowledgeProjectionResource>>([]);
    Task<ResourceSnapshot<KnowledgeProjectionResource>> StartProjectionAsync(ResourceNamespace @namespace, string name,
        StartKnowledgeProjectionRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This client does not support Knowledge projections.");
    Task<IReadOnlyList<KnowledgeSnapshotView>> GetSnapshotsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default);
    Task<KnowledgeSnapshotView> SelectActiveSnapshotAsync(ResourceNamespace @namespace, string name, string snapshotName, CancellationToken cancellationToken = default);
    Task<KnowledgeRetrievalResult> SearchAsync(ResourceNamespace @namespace, string name, SearchKnowledgeRequest request, CancellationToken cancellationToken = default);
    Task<KnowledgeRetrievalResult> QueryAsync(ResourceNamespace @namespace, string name, QueryKnowledgeRequest request, CancellationToken cancellationToken = default);
    Task<KnowledgeRetrievalResult> ReadAsync(ResourceNamespace @namespace, string name, ReadKnowledgeRequest request, CancellationToken cancellationToken = default);
    Task<KnowledgeAccessResult> QueryDocumentsAsync(ResourceNamespace ns, string name, KnowledgeDocumentQueryRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    Task<StorageDocumentDescription> DescribeDocumentsAsync(ResourceNamespace ns, string name, string? snapshotId, CancellationToken ct = default) => throw new NotSupportedException();
    Task<KnowledgeAccessResult> ReadContentAsync(ResourceNamespace @namespace, string name, KnowledgeReadRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<KnowledgeAccessResult> SearchRegexAsync(ResourceNamespace @namespace, string name, KnowledgeRegexRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<KnowledgeAccessStatus> GetContentStatusAsync(ResourceNamespace @namespace, string name, KnowledgeStatusRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

}

public sealed class KnowledgeSourcesApiClient(HttpClient httpClient) : IKnowledgeSourcesClient
{
    private ResourceScopeRef? Owner { get; init; }
    public IKnowledgeSourcesClient WithOwner(ResourceScopeRef? owner) => new KnowledgeSourcesApiClient(httpClient) { Owner = owner };
    public async Task<IReadOnlyList<ProjectionResource>> GetAsync(CancellationToken cancellationToken = default)
    {
        const int pageSize = 100;
        var resources = new List<ProjectionResource>();
        for (var skip = 0; ; skip += pageSize)
        {
            var page = await ApiResponse.ReadAsync<PagedResponse<ProjectionResource>>(httpClient,
                $"api/projections?skip={skip}&take={pageSize}", cancellationToken);
            resources.AddRange(page.Value);
            if (page.NextLink is null) return resources;
        }
    }

    public async Task<ResourceSnapshot<ProjectionResource>> GetAsync(
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync(Path(@namespace, name), cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return new(
            (await response.Content.ReadFromJsonAsync<ProjectionResource>(cancellationToken))!,
            response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("Missing ETag."));
    }

    public Task<ResourceSnapshot<ProjectionResource>> GetAsync(ResourceScopeRef owner, ResourceNamespace ns, string name, CancellationToken ct = default) =>
        new KnowledgeSourcesApiClient(httpClient) { Owner = owner }.GetAsync(ns, name, ct);

    public Task<ResourceSnapshot<ProjectionResource>> CreateAsync(
        CreateProjectionRequest request,
        CancellationToken cancellationToken = default) => SendResourceAsync<ProjectionResource>(
            HttpMethod.Post, "api/projections", request, null, null, cancellationToken);

    public Task<ResourceSnapshot<ProjectionResource>> UpdateAsync(
        ResourceNamespace @namespace,
        string name,
        PutKnowledgeSourceRequest request,
        string etag,
        CancellationToken cancellationToken = default)
    {
        var path = Path(@namespace, name);
        if (request.RebindDependencies)
            path += (path.Contains('?') ? "&" : "?") + "rebindDependencies=true";
        return SendResourceAsync<ProjectionResource>(HttpMethod.Put, path, request.Properties, etag, null, cancellationToken);
    }

    public Task<ResourceSnapshot<ProjectionResource>> SetEnabledAsync(
        ResourceNamespace @namespace,
        string name,
        bool enabled,
        string etag,
        CancellationToken cancellationToken = default) => SendResourceAsync<ProjectionResource>(
            HttpMethod.Put, ChildPath(@namespace, name, "enabled"), new SetKnowledgeSourceEnabledRequest(enabled), etag, null, cancellationToken);

    public async Task DeleteAsync(ResourceNamespace @namespace, string name, string etag, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, Path(@namespace, name));
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    public Task<KnowledgeSourceReadiness> GetReadinessAsync(ResourceNamespace @namespace, string name,
        CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<KnowledgeSourceReadiness>(httpClient, ChildPath(@namespace, name, "readiness"), cancellationToken);

    public async Task<KnowledgeSourceToolProposal?> GetToolProposalAsync(ResourceNamespace ns, string name, CancellationToken ct = default) =>
        await ApiResponse.ReadAsync<KnowledgeSourceToolProposal>(httpClient, ChildPath(ns, name, "tool-proposal"), ct);

    public async Task<KnowledgeSourceToolExposureResource?> GetExposureAsync(ResourceNamespace @namespace, string name,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync(ChildPath(@namespace, name, "tool-exposure"), cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound || response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
            return null;
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<KnowledgeSourceToolExposureResource>(cancellationToken);
    }

    public async Task<ResourceSnapshot<KnowledgeSourceToolExposureResource>> PublishExposureAsync(
        ResourceNamespace @namespace,
        string name,
        PublishKnowledgeSourceToolExposureRequest request,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync(ChildPath(@namespace, name, "tool-exposure"), request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return new(
            (await response.Content.ReadFromJsonAsync<KnowledgeSourceToolExposureResource>(cancellationToken))!,
            response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("Missing ETag."));
    }

    public Task<IReadOnlyList<KnowledgeProjectionResource>> GetProjectionsAsync(
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<KnowledgeProjectionResource>>(httpClient,
            ChildPath(@namespace, name, "runs"), cancellationToken);

    public Task<ResourceSnapshot<KnowledgeProjectionResource>> StartProjectionAsync(
        ResourceNamespace @namespace,
        string name,
        StartKnowledgeProjectionRequest request,
        CancellationToken cancellationToken = default) => SendResourceAsync<KnowledgeProjectionResource>(
            HttpMethod.Post, ChildPath(@namespace, name, "runs"), request, null, null, cancellationToken);

    public Task<IReadOnlyList<KnowledgeSnapshotView>> GetSnapshotsAsync(
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<KnowledgeSnapshotView>>(httpClient,
            ChildPath(@namespace, name, "snapshots"), cancellationToken);

    public async Task<KnowledgeSnapshotView> SelectActiveSnapshotAsync(
        ResourceNamespace @namespace,
        string name,
        string snapshotName,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PutAsJsonAsync(ChildPath(@namespace, name, "snapshots/active"),
            new SelectActiveKnowledgeSnapshotRequest(snapshotName), cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<KnowledgeSnapshotView>(cancellationToken))!;
    }

    public Task<KnowledgeRetrievalResult> SearchAsync(ResourceNamespace @namespace, string name,
        SearchKnowledgeRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<KnowledgeRetrievalResult>(ChildPath(@namespace, name, "search"), request, cancellationToken);

    public Task<KnowledgeRetrievalResult> QueryAsync(ResourceNamespace @namespace, string name,
        QueryKnowledgeRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<KnowledgeRetrievalResult>(ChildPath(@namespace, name, "query"), request, cancellationToken);

    public Task<KnowledgeRetrievalResult> ReadAsync(ResourceNamespace @namespace, string name,
        ReadKnowledgeRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<KnowledgeRetrievalResult>(ChildPath(@namespace, name, "read"), request, cancellationToken);

    public Task<KnowledgeAccessResult> QueryDocumentsAsync(ResourceNamespace ns, string name, KnowledgeDocumentQueryRequest request, CancellationToken ct = default) =>
        PostAsync<KnowledgeAccessResult>(ChildPath(ns, name, "content/query-documents"), request, ct);
    public Task<StorageDocumentDescription> DescribeDocumentsAsync(ResourceNamespace ns, string name, string? snapshotId, CancellationToken ct = default) =>
        ApiResponse.ReadAsync<StorageDocumentDescription>(httpClient, ChildPath(ns, name, "content/document-capabilities")
            + (snapshotId is null ? "" : ((ns.IsDefault && Owner is null ? "?" : "&") + "snapshotId=" + Uri.EscapeDataString(snapshotId))), ct);

    public Task<KnowledgeAccessResult> ReadContentAsync(ResourceNamespace @namespace, string name, KnowledgeReadRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<KnowledgeAccessResult>(ChildPath(@namespace, name, "content/read"), request, cancellationToken);

    public Task<KnowledgeAccessResult> SearchRegexAsync(ResourceNamespace @namespace, string name, KnowledgeRegexRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<KnowledgeAccessResult>(ChildPath(@namespace, name, "content/search-regex"), request, cancellationToken);

    public Task<KnowledgeAccessStatus> GetContentStatusAsync(ResourceNamespace @namespace, string name, KnowledgeStatusRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<KnowledgeAccessStatus>(ChildPath(@namespace, name, "content/status"), request, cancellationToken);

    private async Task<ResourceSnapshot<T>> SendResourceAsync<T>(HttpMethod method, string path, object? body,
        string? etag, string? idempotencyKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (!string.IsNullOrWhiteSpace(etag)) request.Headers.TryAddWithoutValidation("If-Match", etag);
        if (!string.IsNullOrWhiteSpace(idempotencyKey)) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return new((await response.Content.ReadFromJsonAsync<T>(cancellationToken))!,
            response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("Missing ETag."));
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(path, body, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<T>(cancellationToken))!;
    }

    private string Qualify(string path) => Owner is null ? path : $"{path}{(path.Contains('?') ? "&" : "?")}scopeRef={Uri.EscapeDataString(Owner.Value.Value)}";
    private string Path(ResourceNamespace @namespace, string name)
    {
        var path = $"api/projections/{Uri.EscapeDataString(name)}";
        return Qualify(@namespace.IsDefault ? path : $"{path}?namespace={Uri.EscapeDataString(@namespace.Value)}");
    }

    private string ChildPath(ResourceNamespace @namespace, string name, string child)
    {
        var path = $"api/projections/{Uri.EscapeDataString(name)}/{child}";
        return Qualify(@namespace.IsDefault ? path : $"{path}?namespace={Uri.EscapeDataString(@namespace.Value)}");
    }

}
