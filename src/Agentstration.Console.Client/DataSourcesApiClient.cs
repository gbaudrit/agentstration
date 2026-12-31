using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Console;

public interface IDataSourcesClient
{
    Task<JsonElement> GetQueryRecordSchemaAsync(DataSourceResource source, ResourceScopeRef scope, CancellationToken ct = default) => throw new NotSupportedException();
    Task<DataSourceDocumentDescription> GetQueryAuthoringAsync(DataSourceResource source, ResourceScopeRef scope, string? acquisitionId, CancellationToken ct = default) => throw new NotSupportedException();
    Task<DataSourceQueryPreview> PreviewQueryAsync(DataSourceQueryPreviewRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    Task EnsureDefaultQueryAsync(DataSourceResource source, ResourceScopeRef scope, CancellationToken ct = default) => Task.CompletedTask;
    Task<DataSourceQueryExposure> GetQueryExposureAsync(DataSourceQueryResource value, CancellationToken ct = default) => Task.FromResult(new DataSourceQueryExposure(false, null, null));
    Task<DataSourceQueryExposure> SetQueryExposureAsync(DataSourceQueryResource value, bool enabled, CancellationToken ct = default) => throw new NotSupportedException();
    Task<DataSourceQueryExposure> SetQueryExposureAsync(DataSourceQueryResource value, bool enabled, bool updateTool, CancellationToken ct = default) =>
        SetQueryExposureAsync(value, enabled, ct);
    Task<DataSourceQueryVersionResource> PublishQueryAsync(DataSourceQueryResource value, string version, string etag, bool updateTool, CancellationToken ct = default) =>
        PublishQueryAsync(value, version, etag, ct);
    Task<IReadOnlyList<DataSourceQueryResource>> GetQueriesAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct = default) => throw new NotSupportedException();
    Task<ResourceSnapshot<DataSourceQueryResource>> GetQueryAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct = default) => throw new NotSupportedException();
    Task<ResourceSnapshot<DataSourceQueryResource>> SaveQueryAsync(DataSourceQueryResource value, string? etag = null, CancellationToken ct = default) => throw new NotSupportedException();
    Task<IReadOnlyList<DataSourceQueryVersionResource>> GetQueryVersionsAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct = default) => throw new NotSupportedException();
    Task<IReadOnlyList<DataSourceQueryVersionResource>> GetSelectableQueryVersionsAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct = default) =>
        GetQueryVersionsAsync(scope, ns, name, ct);
    Task<DataSourceQueryVersionResource> PublishQueryAsync(DataSourceQueryResource value, string version, string etag, CancellationToken ct = default) => throw new NotSupportedException();
    Task<DataSourceQueryExecutionResult> ExecuteQueryAsync(DataSourceQueryResource value, string? version, DataSourceQueryExecutionRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    Task<JsonElement> ListSnapshotsAsync(DataSourceQueryResource value, string version, DataSourceSnapshotSearch search, CancellationToken ct = default) => throw new NotSupportedException();
    Task<ResourceReference> PublishQueryToolAsync(DataSourceQueryResource value, PublishDataSourceQueryToolRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    Task<IReadOnlyList<DataSourceQueryToolPublication>> GetQueryToolsAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct = default) => throw new NotSupportedException();
    Task<ResourceReference?> GetQueryToolSetAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct = default) => throw new NotSupportedException();
    Task<ResourceReference?> SynchronizeQueryToolSetAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct = default) => throw new NotSupportedException();
    Task<DataSourceDocumentDescription> DescribeAcquisitionDocumentsAsync(ResourceNamespace ns, string id, CancellationToken ct = default) => throw new NotSupportedException();
    Task<DataSourceDocumentQueryResult> QueryAcquisitionDocumentsAsync(ResourceNamespace ns, string id, DataSourceDocumentQueryRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    Task<ResourceReference> PublishAcquisitionDocumentToolAsync(ResourceNamespace ns, string id, PublishDataSourceDocumentToolRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    Task<Agentstration.Storage.Contracts.StorageObjectContent> ReadContentAsync(ResourceNamespace ns, string acquisitionId,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<IReadOnlyList<DataSourceResource>> GetAsync(CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<DataSourceResource>> GetAsync(ResourceNamespace ns, string name, ResourceScopeRef scope,
        CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<DataSourceResource>> CreateAsync(CreateDataSourceRequest request,
        CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<DataSourceResource>> UpdateAsync(ResourceNamespace ns, string name, ResourceScopeRef scope,
        PutDataSourceRequest request, string etag, CancellationToken cancellationToken = default);
    Task DeleteAsync(ResourceNamespace ns, string name, ResourceScopeRef scope, string etag,
        CancellationToken cancellationToken = default);
    Task<DataSourceReadiness> GetReadinessAsync(ResourceNamespace ns, string name, ResourceScopeRef scope,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DataSourceAcquisitionResource>> GetAcquisitionsAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope,
        CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<DataSourceAcquisitionResource>> StartAcquisitionAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope, StartDataSourceAcquisitionRequest request,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DataSourceDiscoveryResource>> GetDiscoveriesAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<ResourceSnapshot<DataSourceDiscoveryResource>> StartDiscoveryAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope, StartDataSourceDiscoveryRequest request,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<IReadOnlyList<DataSourceAcquisitionTargetView>> GetAcquisitionTargetsAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DataSourceAcquisitionTargetView>>([]);
    Task<IReadOnlyList<DataSourceAcquisitionTargetView>> GetSelectableAcquisitionTargetsAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope, CancellationToken cancellationToken = default) =>
        GetAcquisitionTargetsAsync(ns, name, sourceScope, cancellationToken);
    Task<ResourceSnapshot<DataSourceAcquisitionTargetResource>> PromoteTargetAsync(ResourceNamespace ns,
        string discoveryId, PromoteDataSourceAcquisitionTargetRequest request,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<ResourceSnapshot<DataSourceAcquisitionTargetResource>> ReconcileTargetAsync(ResourceNamespace ns,
        string name, ReconcileDataSourceAcquisitionTargetRequest request, string etag,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

public interface IDataSourceProfilesClient
{
    Task<IReadOnlyList<DataSourceProfileResource>> GetAsync(CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<DataSourceProfileResource>> GetAsync(ResourceNamespace ns, string name, ResourceScopeRef scope,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DataSourceProfileRevisionResource>> GetRevisionsAsync(ResourceNamespace ns, string name,
        ResourceScopeRef scope, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DataSourceProfileRevisionResource>> GetSelectableRevisionsAsync(ResourceNamespace ns, string name,
        ResourceScopeRef scope, CancellationToken cancellationToken = default) =>
        GetRevisionsAsync(ns, name, scope, cancellationToken);
    Task<ResourceSnapshot<DataSourceProfileResource>> CreateAsync(CreateDataSourceProfileRequest request,
        CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<DataSourceProfileResource>> UpdateAsync(ResourceNamespace ns, string name, ResourceScopeRef scope,
        PutDataSourceProfileRequest request, string etag, CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<DataSourceProfileRevisionResource>> PublishAsync(ResourceNamespace ns, string name,
        ResourceScopeRef scope, PublishDataSourceProfileRequest request, CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<DataSourceProfileResource>> ActivateAsync(ResourceNamespace ns, string name,
        ResourceScopeRef scope, ActivateDataSourceProfileRequest request, string etag,
        CancellationToken cancellationToken = default);
    Task DeleteAsync(ResourceNamespace ns, string name, ResourceScopeRef scope, string etag,
        CancellationToken cancellationToken = default);
}

public sealed class DataSourcesApiClient(HttpClient httpClient) : IDataSourcesClient
{
    public Task<JsonElement> GetQueryRecordSchemaAsync(DataSourceResource source, ResourceScopeRef scope, CancellationToken ct = default) =>
        ApiResponse.ReadAsync<JsonElement>(httpClient, "api/datasourcequeries/record-schema?" + SourceQuery(source, scope), ct);

    public Task<DataSourceDocumentDescription> GetQueryAuthoringAsync(DataSourceResource source, ResourceScopeRef scope, string? acquisitionId, CancellationToken ct = default) =>
        ApiResponse.ReadAsync<DataSourceDocumentDescription>(httpClient, "api/datasourcequeries/authoring?" + SourceQuery(source, scope)
            + (acquisitionId is null ? "" : $"&acquisitionId={Uri.EscapeDataString(acquisitionId)}"), ct);

    private static string SourceQuery(DataSourceResource source, ResourceScopeRef scope) =>
        $"sourceName={Uri.EscapeDataString(source.Name)}&sourceScope={Uri.EscapeDataString(source.ScopeRef!.Value.Value)}&sourceNamespace={Uri.EscapeDataString(source.Namespace.Value)}&sourceUid={source.Uid}&scopeRef={Uri.EscapeDataString(scope.Value)}";

    public Task<DataSourceQueryPreview> PreviewQueryAsync(DataSourceQueryPreviewRequest request, CancellationToken ct = default) =>
        DocumentPostAsync<DataSourceQueryPreview>("api/datasourcequeries/preview", request, ct);

    public async Task EnsureDefaultQueryAsync(DataSourceResource source, ResourceScopeRef scope, CancellationToken ct = default)
    {
        using var response = await httpClient.PostAsJsonAsync($"api/datasourcequeries/default?scopeRef={Uri.EscapeDataString(scope.Value)}",
            new EnsureDataSourceDefaultQueryRequest(new(source.Name, source.ScopeRef, source.Namespace), source.Uid), ct);
        if (response.StatusCode != System.Net.HttpStatusCode.NoContent)
            await ApiResponse.EnsureSuccessAsync(response, ct);
    }

    public Task<DataSourceQueryExposure> GetQueryExposureAsync(DataSourceQueryResource value, CancellationToken ct = default) =>
        ApiResponse.ReadAsync<DataSourceQueryExposure>(httpClient, QueryPath(value.ScopeRef!.Value, value.Namespace, value.Name, "exposure"), ct);

    public Task<DataSourceQueryExposure> SetQueryExposureAsync(DataSourceQueryResource value, bool enabled, CancellationToken ct = default) =>
        SetQueryExposureAsync(value, enabled, false, ct);

    public async Task<DataSourceQueryExposure> SetQueryExposureAsync(DataSourceQueryResource value, bool enabled, bool updateTool, CancellationToken ct = default)
    {
        using var response = await httpClient.PutAsJsonAsync(QueryPath(value.ScopeRef!.Value, value.Namespace, value.Name, "exposure"),
            new DataSourceQueryExposureRequest(enabled, updateTool), ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<DataSourceQueryExposure>(ct))!;
    }

    public async Task<DataSourceQueryVersionResource> PublishQueryAsync(DataSourceQueryResource value, string version, string etag,
        bool updateTool, CancellationToken ct = default) =>
        (await SendAsync<DataSourceQueryVersionResource>(HttpMethod.Post, QueryPath(value.ScopeRef!.Value, value.Namespace, value.Name, "versions"),
            new PublishDataSourceQueryRequest(version, updateTool), etag, ct)).Value;

    public Task<IReadOnlyList<DataSourceQueryResource>> GetQueriesAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceQueryResource>>(httpClient, $"api/datasourcequeries?scopeRef={Uri.EscapeDataString(scope.Value)}&sourceUid={sourceUid}", ct);
    public Task<ResourceSnapshot<DataSourceQueryResource>> GetQueryAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct = default) =>
        GetResourceAsync<DataSourceQueryResource>(QueryPath(scope, ns, name), ct);
    public Task<ResourceSnapshot<DataSourceQueryResource>> SaveQueryAsync(DataSourceQueryResource value, string? etag = null, CancellationToken ct = default) =>
        SendAsync<DataSourceQueryResource>(etag is null ? HttpMethod.Post : HttpMethod.Put, etag is null ? "api/datasourcequeries" : QueryPath(value.ScopeRef!.Value, value.Namespace, value.Name),
            etag is null ? value : value.Definition, etag, ct);
    public Task<IReadOnlyList<DataSourceQueryVersionResource>> GetQueryVersionsAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceQueryVersionResource>>(httpClient, QueryPath(scope, ns, name, "versions"), ct);
    public Task<IReadOnlyList<DataSourceQueryVersionResource>> GetSelectableQueryVersionsAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceQueryVersionResource>>(httpClient, QueryPath(scope, ns, name, "versions") + "&selectable=true", ct);
    public async Task<DataSourceQueryVersionResource> PublishQueryAsync(DataSourceQueryResource value, string version, string etag, CancellationToken ct = default) =>
        (await SendAsync<DataSourceQueryVersionResource>(HttpMethod.Post, QueryPath(value.ScopeRef!.Value, value.Namespace, value.Name, "versions"), new PublishDataSourceQueryRequest(version), etag, ct)).Value;
    public Task<DataSourceQueryExecutionResult> ExecuteQueryAsync(DataSourceQueryResource value, string? version, DataSourceQueryExecutionRequest request, CancellationToken ct = default) =>
        DocumentPostAsync<DataSourceQueryExecutionResult>(QueryPath(value.ScopeRef!.Value, value.Namespace, value.Name, "execute") + (version is null ? "" : "&version=" + Uri.EscapeDataString(version)), request, ct);
    public Task<JsonElement> ListSnapshotsAsync(DataSourceQueryResource value, string version, DataSourceSnapshotSearch search, CancellationToken ct = default) =>
        DocumentPostAsync<JsonElement>(QueryPath(value.ScopeRef!.Value, value.Namespace, value.Name, "snapshots") + "&version=" + Uri.EscapeDataString(version), search, ct);
    public Task<ResourceReference> PublishQueryToolAsync(DataSourceQueryResource value, PublishDataSourceQueryToolRequest request, CancellationToken ct = default) =>
        DocumentPostAsync<ResourceReference>(QueryPath(value.ScopeRef!.Value, value.Namespace, value.Name, "tools"), request, ct);
    public Task<IReadOnlyList<DataSourceQueryToolPublication>> GetQueryToolsAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceQueryToolPublication>>(httpClient, $"api/datasourcequeries/tools?scopeRef={Uri.EscapeDataString(scope.Value)}&sourceUid={sourceUid}", ct);
    public Task<ResourceReference?> GetQueryToolSetAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct = default) =>
        QueryToolSetAsync(HttpMethod.Get, scope, sourceUid, ct);
    public Task<ResourceReference?> SynchronizeQueryToolSetAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct = default) =>
        QueryToolSetAsync(HttpMethod.Put, scope, sourceUid, ct);
    private async Task<ResourceReference?> QueryToolSetAsync(HttpMethod method, ResourceScopeRef scope, Guid sourceUid, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, $"api/datasourcequeries/tools/set?scopeRef={Uri.EscapeDataString(scope.Value)}&sourceUid={sourceUid}");
        using var response = await httpClient.SendAsync(request, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return response.StatusCode == HttpStatusCode.NoContent ? null : await response.Content.ReadFromJsonAsync<ResourceReference>(ct);
    }
    private static string QueryPath(ResourceScopeRef scope, ResourceNamespace ns, string name, string? action = null) =>
        $"api/datasourcequeries/{Uri.EscapeDataString(name)}{(action is null ? "" : "/" + action)}?scopeRef={Uri.EscapeDataString(scope.Value)}&namespace={Uri.EscapeDataString(ns.Value)}";
    public Task<DataSourceDocumentDescription> DescribeAcquisitionDocumentsAsync(ResourceNamespace ns, string id, CancellationToken ct = default) =>
        ApiResponse.ReadAsync<DataSourceDocumentDescription>(httpClient, AcquisitionDocumentPath(ns, id, "capabilities"), ct);
    public Task<DataSourceDocumentQueryResult> QueryAcquisitionDocumentsAsync(ResourceNamespace ns, string id, DataSourceDocumentQueryRequest request, CancellationToken ct = default) =>
        DocumentPostAsync<DataSourceDocumentQueryResult>(AcquisitionDocumentPath(ns, id, "query"), request, ct);
    public Task<ResourceReference> PublishAcquisitionDocumentToolAsync(ResourceNamespace ns, string id, PublishDataSourceDocumentToolRequest request, CancellationToken ct = default) =>
        DocumentPostAsync<ResourceReference>(AcquisitionDocumentPath(ns, id, "tools"), request, ct);
    private static string AcquisitionDocumentPath(ResourceNamespace ns, string id, string action) =>
        $"api/datasourceacquisitions/{Uri.EscapeDataString(id)}/documents/{action}?namespace={Uri.EscapeDataString(ns.Value)}";
    private async Task<T> DocumentPostAsync<T>(string path, object request, CancellationToken ct)
    {
        using var response = await httpClient.PostAsJsonAsync(path, request, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new AgentstrationApiException("Missing document response.", Guid.NewGuid().ToString("N"));
    }
    public Task<Agentstration.Storage.Contracts.StorageObjectContent> ReadContentAsync(ResourceNamespace ns, string acquisitionId,
        CancellationToken cancellationToken = default) => ApiResponse.ReadAsync<Agentstration.Storage.Contracts.StorageObjectContent>(httpClient,
            $"api/datasourceacquisitions/{Uri.EscapeDataString(acquisitionId)}/content?namespace={Uri.EscapeDataString(ns.Value)}", cancellationToken);
    public Task<IReadOnlyList<DataSourceResource>> GetAsync(CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceResource>>(httpClient, "api/datasources", cancellationToken);
    public Task<ResourceSnapshot<DataSourceResource>> GetAsync(ResourceNamespace ns, string name, ResourceScopeRef scope,
        CancellationToken cancellationToken = default) => GetResourceAsync<DataSourceResource>(Path(ns, name, scope), cancellationToken);
    public Task<ResourceSnapshot<DataSourceResource>> CreateAsync(CreateDataSourceRequest request,
        CancellationToken cancellationToken = default) => SendAsync<DataSourceResource>(HttpMethod.Post,
            "api/datasources", request, null, cancellationToken);
    public Task<ResourceSnapshot<DataSourceResource>> UpdateAsync(ResourceNamespace ns, string name, ResourceScopeRef scope,
        PutDataSourceRequest request, string etag, CancellationToken cancellationToken = default) =>
        SendAsync<DataSourceResource>(HttpMethod.Put, Path(ns, name, scope), request, etag, cancellationToken);
    public async Task DeleteAsync(ResourceNamespace ns, string name, ResourceScopeRef scope, string etag,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, Path(ns, name, scope));
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }
    public Task<DataSourceReadiness> GetReadinessAsync(ResourceNamespace ns, string name, ResourceScopeRef scope,
        CancellationToken cancellationToken = default) => ApiResponse.ReadAsync<DataSourceReadiness>(httpClient,
            ChildPath(ns, name, scope, "readiness"), cancellationToken);
    public Task<IReadOnlyList<DataSourceAcquisitionResource>> GetAcquisitionsAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope,
        CancellationToken cancellationToken = default) => ApiResponse.ReadAsync<IReadOnlyList<DataSourceAcquisitionResource>>(
            httpClient, ChildPath(ns, name, sourceScope, "acquisitions"), cancellationToken);
    public Task<ResourceSnapshot<DataSourceAcquisitionResource>> StartAcquisitionAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope, StartDataSourceAcquisitionRequest request,
        CancellationToken cancellationToken = default) => SendAsync<DataSourceAcquisitionResource>(HttpMethod.Post,
            ChildPath(ns, name, sourceScope, "acquisitions"), request, null, cancellationToken);
    public Task<IReadOnlyList<DataSourceDiscoveryResource>> GetDiscoveriesAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope, CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceDiscoveryResource>>(httpClient,
            ChildPath(ns, name, sourceScope, "discoveries"), cancellationToken);
    public Task<ResourceSnapshot<DataSourceDiscoveryResource>> StartDiscoveryAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope, StartDataSourceDiscoveryRequest request,
        CancellationToken cancellationToken = default) => SendAsync<DataSourceDiscoveryResource>(HttpMethod.Post,
            ChildPath(ns, name, sourceScope, "discoveries"), request, null, cancellationToken);
    public Task<IReadOnlyList<DataSourceAcquisitionTargetView>> GetAcquisitionTargetsAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope, CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceAcquisitionTargetView>>(httpClient,
            ChildPath(ns, name, sourceScope, "acquisition-targets"), cancellationToken);
    public Task<IReadOnlyList<DataSourceAcquisitionTargetView>> GetSelectableAcquisitionTargetsAsync(ResourceNamespace ns, string name,
        ResourceScopeRef sourceScope, CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceAcquisitionTargetView>>(httpClient,
            ChildPath(ns, name, sourceScope, "acquisition-targets") + "&selectable=true", cancellationToken);
    public Task<ResourceSnapshot<DataSourceAcquisitionTargetResource>> PromoteTargetAsync(ResourceNamespace ns,
        string discoveryId, PromoteDataSourceAcquisitionTargetRequest request,
        CancellationToken cancellationToken = default) => SendAsync<DataSourceAcquisitionTargetResource>(HttpMethod.Post,
            $"api/datasourcediscoveries/{Uri.EscapeDataString(discoveryId)}/targets?namespace={Uri.EscapeDataString(ns.Value)}",
            request, null, cancellationToken);

    public Task<ResourceSnapshot<DataSourceAcquisitionTargetResource>> ReconcileTargetAsync(ResourceNamespace ns,
        string name, ReconcileDataSourceAcquisitionTargetRequest request, string etag,
        CancellationToken cancellationToken = default) => SendAsync<DataSourceAcquisitionTargetResource>(HttpMethod.Post,
            $"api/datasourceacquisitiontargets/{Uri.EscapeDataString(name)}/reconcile?namespace={Uri.EscapeDataString(ns.Value)}",
            request, etag, cancellationToken);

    private async Task<ResourceSnapshot<T>> GetResourceAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(path, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await SnapshotAsync<T>(response, cancellationToken);
    }
    private async Task<ResourceSnapshot<T>> SendAsync<T>(HttpMethod method, string path, object body, string? etag,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        if (etag is not null) request.Headers.TryAddWithoutValidation("If-Match", etag);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await SnapshotAsync<T>(response, cancellationToken);
    }
    private static async Task<ResourceSnapshot<T>> SnapshotAsync<T>(HttpResponseMessage response, CancellationToken token) =>
        new((await response.Content.ReadFromJsonAsync<T>(token))!, response.Headers.ETag?.ToString()
            ?? throw new InvalidOperationException("Missing ETag."));
    private static string Path(ResourceNamespace ns, string name, ResourceScopeRef scope) =>
        $"api/datasources/{Uri.EscapeDataString(name)}?namespace={Uri.EscapeDataString(ns.Value)}&scopeRef={Uri.EscapeDataString(scope.Value)}";
    private static string ChildPath(ResourceNamespace ns, string name, ResourceScopeRef? scope, string child) =>
        $"api/datasources/{Uri.EscapeDataString(name)}/{child}?namespace={Uri.EscapeDataString(ns.Value)}"
        + (scope is null ? string.Empty : $"&scopeRef={Uri.EscapeDataString(scope.Value.Value)}");
}

public sealed class DataSourceProfilesApiClient(HttpClient httpClient) : IDataSourceProfilesClient
{
    public Task<IReadOnlyList<DataSourceProfileResource>> GetAsync(CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceProfileResource>>(httpClient, "api/datasourceprofiles", cancellationToken);
    public Task<ResourceSnapshot<DataSourceProfileResource>> GetAsync(ResourceNamespace ns, string name, ResourceScopeRef scope,
        CancellationToken cancellationToken = default) => GetResourceAsync<DataSourceProfileResource>(Path(ns, name, scope), cancellationToken);
    public Task<IReadOnlyList<DataSourceProfileRevisionResource>> GetRevisionsAsync(ResourceNamespace ns, string name,
        ResourceScopeRef scope, CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceProfileRevisionResource>>(httpClient,
            ChildPath(ns, name, scope, "revisions"), cancellationToken);
    public Task<IReadOnlyList<DataSourceProfileRevisionResource>> GetSelectableRevisionsAsync(ResourceNamespace ns, string name,
        ResourceScopeRef scope, CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<IReadOnlyList<DataSourceProfileRevisionResource>>(httpClient,
            ChildPath(ns, name, scope, "revisions") + "&selectable=true", cancellationToken);
    public Task<ResourceSnapshot<DataSourceProfileResource>> CreateAsync(CreateDataSourceProfileRequest request,
        CancellationToken cancellationToken = default) => SendAsync<DataSourceProfileResource>(HttpMethod.Post,
            "api/datasourceprofiles", request, null, cancellationToken);
    public Task<ResourceSnapshot<DataSourceProfileResource>> UpdateAsync(ResourceNamespace ns, string name, ResourceScopeRef scope,
        PutDataSourceProfileRequest request, string etag, CancellationToken cancellationToken = default) =>
        SendAsync<DataSourceProfileResource>(HttpMethod.Put, Path(ns, name, scope), request, etag, cancellationToken);
    public Task<ResourceSnapshot<DataSourceProfileRevisionResource>> PublishAsync(ResourceNamespace ns, string name,
        ResourceScopeRef scope, PublishDataSourceProfileRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<DataSourceProfileRevisionResource>(HttpMethod.Post, ChildPath(ns, name, scope, "revisions"),
            request, null, cancellationToken);
    public Task<ResourceSnapshot<DataSourceProfileResource>> ActivateAsync(ResourceNamespace ns, string name,
        ResourceScopeRef scope, ActivateDataSourceProfileRequest request, string etag,
        CancellationToken cancellationToken = default) => SendAsync<DataSourceProfileResource>(HttpMethod.Put,
            ChildPath(ns, name, scope, "active-revision"), request, etag, cancellationToken);
    public async Task DeleteAsync(ResourceNamespace ns, string name, ResourceScopeRef scope, string etag,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, Path(ns, name, scope));
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }
    private async Task<ResourceSnapshot<T>> GetResourceAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(path, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await SnapshotAsync<T>(response, cancellationToken);
    }
    private async Task<ResourceSnapshot<T>> SendAsync<T>(HttpMethod method, string path, object body, string? etag,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        if (etag is not null) request.Headers.TryAddWithoutValidation("If-Match", etag);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await SnapshotAsync<T>(response, cancellationToken);
    }
    private static async Task<ResourceSnapshot<T>> SnapshotAsync<T>(HttpResponseMessage response, CancellationToken token) =>
        new((await response.Content.ReadFromJsonAsync<T>(token))!, response.Headers.ETag?.ToString()
            ?? throw new InvalidOperationException("Missing ETag."));
    private static string Path(ResourceNamespace ns, string name, ResourceScopeRef scope) =>
        $"api/datasourceprofiles/{Uri.EscapeDataString(name)}?namespace={Uri.EscapeDataString(ns.Value)}&scopeRef={Uri.EscapeDataString(scope.Value)}";
    private static string ChildPath(ResourceNamespace ns, string name, ResourceScopeRef scope, string child) =>
        $"api/datasourceprofiles/{Uri.EscapeDataString(name)}/{child}?namespace={Uri.EscapeDataString(ns.Value)}&scopeRef={Uri.EscapeDataString(scope.Value)}";
}
