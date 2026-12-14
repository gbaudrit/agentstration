using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.DataSources;

public interface IDataSourceQueryToolResolver
{
    Task<ToolRelayTarget> ResolveAsync(ResourceScopeRef consumer, CancellationToken ct);
    Task<ToolRelayTarget> ResolveGovernedAsync(ResourceScopeRef consumer, CancellationToken ct);
}

public sealed partial class DataSourceQueryToolService(DataSourceQueryService queries, ToolDefinitionService definitions,
    IDataSourceQueryToolResolver native, DataSourceDocumentAccessService documents, IResourceStore resources, ICurrentRequestContext current,
    IRequestContextScopeFactory scopes, ToolSetService toolSets, IResourceGovernanceContext governance)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly DataSourceExecutionContext execution = new(current, scopes);
    public const string GenericName = "datasource-query";
    public const string GenericVersion = "1.0.0";
    public async Task<ResourceReference> EnsureGenericAsync(ResourceScopeRef scope, ResourceNamespace ns, CancellationToken ct)
    {
        await queries.EnsureOwnerAsync(DataSourcePermissions.PublishQueryTool, scope, ct);
        var existing = await definitions.GetExactAsync(GenericName, ns, scope, ct);
        var target = await native.ResolveAsync(scope, ct);
        if (existing is not null)
        {
            if (!existing.Value.Metadata.Annotations.ContainsKey("agentstration.io/query-generic")
                || existing.Value.Definition is not RelayToolDefinitionProperties relay || relay.Target != target || relay.Bindings.Count != 0)
                throw DataSourceQueryService.Error("data_source_query_tool_conflict");
        }
        else
        {
            _ = await definitions.PutAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.ToolDefinition,
                ScopeRef = scope,
                Metadata = new()
                {
                    Name = GenericName,
                    Namespace = ns,
                    Annotations = new Dictionary<string, string>
                    { ["agentstration.io/query-generic"] = "1" }
                },
                Definition = new RelayToolDefinitionProperties
                {
                    DisplayName = "Data Source Query",
                    Version = GenericVersion,
                    Description = "Execute a named, published Data Source Query. Omit the Query version for the latest publication. Query and acquisition stay fixed during pagination.",
                    Publish = true,
                    Target = target,
                    Bindings = []
                }
            }, null, true, ct, DataSourcePermissions.PublishQueryTool);
        }
        return new(AgentstrationToolProvider.ToolResourceName(ToolDefinitionService.VersionName(GenericName, GenericVersion)), scope, ns);
    }
    public static string ManagedName(Guid queryUid) => $"query-{queryUid:N}";

    public async Task<DataSourceQueryExposure> ExposureAsync(DataSourceQueryResource query, CancellationToken ct)
    {
        var scope = query.ScopeRef!.Value;
        var name = ManagedName(query.Uid);
        var existing = await definitions.GetExactAsync(name, query.Namespace, scope, ct);
        if (existing is null || existing.Value.Metadata.Annotations.GetValueOrDefault("agentstration.io/query-managed") != query.Uid.ToString("D"))
            return new(false, null, null);
        var version = existing.Value.Definition.Version;
        var publicationName = ToolDefinitionService.VersionName(name, version);
        var publication = await definitions.GetPublicationAsync(publicationName, query.Namespace, scope, ct);
        if (publication is null)
            return new(false, null, null);
        return new(existing.Value.Definition.Enabled,
            new(AgentstrationToolProvider.ToolResourceName(publicationName), scope, query.Namespace), version,
            (existing.Value.Definition as RelayToolDefinitionProperties)?.Bindings.OfType<LiteralToolArgumentBinding>()
                .FirstOrDefault(binding => binding.Path == "/contract")?.Value.GetString())
        { ToolDisplayName = publication.Value.Definition.DisplayName };
    }

    public async Task<DataSourceQueryExposure> SetExposureAsync(DataSourceQueryResource query, bool enabled, string? updateToVersion, CancellationToken ct)
    {
        await queries.EnsureOwnerAsync(DataSourcePermissions.SetQueryExposure, query.ScopeRef!.Value, ct);
        var exposure = await SetExposureCoreAsync(query, enabled, updateToVersion, ct);
        var selection = query.Definition.Selection;
        await SynchronizeToolSetAsync(query.ScopeRef!.Value, selection.SourceUid, selection.Source, DataSourcePermissions.SetQueryExposure, ct);
        return exposure;
    }

    public async Task<DataSourceQueryExposure> SetExposureAsync(ResourceScopeRef scope, ResourceNamespace ns, string name,
        DataSourceQueryExposureRequest request, CancellationToken ct)
    {
        await queries.EnsureOwnerAsync(DataSourcePermissions.SetQueryExposure, scope, ct);
        var owner = (await queries.GetExactAsync(scope, ns, name, ct)).Value;
        var latest = request.Enabled && request.UpdateToLatest
            ? (await queries.GetVersionsAsync(scope, ns, name, ct)).FirstOrDefault()?.Version : null;
        return await SetExposureAsync(owner, request.Enabled, latest, ct);
    }

    public async Task<DataSourceQueryVersionResource> PublishVersionAsync(ResourceScopeRef scope, ResourceNamespace ns, string name,
        PublishDataSourceQueryRequest request, string? etag, CancellationToken ct)
    {
        if (request.UpdateExposedTool)
        {
            await queries.EnsureOwnerAsync(DataSourcePermissions.SetQueryExposure, scope, ct);
            await queries.EnsureOwnerAsync(DataSourcePermissions.PublishQueryTool, scope, ct);
        }
        var published = await queries.PublishAsync(scope, ns, name, request.Version, etag, ct);
        if (request.UpdateExposedTool)
        {
            var owner = (await queries.GetExactAsync(scope, ns, name, ct)).Value;
            if ((await ExposureAsync(owner, ct)).Enabled)
                await SetExposureAsync(owner, true, published.Version, ct);
        }
        return published;
    }

    private async Task<DataSourceQueryExposure> SetExposureCoreAsync(DataSourceQueryResource query, bool enabled, string? updateToVersion, CancellationToken ct)
    {
        var scope = query.ScopeRef!.Value;
        var name = ManagedName(query.Uid);
        var existing = await definitions.GetExactAsync(name, query.Namespace, scope, ct);
        if (existing is not null && existing.Value.Metadata.Annotations.GetValueOrDefault("agentstration.io/query-managed") != query.Uid.ToString("D"))
            throw DataSourceQueryService.Error("data_source_query_tool_conflict");
        if (!enabled || existing is not null && updateToVersion is null)
        {
            if (enabled)
            {
                var currentQuery = await queries.ResolveVersionAsync(new() { Query = new(query.Name, scope, query.Namespace), QueryUid = query.Uid }, null, ct);
                await documents.EnsureSourceUseForQueryAsync(currentQuery.Definition.Selection, ct);
            }
            if (existing is not null)
            {
                var publications = await definitions.ListVersionsAsync(name, query.Namespace, scope, ct);
                var publish = enabled && publications.All(version => version.Definition.Version != existing.Value.Definition.Version);
                if (publish)
                    await queries.EnsureOwnerAsync(DataSourcePermissions.PublishQueryTool, scope, ct);
                if (existing.Value.Definition.Enabled != enabled)
                    await definitions.SetEnabledAsync(scope, name, query.Namespace, enabled, existing.ETag, ct);
                if (publish)
                    await definitions.PublishAsync(scope, name, query.Namespace, existing.Value.Definition.Version, ct);
                await UpdateVisibilityAsync(scope, query.Namespace, publications, enabled, ct);
            }
            return await ExposureAsync(query, ct);
        }

        var reference = new DataSourceQueryReference { Query = new(query.Name, scope, query.Namespace), QueryUid = query.Uid };
        var selected = await queries.ResolveVersionAsync(reference with { Version = updateToVersion }, null, ct);
        if (selected.Shape is null) throw DataSourceQueryService.Error("data_source_query_shape_unavailable");
        var relay = existing?.Value.Definition as RelayToolDefinitionProperties;
        var current = relay?.Bindings.OfType<LiteralToolArgumentBinding>().FirstOrDefault(binding => binding.Path == "/contract")?.Value.GetString();
        if (current == selected.ContractDigest)
            return await SetExposureCoreAsync(query, true, null, ct);

        var versions = existing is null ? 0 : (await definitions.ListVersionsAsync(name, query.Namespace, scope, ct)).Count;
        await PublishAsync(reference, new(name, $"{query.Definition.DisplayName} · {selected.Definition.Selection.Source.Name}",
            $"1.0.{versions}", RequiresApproval: relay?.RequiresApproval ?? false), true, updateToVersion, ct);
        if (existing?.Value.Definition.Enabled == false)
            await UpdateVisibilityAsync(scope, query.Namespace, await definitions.ListVersionsAsync(name, query.Namespace, scope, ct), true, ct);
        return await ExposureAsync(query, ct);
    }

    private async Task UpdateVisibilityAsync(ResourceScopeRef scope, ResourceNamespace ns,
        IReadOnlyList<ToolDefinitionVersionResource> publications, bool enabled, CancellationToken ct)
    {
        foreach (var publication in publications)
        {
            var name = AgentstrationToolProvider.ToolResourceName(publication.Name);
            var tool = await resources.GetExactAsync<ToolResource>(new(scope, ns, ToolResourceKinds.Tool, name), ct);
            if (tool?.Value.Definition.Discovery is not { } discovery || discovery.Available == enabled) continue;
            await resources.PutExactAsync(scope, tool.Value with
            {
                Definition = tool.Value.Definition with { Discovery = discovery with { Available = enabled } }
            }, tool.ETag, false, ct);
        }
    }

    public Task<ResourceReference> PublishAsync(DataSourceQueryReference reference, PublishDataSourceQueryToolRequest request, CancellationToken ct) =>
        PublishAsync(reference, request, false, null, ct);

    public async Task<ResourceReference> PublishAsync(ResourceScopeRef owner, ResourceNamespace ns, string name,
        PublishDataSourceQueryToolRequest request, CancellationToken ct)
    {
        await queries.EnsureAsync(DataSourcePermissions.PublishQueryTool, ct);
        var query = (await queries.GetExactAsync(owner, ns, name, ct)).Value;
        return await PublishAsync(new() { Query = new(name, owner, ns), QueryUid = query.Uid }, request, ct);
    }

    private async Task<ResourceReference> PublishAsync(DataSourceQueryReference reference, PublishDataSourceQueryToolRequest request,
        bool managed, string? resolvedVersion, CancellationToken ct)
    {
        var scope = managed ? reference.Query.ScopeRef!.Value : execution.ConsumerScope;
        await queries.EnsureOwnerAsync(DataSourcePermissions.PublishQueryTool, scope, ct);
        DataSourceQueryService.Name(request.Name);
        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Length > 200) throw DataSourceQueryService.Error("data_source_query_name_invalid");
        reference = reference with { Version = request.QueryVersion };
        var selected = await queries.ResolveVersionAsync(reference with { Version = resolvedVersion ?? reference.Version }, null, ct);
        if (!managed && request.Name == ManagedName(reference.QueryUid))
            throw DataSourceQueryService.Error("data_source_query_tool_conflict");
        var ns = reference.Query.Namespace!.Value;
        var existing = await definitions.GetExactAsync(request.Name, ns, scope, ct);
        if (existing is not null && (!existing.Value.Metadata.Annotations.TryGetValue("agentstration.io/query-uid", out var owner)
            || owner != reference.QueryUid.ToString("D"))) throw DataSourceQueryService.Error("data_source_query_tool_conflict");
        // Verify the selected acquisition and query contract without physically executing a query.
        var selection = selected.Definition.Selection;
        if (request.Acquisition is not null)
            selection = selection with
            {
                Mode = DataSourceDocumentSelectionModes.Exact,
                AcquisitionId = request.Acquisition.Id,
                AcquisitionUid = request.Acquisition.Uid
            };
        _ = await documents.ResolveForQueryAsync(selection, null, ct);
        List<ToolArgumentBinding> bindings =
        [
            new LiteralToolArgumentBinding { Path = "/query", Value = JsonSerializer.SerializeToElement(reference, Json) },
            new LiteralToolArgumentBinding { Path = "/contract", Value = JsonSerializer.SerializeToElement(selected.ContractDigest) }
        ];
        if (managed)
            bindings.Add(new LiteralToolArgumentBinding { Path = "/followCompatible", Value = JsonSerializer.SerializeToElement(true) });

        if (request.Acquisition is not null)
        {
            bindings.Add(new LiteralToolArgumentBinding { Path = "/acquisition", Value = JsonSerializer.SerializeToElement(request.Acquisition, Json) });
            bindings.Add(new LiteralToolArgumentBinding { Path = "/request/acquisitionId", Value = JsonSerializer.SerializeToElement(request.Acquisition.Id) });
        }
        else bindings.Add(new OmittedToolArgumentBinding { Path = "/acquisition" });
        ToolRelayTarget target;
        if (managed) target = await native.ResolveGovernedAsync(scope, ct);
        else
        {
            var generic = await EnsureGenericAsync(scope, ns, ct);
            var tool = (await resources.GetExactAsync<ToolResource>(new(scope, ns, ToolResourceKinds.Tool, generic.Name), ct))!.Value;
            target = new() { Name = tool.Name, Namespace = ns, ScopeRef = scope, Uid = tool.Uid, Generation = tool.Generation };
        }
        var annotations = new Dictionary<string, string>
        {
            ["agentstration.io/query-uid"] = reference.QueryUid.ToString("D"),
            ["agentstration.io/data-source-uid"] = selected.Definition.Selection.SourceUid.ToString("D")
        };
        if (managed)
        {
            annotations["agentstration.io/query-managed"] = reference.QueryUid.ToString("D");
            annotations[ResourceAccessPolicyLink.SourceUid] = reference.QueryUid.ToString("D");
            annotations[ResourceAccessPolicyLink.SourceKind] = DataSourceResourceKinds.DataSourceQuery;
        }
        try
        {
            _ = await definitions.PutAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.ToolDefinition,
                ScopeRef = scope,
                Metadata = new() { Name = request.Name, Namespace = ns, Annotations = annotations },
                Definition = new RelayToolDefinitionProperties
                {
                    DisplayName = request.DisplayName,
                    Version = request.Version,
                    Publish = true,
                    Description = (selection.Direct ? "Query the connected Data Source '" : "Read documents already acquired from Data Source '")
                        + selected.Definition.Selection.Source.Name
                        + "' using saved Query '" + selected.Definition.DisplayName + "' (" + reference.Query.Name + "). "
                        + "All caller inputs are optional. Call with {} on the first call. "
                        + (selection.Direct ? "An initial call reads the connected source. Leave request.acquisitionId empty. "
                            : request.Acquisition is null ? "The server automatically selects the latest successful retained acquisition. request.acquisitionId is optional, only for an explicitly requested acquisition; otherwise omit it. "
                            : "The configured acquisition is selected automatically. ")
                        + "Authorization is handled by the platform; do not ask the user for credentials or technical UIDs. "
                        + (managed ? "Resolve the latest compatible published Query version at each initial call." : reference.Version is null
                        ? "Resolve the latest published Query version at each initial call." : "Use exact Query version " + reference.Version + ".")
                        + " request.pageSize is optional. For a next page use request.cursor from the previous result. Query and acquisition stay fixed throughout pagination.",
                    Target = target,
                    Bindings = bindings,
                    RequiresApproval = request.RequiresApproval
                }
            }, existing?.ETag, existing is null, ct, DataSourcePermissions.PublishQueryTool);
        }
        catch (ToolDefinitionValidationException e) { throw new DataSourceValidationException(e.Code, "The Query Tool publication is invalid."); }
        if (!managed)
            await SynchronizeToolSetAsync(scope, selection.SourceUid, selection.Source, DataSourcePermissions.PublishQueryTool, ct);
        return new(AgentstrationToolProvider.ToolResourceName(ToolDefinitionService.VersionName(request.Name, request.Version)), scope, ns);
    }

    public async Task<IReadOnlyList<DataSourceQueryToolPublication>> ListAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct)
    {
        await queries.EnsureVisibleAsync(DataSourcePermissions.ListQueries, scope, ct);
        return await ListCoreAsync(scope, sourceUid, ct);
    }

    private async Task<IReadOnlyList<DataSourceQueryToolPublication>> ListCoreAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct)
    {
        var queryValues = await queries.ListVisibleAsync(scope, sourceUid, ct);
        var ownedQueries = queryValues.ToDictionary(q => q.Value.Uid, q => q.Value);
        var versions = await resources.ListVisibleAsync<ToolDefinitionVersionResource>(scope, ToolResourceKinds.ToolDefinitionVersion, 0, 10001, ct);
        if (versions.Count > 10000) throw DataSourceQueryService.Error("data_source_query_inventory_limit");
        Dictionary<Guid, DataSourceQueryExposure> exposures = [];
        List<DataSourceQueryToolPublication> result = [];
        foreach (var version in versions.Select(v => v.Value))
        {
            if (version.Definition is not RelayToolDefinitionProperties relay) continue;
            if (version.DefinitionName == GenericName && version.Metadata.Annotations.ContainsKey("agentstration.io/query-generic"))
                continue;
            var reference = relay.Bindings.OfType<LiteralToolArgumentBinding>().FirstOrDefault(b => b.Path == "/query");
            if (reference is not null)
            {
                DataSourceQueryReference? query;
                try { query = reference.Value.Deserialize<DataSourceQueryReference>(Json); } catch (JsonException) { continue; }
                if (query is null || !ownedQueries.TryGetValue(query.QueryUid, out var owner)
                    || query.Query.Name != owner.Name || query.Query.ScopeRef != owner.ScopeRef || query.Query.Namespace != owner.Namespace) continue;
                var acquisition = relay.Bindings.OfType<LiteralToolArgumentBinding>().FirstOrDefault(b => b.Path == "/acquisition")?.Value
                    .Deserialize<DataSourceQueryAcquisitionPin>(Json);
                var managed = version.Metadata.Annotations.GetValueOrDefault("agentstration.io/query-managed") == owner.Uid.ToString("D");
                DataSourceQueryExposure? exposure = null;
                if (managed && !exposures.TryGetValue(owner.Uid, out exposure))
                    exposures.Add(owner.Uid, exposure = await ExposureAsync(owner, ct));
                if (managed && exposure?.Version != relay.Version) continue;
                result.Add(new(new(AgentstrationToolProvider.ToolResourceName(version.Name), version.ScopeRef, version.Namespace),
                    query.QueryUid, query.Query.Name, relay.Version, query.Version, acquisition, DisplayName: relay.DisplayName,
                    Definition: new(version.DefinitionName, version.ScopeRef, version.Namespace), Managed: managed, Exposed: exposure?.Enabled ?? true));
            }
            else
            {
                var literal = relay.Bindings.OfType<LiteralToolArgumentBinding>().FirstOrDefault(b => b.Path == "/selection");
                if (literal is null) continue;
                DataSourceDocumentSelection? selection;
                try { selection = literal.Value.Deserialize<DataSourceDocumentSelection>(Json); } catch (JsonException) { continue; }
                if (selection?.SourceUid != sourceUid) continue;
                result.Add(new(new(AgentstrationToolProvider.ToolResourceName(version.Name), version.ScopeRef, version.Namespace),
                    Guid.Empty, "", relay.Version, null, selection.AcquisitionUid is { } uid && selection.AcquisitionId is { } id ? new(id, uid) : null,
                    true, DisplayName: relay.DisplayName, Definition: new(version.DefinitionName, version.ScopeRef, version.Namespace)));
            }
        }
        return result;
    }
}
