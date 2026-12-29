using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Components.Models;
using Agentstration.Work;
using Agentstration.Work.Contracts;

namespace Agentstration.Web.Console;

public sealed class ToolGovernanceAuditApiClient(HttpClient httpClient) : IToolGovernanceAuditClient
{
    public Task<ToolResponseCapture> GetModelInputAsync(ToolExecutionOwnerKind ownerKind, string runId,
        ResourceScopeRef scopeRef, Guid modelCallId, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ToolResponseCapture>(httpClient,
            $"api/tool-governance/{OwnerPath(ownerKind)}/{Uri.EscapeDataString(runId)}/model-calls/{modelCallId:D}/tool-input?scopeRef={Uri.EscapeDataString(scopeRef.Value)}",
            cancellationToken);

    public Task<ModelInputComparison> GetModelComparisonAsync(ToolExecutionOwnerKind ownerKind, string runId,
        ResourceScopeRef scopeRef, Guid modelCallId, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ModelInputComparison>(httpClient,
            $"api/tool-governance/{OwnerPath(ownerKind)}/{Uri.EscapeDataString(runId)}/model-calls/{modelCallId:D}/comparison?scopeRef={Uri.EscapeDataString(scopeRef.Value)}",
            cancellationToken);

    public Task<ToolResponseCapture> GetModelPromptAsync(ToolExecutionOwnerKind ownerKind, string runId,
        ResourceScopeRef scopeRef, Guid modelCallId, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ToolResponseCapture>(httpClient,
            $"api/tool-governance/{OwnerPath(ownerKind)}/{Uri.EscapeDataString(runId)}/model-calls/{modelCallId:D}/prompt?scopeRef={Uri.EscapeDataString(scopeRef.Value)}",
            cancellationToken);

    public Task<ToolResponseCapture> GetResponseAsync(ToolExecutionOwnerKind ownerKind, string runId,
        ResourceScopeRef scopeRef, string toolCallId, string invocationId, CancellationToken cancellationToken) =>
        ApiResponse.ReadAsync<ToolResponseCapture>(httpClient,
            $"api/tool-governance/{OwnerPath(ownerKind)}/{Uri.EscapeDataString(runId)}/response?scopeRef={Uri.EscapeDataString(scopeRef.Value)}&toolCallId={Uri.EscapeDataString(toolCallId)}&invocationId={Uri.EscapeDataString(invocationId)}",
            cancellationToken);

    public Task<ToolGovernanceAuditPage> GetAsync(
        ToolExecutionOwnerKind ownerKind,
        string runId,
        ResourceScopeRef? scopeRef,
        long afterSequence,
        int limit,
        ToolGovernanceAuditFilters filters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filters);
        var owner = OwnerPath(ownerKind);
        var query = new List<string>
        {
            $"afterSequence={afterSequence.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            $"limit={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
        };
        if (scopeRef is { } exactScopeRef)
            query.Add($"scopeRef={Uri.EscapeDataString(exactScopeRef.Value)}");
        Add(query, "toolCallId", filters.ToolCallId);
        Add(query, "invocationId", filters.InvocationId);
        Add(query, "toolId", filters.ToolId);
        Add(query, "hookId", filters.HookId);
        if (filters.ResourceGeneration is { } generation)
            query.Add($"resourceGeneration={generation.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        if (filters.Decision is { } decision)
            query.Add($"decision={Uri.EscapeDataString(decision.ToString().ToLowerInvariant())}");
        return ApiResponse.ReadAsync<ToolGovernanceAuditPage>(
            httpClient,
            $"api/tool-governance/{owner}/{Uri.EscapeDataString(runId)}?{string.Join('&', query)}",
            cancellationToken);
    }

    private static string OwnerPath(ToolExecutionOwnerKind ownerKind) => ownerKind switch
    {
        ToolExecutionOwnerKind.RuntimeRun => "runtime",
        ToolExecutionOwnerKind.FlowRun => "flow",
        _ => throw new ArgumentOutOfRangeException(nameof(ownerKind))
    };

    private static void Add(List<string> query, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) query.Add($"{name}={Uri.EscapeDataString(value)}");
    }
}

