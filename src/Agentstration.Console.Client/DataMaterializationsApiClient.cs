using System.Net.Http.Json;
using Agentstration.Api.Contracts;
using Agentstration.DataSpaces;
using Agentstration.Resources;

namespace Agentstration.Web.Console;

public interface IDataMaterializationsClient
{
    Task<PagedResponse<DataMaterializationResource>> ListAsync(int skip, int take, CancellationToken ct);
    Task<ResourceSnapshot<DataMaterializationResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct);
    Task<DataMaterializationPreview> PreviewAsync(DataMaterializationPreviewRequest request, CancellationToken ct);
    Task<DataMaterializationSamplePreview> PreviewSampleAsync(PreviewDataMaterializationSampleRequest request, CancellationToken ct);
    Task<DataMaterializationReference> PublishAsync(PublishDataMaterializationRequest request, CancellationToken ct);
    Task<StructuredIngestionDesign> ConfirmAsync(ConfirmDataMaterializationRequest request, CancellationToken ct);
    Task<StructuredIngestionDesign> BindAsync(BindDataMaterializationRequest request, CancellationToken ct);
}

public sealed class DataMaterializationsApiClient(HttpClient httpClient) : IDataMaterializationsClient
{
    private const string BasePath = "api/data-materializations";

    public Task<PagedResponse<DataMaterializationResource>> ListAsync(int skip, int take, CancellationToken ct) =>
        ApiResponse.ReadAsync<PagedResponse<DataMaterializationResource>>(httpClient, $"{BasePath}?skip={skip}&take={take}", ct);

    public async Task<ResourceSnapshot<DataMaterializationResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct)
    {
        var path = $"{BasePath}/{Uri.EscapeDataString(address.Name)}?scopeRef={Uri.EscapeDataString(address.ScopeRef.Value)}&resourceNamespace={Uri.EscapeDataString(address.Namespace.Value)}";
        using var response = await httpClient.GetAsync(path, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return new(await ReadAsync<DataMaterializationResource>(response, ct),
            response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("The materialization ETag was absent."));
    }

    public Task<DataMaterializationPreview> PreviewAsync(DataMaterializationPreviewRequest request, CancellationToken ct) =>
        PostAsync<DataMaterializationPreview>("preview", request, ct);

    public Task<DataMaterializationSamplePreview> PreviewSampleAsync(PreviewDataMaterializationSampleRequest request, CancellationToken ct) =>
        PostAsync<DataMaterializationSamplePreview>("preview-sample", request, ct);

    public Task<DataMaterializationReference> PublishAsync(PublishDataMaterializationRequest request, CancellationToken ct) =>
        PostAsync<DataMaterializationReference>("publish", request, ct);

    public Task<StructuredIngestionDesign> ConfirmAsync(ConfirmDataMaterializationRequest request, CancellationToken ct) =>
        PostAsync<StructuredIngestionDesign>("confirm", request, ct);

    public Task<StructuredIngestionDesign> BindAsync(BindDataMaterializationRequest request, CancellationToken ct) =>
        PostAsync<StructuredIngestionDesign>("bind", request, ct);

    private async Task<T> PostAsync<T>(string action, object request, CancellationToken ct)
    {
        using var response = await httpClient.PostAsJsonAsync($"{BasePath}/{action}", request, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await ReadAsync<T>(response, ct);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct) =>
        await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new InvalidOperationException("The materialization response was empty.");
}
