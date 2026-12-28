using System.Net;
using System.Net.Http.Json;
using Agentstration.Reconciliation.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Web.Console;

public interface IReconciliationClient
{
    Task<SystemGraphChangeResult> CompareAsync(ResourceScopeRef context, ResourceNamespace ns, string from, string to, CancellationToken ct);
    Task<ReconciliationPreview> PreviewAsync(ResourceScopeRef context, ReconciliationPreviewRequest request, CancellationToken ct);
    Task<ReconciliationPreview> RevalidateAsync(ResourceScopeRef context, ReconciliationRevalidationRequest request, CancellationToken ct);
    Task<ReconciliationExecutionResult> ExecuteAsync(ResourceScopeRef context, ReconciliationExecutionRequest request, CancellationToken ct);
    Task<ReconciliationExecutionResult?> GetExecutionAsync(ResourceScopeRef context, Guid operationId, CancellationToken ct);
    Task<ReconciliationExecutionResult?> ResumeExecutionAsync(ResourceScopeRef context, Guid operationId, CancellationToken ct);
    Task<ReconciliationExecutionResult?> CancelExecutionAsync(ResourceScopeRef context, Guid operationId, CancellationToken ct);
}
public sealed class ReconciliationApiClient(HttpClient http) : IReconciliationClient
{
    public Task<SystemGraphChangeResult> CompareAsync(ResourceScopeRef context, ResourceNamespace ns, string from, string to, CancellationToken ct) =>
        ApiResponse.ReadAsync<SystemGraphChangeResult>(http, $"api/system-graph/changes?namespace={Uri.EscapeDataString(ns.Value)}&from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}&maximumDepth=32&maximumPaths=1000", context, ct);
    public Task<ReconciliationPreview> PreviewAsync(ResourceScopeRef context, ReconciliationPreviewRequest request, CancellationToken ct) =>
        PostAsync<ReconciliationPreview>("api/system-reconciliation/preview", context, request, ct);
    public Task<ReconciliationPreview> RevalidateAsync(ResourceScopeRef context, ReconciliationRevalidationRequest request, CancellationToken ct) =>
        PostAsync<ReconciliationPreview>("api/system-reconciliation/revalidate", context, request, ct);
    public Task<ReconciliationExecutionResult> ExecuteAsync(ResourceScopeRef context, ReconciliationExecutionRequest request, CancellationToken ct) =>
        PostAsync<ReconciliationExecutionResult>("api/system-reconciliation/execute", context, request, ct);

    public Task<ReconciliationExecutionResult?> GetExecutionAsync(ResourceScopeRef context, Guid operationId, CancellationToken ct) =>
        ReadOperationAsync(HttpMethod.Get, $"api/system-reconciliation/operations/{operationId:D}", context, ct);
    public Task<ReconciliationExecutionResult?> ResumeExecutionAsync(ResourceScopeRef context, Guid operationId, CancellationToken ct) =>
        ReadOperationAsync(HttpMethod.Post, $"api/system-reconciliation/operations/{operationId:D}/resume", context, ct);
    public Task<ReconciliationExecutionResult?> CancelExecutionAsync(ResourceScopeRef context, Guid operationId, CancellationToken ct) =>
        ReadOperationAsync(HttpMethod.Post, $"api/system-reconciliation/operations/{operationId:D}/cancel", context, ct);

    private async Task<T> PostAsync<T>(string path, ResourceScopeRef context, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Agentstration-Context", context.Value);
        using var response = await http.SendAsync(request, ct);
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<T>(ct))!;
    }

    private async Task<ReconciliationExecutionResult?> ReadOperationAsync(HttpMethod method, string path, ResourceScopeRef context, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Agentstration-Context", context.Value);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await ApiResponse.EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<ReconciliationExecutionResult>(ct);
    }
}
