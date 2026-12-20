using System.Net.Http.Json;
using Agentstration.Api.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Web.Console;

public interface IStructuredModelsClient
{
    Task<StructuredModelPreview> PreviewAsync(StructuredModelPreviewRequest request, CancellationToken cancellationToken);
    Task<SchemaResource> CreateSchemaAsync(CreateStructuredModelSchemaRequest request, CancellationToken cancellationToken);
}

public sealed class StructuredModelsApiClient(HttpClient httpClient) : IStructuredModelsClient
{
    public Task<StructuredModelPreview> PreviewAsync(StructuredModelPreviewRequest request, CancellationToken cancellationToken) =>
        PostAsync<StructuredModelPreview>("api/schemas/structured-model/preview", request, cancellationToken);

    public Task<SchemaResource> CreateSchemaAsync(CreateStructuredModelSchemaRequest request, CancellationToken cancellationToken) =>
        PostAsync<SchemaResource>("api/schemas/structured-model/schema", request, cancellationToken);

    private async Task<T> PostAsync<T>(string path, object request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(path, request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken)
            ?? throw new InvalidOperationException("The structured model response was empty.");
    }
}
