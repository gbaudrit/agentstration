using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Web.Components.Models;
using Agentstration.Work;
using Agentstration.Work.Contracts;

namespace Agentstration.Web.Console;

public sealed record ExecutionSummaryPage(IReadOnlyList<ExecutionSummary> Items, bool HasMore);

public sealed class RuntimeApiClient(HttpClient httpClient) : IRuntimeApiClient, IAgentRunnerRuntimeClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<ExecutionSummary>> GetExecutionsAsync(CancellationToken cancellationToken)
    {
        var runs = await GetRunsAsync(null, cancellationToken);
        return runs.Select(ToExecutionSummary).ToArray();
    }

    public async Task<ExecutionSummaryPage> GetExecutionsPageAsync(ResourceScopeRef scope, int skip, int take, CancellationToken cancellationToken)
    {
        var page = await ApiResponse.ReadAsync<RuntimeRunPageResponse>(httpClient,
            $"api/runtime/runs?scopeRef={Uri.EscapeDataString(scope.Value)}&skip={skip}&top={take}", cancellationToken);
        return new(page.Value.Select(ToExecutionSummary).ToArray(), !string.IsNullOrEmpty(page.NextLink));
    }

    private static ExecutionSummary ToExecutionSummary(RuntimeRun run) => new(
        run.Id,
        run.Properties.Agent.ResourceId,
        null,
        null,
        run.Status.State.ToString(),
        run.Status.StartedAt ?? run.Status.CreatedAt,
        run.Status.CompletedAt is { } completed ? completed - (run.Status.StartedAt ?? run.Status.CreatedAt) : null,
        run.Status.Response,
        run.Status.Error)
    {
        TotalTokens = run.Status.TotalTokens,
        Version = run.Properties.Agent.Version.ToString(CultureInfo.InvariantCulture),
        ExecutionScopeRef = run.ExecutionScopeRef
    };

    public async Task<RuntimeRun> CreateRunAsync(CreateRuntimeRunRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("api/runtime/runs", request, cancellationToken);
        return await ReadRunAsync(response, cancellationToken);
    }

    public Task<RuntimeRun> GetRunAsync(string runId, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<RuntimeRun>(httpClient, $"api/runtime/runs/{Uri.EscapeDataString(runId)}", cancellationToken);

    public Task<RuntimeRun> GetRunAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<RuntimeRun>(httpClient, $"api/runtime/runs/{Uri.EscapeDataString(runId)}?scopeRef={Uri.EscapeDataString(scopeRef.Value)}", cancellationToken);

    public async Task<IReadOnlyList<RuntimeRun>> GetRunsAsync(string? agentResourceId, CancellationToken cancellationToken)
    {
        var query = string.IsNullOrWhiteSpace(agentResourceId) ? string.Empty : $"?agentResourceId={Uri.EscapeDataString(agentResourceId)}";
        var page = await ApiResponse.ReadAsync<RuntimeRunPageResponse>(httpClient, $"api/runtime/runs{query}", cancellationToken);
        return page.Value;
    }

    public async Task<IReadOnlyList<RuntimeRun>> GetRunsAsync(string? agentResourceId, ResourceScopeRef scopeRef, CancellationToken cancellationToken)
    {
        var agentQuery = string.IsNullOrWhiteSpace(agentResourceId) ? string.Empty : $"&agentResourceId={Uri.EscapeDataString(agentResourceId)}";
        var page = await ApiResponse.ReadAsync<RuntimeRunPageResponse>(httpClient,
            $"api/runtime/runs?scopeRef={Uri.EscapeDataString(scopeRef.Value)}{agentQuery}", cancellationToken);
        return page.Value;
    }

    public async Task<IReadOnlyList<RuntimeRunEvent>> GetRunEventsAsync(string runId, long afterSequence, CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<RuntimeRunEvent[]>(httpClient,
            $"api/runtime/runs/{Uri.EscapeDataString(runId)}/eventHistory?afterSequence={Math.Max(0, afterSequence)}",
            cancellationToken);

    public async Task<IReadOnlyList<RuntimeRunEvent>> GetRunEventsAsync(string runId, ResourceScopeRef scopeRef, long afterSequence, CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<RuntimeRunEvent[]>(httpClient,
            $"api/runtime/runs/{Uri.EscapeDataString(runId)}/eventHistory?scopeRef={Uri.EscapeDataString(scopeRef.Value)}&afterSequence={Math.Max(0, afterSequence)}",
            cancellationToken);

    public async IAsyncEnumerable<RuntimeRunEvent> ObserveRunAsync(string runId, long afterSequence, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var runEvent in ObserveRunCoreAsync(runId, null, afterSequence, cancellationToken)) yield return runEvent;
    }

    public async IAsyncEnumerable<RuntimeRunEvent> ObserveRunAsync(string runId, ResourceScopeRef scopeRef, long afterSequence, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var runEvent in ObserveRunCoreAsync(runId, scopeRef, afterSequence, cancellationToken)) yield return runEvent;
    }

    private async IAsyncEnumerable<RuntimeRunEvent> ObserveRunCoreAsync(string runId, ResourceScopeRef? scopeRef, long afterSequence, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var query = scopeRef is null ? string.Empty : $"?scopeRef={Uri.EscapeDataString(scopeRef.Value.Value)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/runtime/runs/{Uri.EscapeDataString(runId)}/events{query}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (afterSequence > 0) request.Headers.TryAddWithoutValidation("Last-Event-ID", afterSequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        string? data = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) yield break;
            if (line.StartsWith("data:", StringComparison.Ordinal)) data = line[5..].TrimStart();
            if (line.Length == 0 && data is not null)
            {
                var runEvent = JsonSerializer.Deserialize<RuntimeRunEvent>(data, JsonOptions)
                    ?? throw new AgentstrationApiException("Runtime returned an invalid SSE event.", Guid.NewGuid().ToString("N"));
                data = null;
                yield return runEvent;
            }
        }
    }

    public async Task<RuntimeRun> CancelRunAsync(string runId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"api/runtime/runs/{Uri.EscapeDataString(runId)}/cancel", null, cancellationToken);
        return await ReadRunAsync(response, cancellationToken);
    }

    public async Task<RuntimeRun> CancelRunAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"api/runtime/runs/{Uri.EscapeDataString(runId)}/cancel?scopeRef={Uri.EscapeDataString(scopeRef.Value)}", null, cancellationToken);
        return await ReadRunAsync(response, cancellationToken);
    }

    public async Task<RuntimeRun> RetryRunAsync(string runId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"api/runtime/runs/{Uri.EscapeDataString(runId)}/retry", null, cancellationToken);
        return await ReadRunAsync(response, cancellationToken);
    }

    public async Task<RuntimeRun> RetryRunAsync(string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"api/runtime/runs/{Uri.EscapeDataString(runId)}/retry?scopeRef={Uri.EscapeDataString(scopeRef.Value)}", null, cancellationToken);
        return await ReadRunAsync(response, cancellationToken);
    }

    public Task<IReadOnlyList<AgentInstanceResponse>> GetAgentInstancesAsync(CancellationToken cancellationToken) =>
        ReadArrayAsync<AgentInstanceResponse>("api/runtime/agent-instances", cancellationToken);

    public Task<IReadOnlyList<AgentInstanceResponse>> GetAgentInstancesAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        ReadArrayAsync<AgentInstanceResponse>(
            $"api/runtime/agent-instances?scopeRef={Uri.EscapeDataString(scopeRef.Value)}", cancellationToken);

    public Task<IReadOnlyList<RuntimeWorkerSummaryResponse>> GetRuntimeWorkersAsync(CancellationToken cancellationToken) =>
        ReadArrayAsync<RuntimeWorkerSummaryResponse>("api/runtime/workers", cancellationToken);

    public Task<RuntimeWorkerSummaryResponse> GetRuntimeWorkerSummaryAsync(Guid workerId, CancellationToken token) =>
        ApiResponse.ReadAsync<RuntimeWorkerSummaryResponse>(httpClient, $"api/runtime/workers/{workerId:D}/summary", token);

    public Task<RuntimeWorkerDetailsResponse> GetRuntimeWorkerAsync(Guid workerId, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<RuntimeWorkerDetailsResponse>(httpClient, $"api/runtime/workers/{workerId:D}", cancellationToken);

    public async Task<RuntimeAssignmentPlacementResponse?> GetPlacementAsync(RuntimeAssignmentTargetKind targetKind,
        string runId, CancellationToken cancellationToken)
        => await GetPlacementCoreAsync(targetKind, runId, null, cancellationToken);

    public async Task<RuntimeAssignmentPlacementResponse?> GetPlacementAsync(RuntimeAssignmentTargetKind targetKind,
        string runId, ResourceScopeRef scopeRef, CancellationToken cancellationToken)
        => await GetPlacementCoreAsync(targetKind, runId, scopeRef, cancellationToken);

    private async Task<RuntimeAssignmentPlacementResponse?> GetPlacementCoreAsync(RuntimeAssignmentTargetKind targetKind,
        string runId, ResourceScopeRef? scopeRef, CancellationToken cancellationToken)
    {
        var scopeQuery = scopeRef is null ? string.Empty : $"?scopeRef={Uri.EscapeDataString(scopeRef.Value.Value)}";
        using var response = await httpClient.GetAsync(
            $"api/runtime/placements/{targetKind}/{Uri.EscapeDataString(runId)}{scopeQuery}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<RuntimeAssignmentPlacementResponse>(cancellationToken);
    }

    public Task<AgentRuntimeReadinessResponse> GetAgentReadinessAsync(string agentName, long generation, CancellationToken cancellationToken) =>
        GetAgentReadinessAsync(ResourceNamespace.Default, agentName, generation, cancellationToken);

    public Task<AgentRuntimeReadinessResponse> GetAgentReadinessAsync(ResourceNamespace @namespace, string agentName, long generation, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<AgentRuntimeReadinessResponse>(httpClient,
            $"{RuntimeAgentPath(@namespace, agentName)}/readiness?generation={generation.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            cancellationToken);

    public Task<AgentRuntimeReadinessResponse> GetAgentReadinessAsync(ResourceNamespace @namespace, string agentName, ResourceScopeRef scopeRef, long generation, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<AgentRuntimeReadinessResponse>(httpClient,
            $"{RuntimeAgentPath(@namespace, agentName)}/readiness?generation={generation.ToString(System.Globalization.CultureInfo.InvariantCulture)}&scopeRef={Uri.EscapeDataString(scopeRef.Value)}",
            cancellationToken);

    public async Task<PrepareAgentRuntimeResponse> PrepareAgentAsync(string agentName, long generation, CancellationToken cancellationToken)
        => await PrepareAgentAsync(ResourceNamespace.Default, agentName, generation, cancellationToken);

    public async Task<PrepareAgentRuntimeResponse> PrepareAgentAsync(ResourceNamespace @namespace, string agentName, long generation, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(
            $"{RuntimeAgentPath(@namespace, agentName)}/prepare?generation={generation.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            null,
            cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<PrepareAgentRuntimeResponse>(cancellationToken)
            ?? throw new AgentstrationApiException("Runtime returned an empty preparation response.", Guid.NewGuid().ToString("N"));
    }

    public async Task<PrepareAgentRuntimeResponse> PrepareAgentAsync(ResourceNamespace @namespace, string agentName, ResourceScopeRef scopeRef, long generation, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(
            $"{RuntimeAgentPath(@namespace, agentName)}/prepare?generation={generation.ToString(System.Globalization.CultureInfo.InvariantCulture)}&scopeRef={Uri.EscapeDataString(scopeRef.Value)}",
            null,
            cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<PrepareAgentRuntimeResponse>(cancellationToken)
            ?? throw new AgentstrationApiException("Runtime returned an empty preparation response.", Guid.NewGuid().ToString("N"));
    }

    private static string RuntimeAgentPath(ResourceNamespace @namespace, string agentName) => @namespace.IsDefault
        ? $"api/runtime/agents/{Uri.EscapeDataString(agentName)}"
        : $"api/runtime/namespaces/{Uri.EscapeDataString(@namespace.Value)}/agents/{Uri.EscapeDataString(agentName)}";

    private static async Task<RuntimeRun> ReadRunAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<RuntimeRun>(cancellationToken)
            ?? throw new AgentstrationApiException("Runtime returned an empty run response.", Guid.NewGuid().ToString("N"));
    }

    private async Task<IReadOnlyList<T>> ReadArrayAsync<T>(string path, CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<T[]>(httpClient, path, cancellationToken);

}

