using System.Net.Http.Json;
using Agentstration.Runtime.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Web.Console;

public interface IReferencePoliciesClient
{
    Task<ReferencePolicySnapshot> ReadAsync(CancellationToken ct);
    Task<ModelInputOverrideCatalog> ReadExecutionOptionsAsync(CancellationToken ct);
    Task<ReferencePolicySnapshot> WriteAsync(ReferencePolicyChange change, CancellationToken ct);
    Task<ReferenceSimulationResult> SimulateAsync(ReferenceSimulationRequest request, CancellationToken ct);
}

public sealed class ReferencePoliciesApiClient(HttpClient client) : IReferencePoliciesClient
{
    private const string Path = "api/runtime/reference-policies";

    public Task<ReferencePolicySnapshot> ReadAsync(CancellationToken ct) =>
        ApiResponse.ReadAsync<ReferencePolicySnapshot>(client, Path, ct);

    public async Task<ModelInputOverrideCatalog> ReadExecutionOptionsAsync(CancellationToken ct)
    {
        try { return await ApiResponse.ReadAsync<ModelInputOverrideCatalog>(client, Path + "/execution-options", ct); }
        catch (AgentstrationApiException exception)
        {
            throw new HttpRequestException("Execution processor options are unavailable.", exception, exception.StatusCode);
        }
    }

    public async Task<ReferencePolicySnapshot> WriteAsync(ReferencePolicyChange change, CancellationToken ct)
    {
        using var response = await client.PutAsJsonAsync(Path, change, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<ReferencePolicySnapshot>(ct) ?? throw new HttpRequestException();
    }

    public async Task<ReferenceSimulationResult> SimulateAsync(ReferenceSimulationRequest request, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(Path + "/simulate", request, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<ReferenceSimulationResult>(ct) ?? throw new HttpRequestException();
    }
}
