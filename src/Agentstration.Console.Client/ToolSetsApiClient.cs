using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agentstration.Api.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Web.Console;

public interface IToolSetsClient
{
    Task<IReadOnlyList<ToolSetResource>> GetToolSetsAsync(CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<ToolSetResource>> GetToolSetAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default);
    Task<ResourceSnapshot<ToolSetResource>> GetToolSetAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Exact-scope ToolSet reads are not implemented by this client.");
    Task<IReadOnlyList<ToolSetVersionResource>> GetVersionsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ToolSetVersionResource>> GetVersionsAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Exact-scope ToolSet version reads are not implemented by this client.");
    Task<IReadOnlyList<ToolSetVersionResource>> GetSelectableVersionsAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
        GetVersionsAsync(@namespace, name, cancellationToken);
    Task<IReadOnlyList<ToolSetVersionResource>> GetHistoryAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
        GetVersionsAsync(scopeRef, @namespace, name, cancellationToken);
    Task<ToolSetVersionResource> GetVersionAsync(ResourceNamespace @namespace, string name, string version, CancellationToken cancellationToken = default);
    Task<ToolSetVersionResource> GetVersionAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, string version, CancellationToken cancellationToken = default) =>
        GetVersionAsync(@namespace, name, version, cancellationToken);
    Task DeleteAsync(ResourceNamespace @namespace, string name, string etag, CancellationToken cancellationToken = default);
    Task DeleteAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, string etag, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Exact-scope ToolSet deletion is not implemented by this client.");
}

public static class AgentToolCatalogChoices
{
    public static async Task<IReadOnlyList<ToolSetVersionResource>> LoadToolSetVersionsAsync(
        IToolSetsClient? toolSets, IReadOnlyList<AgentSummary> agents, CancellationToken cancellationToken)
    {
        if (toolSets is null || !agents.Any(agent => agent.ToolSets.Count > 0)) return [];
        var references = agents.SelectMany(agent => agent.ToolSets.Select(selection =>
            (Scope: selection.ToolSet.ScopeRef, Namespace: selection.ToolSet.Namespace ?? agent.Namespace, selection.ToolSet.Name))).ToHashSet();
        var visible = await toolSets.GetToolSetsAsync(cancellationToken);
        var publications = await Task.WhenAll(visible.Where(toolSet => toolSet.ScopeRef is { } scope
                && (references.Contains((scope, toolSet.Namespace, toolSet.Name))
                    || references.Contains((null, toolSet.Namespace, toolSet.Name))))
            .Select(toolSet => toolSets.GetVersionsAsync(toolSet.ScopeRef!.Value, toolSet.Namespace, toolSet.Name, cancellationToken)));
        return publications.SelectMany(versions => versions).ToArray();
    }

    public static IReadOnlyCollection<string> AuthorizedIds(AgentSummary agent, IReadOnlyList<ToolSetVersionResource> versions)
    {
        var ids = agent.DirectToolIds.ToHashSet(StringComparer.Ordinal);
        foreach (var selection in agent.ToolSets)
        {
            var @namespace = selection.ToolSet.Namespace ?? agent.Namespace;
            var version = versions.Where(value => value.Namespace == @namespace && value.ToolSetName == selection.ToolSet.Name
                    && value.Version == selection.Version
                    && (selection.ToolSet.ScopeRef is null || value.ScopeRef == selection.ToolSet.ScopeRef))
                .OrderByDescending(value => value.ScopeRef == agent.ScopeRef)
                .ThenByDescending(value => value.ScopeRef?.Kind).FirstOrDefault();
            if (version is null) continue;
            foreach (var member in version.Members.Where(member => selection.Members.Count == 0
                || selection.Members.Contains(ToolResourceIdentity.CatalogId(member.ToolNamespace, member.ToolName), StringComparer.Ordinal)))
                ids.Add(ToolResourceIdentity.CatalogId(member.ToolNamespace, member.ToolName));
        }
        return ids.Order(StringComparer.Ordinal).ToArray();
    }
}

public sealed class ToolSetsApiClient(HttpClient httpClient) : IToolSetsClient
{
    public async Task DeleteAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name,
        string etag, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, ScopedPath(@namespace, name, scopeRef));
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }
    public async Task<ResourceSnapshot<ToolSetResource>> GetToolSetAsync(ResourceScopeRef scopeRef,
        ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync(ScopedPath(@namespace, name, scopeRef), cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return new((await response.Content.ReadFromJsonAsync<ToolSetResource>(cancellationToken))!,
            response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("Missing ETag."));
    }

    public async Task<IReadOnlyList<ToolSetVersionResource>> GetVersionsAsync(ResourceScopeRef scopeRef,
        ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
        (await ApiResponse.ReadAsync<ValueResponse<ToolSetVersionResource>>(httpClient,
            ScopedChildPath(scopeRef, @namespace, name, "versions"), cancellationToken)).Value;

    public async Task<IReadOnlyList<ToolSetVersionResource>> GetSelectableVersionsAsync(ResourceScopeRef scopeRef,
        ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
        (await ApiResponse.ReadAsync<ValueResponse<ToolSetVersionResource>>(httpClient,
            ScopedChildPath(scopeRef, @namespace, name, "versions") + "&selectable=true", cancellationToken)).Value;

    public async Task<IReadOnlyList<ToolSetVersionResource>> GetHistoryAsync(ResourceScopeRef scopeRef,
        ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
        (await ApiResponse.ReadAsync<ValueResponse<ToolSetVersionResource>>(httpClient,
            ScopedChildPath(scopeRef, @namespace, name, "versions") + "&selectable=false", cancellationToken)).Value;

    public Task<ToolSetVersionResource> GetVersionAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name,
        string version, CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<ToolSetVersionResource>(httpClient,
            ScopedChildPath(scopeRef, @namespace, name, $"versions/{Uri.EscapeDataString(version)}"), cancellationToken);

    private static string ScopedChildPath(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, string child) =>
        ChildPath(@namespace, name, child) + (@namespace.IsDefault ? "?" : "&") + $"scopeRef={Uri.EscapeDataString(scopeRef.Value)}";

    private static string ScopedPath(ResourceNamespace @namespace, string name, ResourceScopeRef scopeRef) =>
        Path(@namespace, name) + (@namespace.IsDefault ? "?" : "&") + $"scopeRef={Uri.EscapeDataString(scopeRef.Value)}";

    public async Task<IReadOnlyList<ToolSetResource>> GetToolSetsAsync(CancellationToken cancellationToken = default) =>
        (await ApiResponse.ReadAsync<ValueResponse<ToolSetResource>>(httpClient, "api/toolsets", cancellationToken)).Value;

    public async Task<ResourceSnapshot<ToolSetResource>> GetToolSetAsync(
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync(Path(@namespace, name), cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        return new(
            (await response.Content.ReadFromJsonAsync<ToolSetResource>(cancellationToken))!,
            response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("Missing ETag."));
    }

    public async Task<IReadOnlyList<ToolSetVersionResource>> GetVersionsAsync(
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken = default) =>
        (await ApiResponse.ReadAsync<ValueResponse<ToolSetVersionResource>>(httpClient,
            ChildPath(@namespace, name, "versions"), cancellationToken)).Value;

    public Task<ToolSetVersionResource> GetVersionAsync(
        ResourceNamespace @namespace,
        string name,
        string version,
        CancellationToken cancellationToken = default) =>
        ApiResponse.ReadAsync<ToolSetVersionResource>(httpClient,
            ChildPath(@namespace, name, $"versions/{Uri.EscapeDataString(version)}"), cancellationToken);

    public async Task DeleteAsync(
        ResourceNamespace @namespace,
        string name,
        string etag,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, Path(@namespace, name));
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    private static string Path(ResourceNamespace @namespace, string name)
    {
        var path = $"api/toolsets/{Uri.EscapeDataString(name)}";
        return @namespace.IsDefault ? path : $"{path}?resourceNamespace={Uri.EscapeDataString(@namespace.Value)}";
    }

    private static string ChildPath(ResourceNamespace @namespace, string name, string child)
    {
        var path = $"api/toolsets/{Uri.EscapeDataString(name)}/{child}";
        return @namespace.IsDefault ? path : $"{path}?resourceNamespace={Uri.EscapeDataString(@namespace.Value)}";
    }
}
