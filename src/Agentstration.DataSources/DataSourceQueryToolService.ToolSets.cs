using System.Collections.Concurrent;
using System.Globalization;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.DataSources;

public sealed partial class DataSourceQueryToolService
{
    private const string ToolSetAuthority = "data-source.query-tools";
    private const string SourceAnnotation = "agentstration.io/data-source-uid";
    private readonly ConcurrentDictionary<(ResourceScopeRef Scope, Guid Source), SemaphoreSlim> toolSetGates = new();

    public async Task<ResourceReference?> GetToolSetAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct)
    {
        await queries.EnsureVisibleAsync(DataSourcePermissions.ListQueries, scope, ct);
        var source = await FindSourceReferenceAsync(scope, sourceUid, ct);
        if (source is null) return null;
        var toolSet = await FindSourceToolSetAsync(scope, source.Namespace!.Value, sourceUid, ct);
        return toolSet is null ? null : new(toolSet.Name, scope, toolSet.Namespace);
    }

    public async Task<bool> IsInPublishedToolSetAsync(ResourceScopeRef scope, ResourceNamespace ns, Guid sourceUid,
        ResourceReference tool, CancellationToken ct)
    {
        var toolSet = await FindSourceToolSetAsync(scope, ns, sourceUid, ct);
        if (toolSet?.Definition.Enabled is not true) return false;
        var publication = await toolSets.GetVersionExactAsync(scope, ns, toolSet.Name, toolSet.Definition.Version, ct);
        return publication?.Value.Members.Any(member => member.ToolName == tool.Name
            && member.ToolScopeRef == tool.ScopeRef && member.ToolNamespace == tool.Namespace) == true;
    }

    private async Task<ToolSetResource?> FindSourceToolSetAsync(ResourceScopeRef scope, ResourceNamespace ns, Guid sourceUid, CancellationToken ct)
    {
        var toolSet = await toolSets.GetExactAsync(scope, ns, ToolSetName(sourceUid), ct);
        return toolSet?.Value is { } value && IsSourceToolSet(value, sourceUid) ? value : null;
    }

    public async Task<ResourceReference?> SynchronizeToolSetAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct)
    {
        await queries.EnsureOwnerAsync(DataSourcePermissions.SetQueryExposure, scope, ct);
        var source = await FindSourceReferenceAsync(scope, sourceUid, ct);
        return source is null ? null : await SynchronizeToolSetAsync(scope, sourceUid, source, DataSourcePermissions.SetQueryExposure, ct);
    }

    private async Task<ResourceReference?> SynchronizeToolSetAsync(ResourceScopeRef scope, Guid sourceUid, ResourceReference source,
        string permission, CancellationToken ct)
    {
        var gate = toolSetGates.GetOrAdd((scope, sourceUid), _ => new(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var ns = source.Namespace!.Value;
            var name = ToolSetName(sourceUid);
            var existing = await toolSets.GetExactAsync(scope, ns, name, ct);
            if (existing is not null && !IsSourceToolSet(existing.Value, sourceUid))
                throw DataSourceQueryService.Error("data_source_query_tool_set_conflict");

            var members = await ToolSetMembersAsync(scope, sourceUid, ct);
            if (members.Count == 0 && existing is null) return null;

            var sourceResource = await resources.GetExactAsync<DataSourceResource>(
                new(source.ScopeRef!.Value, ns, DataSourceResourceKinds.DataSource, source.Name), ct);
            if (sourceResource?.Value.Uid != sourceUid)
                throw DataSourceQueryService.Error("data_source_not_found");

            var displayName = sourceResource.Value.Definition.DisplayName;
            var enabled = members.Count > 0;
            var previous = existing?.Value.Definition;
            var changed = previous is null || previous.Enabled != enabled
                || previous.DisplayName != displayName || !previous.Members.SequenceEqual(members);
            var authority = ResourceGovernance.Core(ToolSetAuthority);
            using var manager = governance.Push(authority);
            if (changed)
            {
                var version = "1.0." + (existing?.Value.Generation ?? 0).ToString(CultureInfo.InvariantCulture);
                var definition = new ToolSetProperties { DisplayName = displayName, Version = version, Enabled = enabled, Members = members };
                if (existing is null)
                {
                    existing = await toolSets.CreateAsync(new ToolSetResource
                    {
                        ApiVersion = ResourceApiVersions.CoreV1,
                        Kind = ToolResourceKinds.ToolSet,
                        ScopeRef = scope,
                        Governance = authority,
                        Metadata = new() { Name = name, Namespace = ns, Annotations = new Dictionary<string, string> { [SourceAnnotation] = sourceUid.ToString("D") } },
                        Definition = definition
                    }, ct, permission);
                }
                else
                {
                    existing = await toolSets.PutExactAsync(scope, ns, name, definition, existing.ETag, ct, permission);
                }
            }

            var draftVersion = existing!.Value.Definition.Version;
            if (enabled && await toolSets.GetVersionExactAsync(scope, ns, name, draftVersion, ct) is null)
                await toolSets.PublishExactAsync(scope, ns, name, draftVersion, ct, permission);
            return new(name, scope, ns);
        }
        finally { gate.Release(); }
    }

    private async Task<IReadOnlyList<ToolSetMember>> ToolSetMembersAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct)
    {
        var tools = await ListCoreAsync(scope, sourceUid, ct);
        var candidates = tools.Where(item => item.QueryUid != Guid.Empty && item.Exposed && item.Tool.ScopeRef == scope)
            .OrderBy(item => item.Tool.Namespace?.Value, StringComparer.Ordinal).ThenBy(item => item.Tool.Name, StringComparer.Ordinal);
        List<ToolSetMember> members = [];
        foreach (var item in candidates)
        {
            var tool = await resources.GetExactAsync<ToolResource>(
                new(scope, item.Tool.Namespace!.Value, ToolResourceKinds.Tool, item.Tool.Name), ct);
            if (tool?.Value.Definition is { Enabled: true, Discovery.Available: true })
                members.Add(new() { Tool = item.Tool, Capability = item.QueryName, Route = item.Managed ? "query" : item.Tool.Name });
        }
        return members;
    }

    private async Task<ResourceReference?> FindSourceReferenceAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct)
    {
        var sourceQueries = await queries.ListVisibleAsync(scope, sourceUid, ct);
        return sourceQueries.FirstOrDefault()?.Value.Definition.Selection.Source;
    }

    private static string ToolSetName(Guid sourceUid) => $"query-tools-{sourceUid:N}";

    private static bool IsSourceToolSet(ToolSetResource value, Guid sourceUid) =>
        value.Governance.ManagedBy is { Kind: ResourceManagementAuthorityKind.Core, Reference: ToolSetAuthority }
        && value.Metadata.Annotations.GetValueOrDefault(SourceAnnotation) == sourceUid.ToString("D");
}
