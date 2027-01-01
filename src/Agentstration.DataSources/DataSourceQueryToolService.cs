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
    Task<ToolRelayTarget> ResolveSnapshotAsync(ResourceScopeRef consumer, CancellationToken ct) =>
        throw new NotSupportedException("The Knowledge Snapshot Tool is unavailable.");
    Task<ToolRelayTarget> ResolveGovernedAsync(ResourceScopeRef consumer, CancellationToken ct);
}

public sealed partial class DataSourceQueryToolService(DataSourceQueryService queries, ToolDefinitionService definitions,
    IDataSourceQueryToolResolver native, DataSourceDocumentAccessService documents, IResourceStore resources, ICurrentRequestContext current,
    IRequestContextScopeFactory scopes, IAuthorizationService authorization, ToolSetService toolSets, IResourceGovernanceContext governance)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly DataSourceExecutionContext execution = new(current, scopes);
    public const string GenericName = "datasource-query";
    public const string GenericVersion = "1.0.0";
    public async Task<ResourceReference> EnsureGenericAsync(ResourceScopeRef scope, ResourceNamespace ns, CancellationToken ct)
    {
        await authorization.EnsurePermissionAsync(execution.RequireContext("data_source_context_required"), AuthorizationPermissions.ResourcesWrite, ct);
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
            }, null, true, ct);
        }
        return new(AgentstrationToolProvider.ToolResourceName(ToolDefinitionService.VersionName(GenericName, GenericVersion)), scope, ns);
    }
    public static string ManagedName(Guid queryUid) => $"query-{queryUid:N}";

    public Task ValidateRetainedUseAsync(ToolResource tool, DataSourceResource source, CancellationToken ct) =>
        ValidateRetainedUseAsync(tool, new(source.Name, source.ScopeRef, source.Namespace), source.Uid, null, ct);

    public Task ValidateRetainedUseAsync(ToolResource tool, DataSourceQueryVersionResource expectedPublication, CancellationToken ct) =>
        ValidateRetainedUseAsync(tool, expectedPublication.Definition.Selection.Source,
            expectedPublication.Definition.Selection.SourceUid, expectedPublication, ct);

    private async Task ValidateRetainedUseAsync(ToolResource tool, ResourceReference source, Guid sourceUid,
        DataSourceQueryVersionResource? expectedPublication, CancellationToken ct)
    {
        ToolDefinitionVersionResource publication;
        // The authorized Tool identifies a Core-owned publication. Check Query authority in the caller's scope below.
        using (scopes.PushSystem())
        {
            publication = await ReadToolPublicationAsync(tool, ct) ?? throw DataSourceQueryService.Error("data_source_query_unavailable");
            if (!await definitions.IsPublicationOwnerEnabledAsync(publication, ct))
                throw DataSourceQueryService.Error("data_source_query_unavailable");
        }
        if (publication.Definition is not RelayToolDefinitionProperties relay)
            throw DataSourceQueryService.Error("data_source_query_unavailable");
        if (expectedPublication is not null && publication.DefinitionName == GenericName
            && relay.Version == GenericVersion && relay.Bindings.Count == 0
            && publication.Metadata.Annotations.GetValueOrDefault("agentstration.io/query-generic") == "1")
        {
            // The retained observation supplies the exact named Query passed by the caller.
            // Its publication and current source are checked independently by the reader.
            return;
        }
        if (relay.Bindings.OfType<LiteralToolArgumentBinding>().SingleOrDefault(binding => binding.Path == "/query")
                ?.Value.Deserialize<DataSourceQueryReference>(Json) is not { } reference
            || relay.Bindings.OfType<LiteralToolArgumentBinding>().SingleOrDefault(binding => binding.Path == "/contract")
                ?.Value.GetString() is not { } contract)
            throw DataSourceQueryService.Error("data_source_query_unavailable");

        var selected = await queries.ResolveAsync(reference, contract, ct);
        // Dynamic relays can follow a compatible publication, never another Query on the same source.
        if (expectedPublication is not null && (selected.QueryUid != expectedPublication.QueryUid ||
            selected.ContractDigest != expectedPublication.ContractDigest ||
            reference.Version is not null && selected.Uid != expectedPublication.Uid))
            throw DataSourceQueryService.Error("data_source_query_unavailable");
        var input = selected.Definition.Selection;
        if (selected.ContractDigest != contract || input.SourceUid != sourceUid || input.Source != source)
            throw DataSourceQueryService.Error("data_source_query_unavailable");
        if (publication.Metadata.Annotations.GetValueOrDefault("agentstration.io/query-managed") == selected.QueryUid.ToString("D"))
        {
            var owner = (await queries.GetAsync(reference.Query.ScopeRef!.Value, reference.Query.Namespace!.Value, reference.Query.Name, ct)).Value;
            DataSourceQueryExposure exposure;
            using (scopes.PushSystem()) exposure = await ExposureAsync(owner, ct);
            if (!exposure.Enabled || exposure.Tool != new ResourceReference(tool.Name, tool.ScopeRef, tool.Namespace))
                throw DataSourceQueryService.Error("data_source_query_unavailable");
        }
    }

    public async Task<bool> IsPublicationOwnerEnabledAsync(ToolResource tool, CancellationToken ct)
    {
        using var system = scopes.PushSystem();
        return await ReadToolPublicationAsync(tool, ct) is { } publication
            && await definitions.IsPublicationOwnerEnabledAsync(publication, ct);
    }

    public async Task<bool> CanReactivateDefaultExposureAsync(ToolResource tool, ResourceReference source, Guid sourceUid,
        CancellationToken ct)
    {
        if (source.ScopeRef is not { } scope || source.Namespace is not { } ns || tool.ScopeRef != scope || tool.Namespace != ns)
            return false;
        var name = DataSourceQueryService.DefaultName(sourceUid);
        var draft = (await resources.GetExactAsync<DataSourceQueryResource>(
            new(scope, ns, DataSourceResourceKinds.DataSourceQuery, name), ct))?.Value;
        if (draft is null || draft.Definition.Selection.SourceUid != sourceUid || draft.Definition.Selection.Source != source)
            return false;

        var reference = new DataSourceQueryReference { Query = new(name, scope, ns), QueryUid = draft.Uid };
        var latest = await queries.ResolveAsync(reference, ct);
        if (latest.Shape is null || latest.Definition.Selection.SourceUid != sourceUid || latest.Definition.Selection.Source != source)
            return false;
        var proposed = await queries.ReviewDefaultDefinitionAsync(scope, source, sourceUid, ct);
        if (proposed is not null && DataSourceQueryService.Digest(proposed) != latest.DefinitionDigest)
            return false;

        using var system = scopes.PushSystem();
        var publication = await ReadToolPublicationAsync(tool, ct);
        var ownerName = ManagedName(draft.Uid);
        if (publication is null || publication.DefinitionName != ownerName
            || publication.Metadata.Annotations.GetValueOrDefault("agentstration.io/query-managed") != draft.Uid.ToString("D")
            || publication.Definition is not RelayToolDefinitionProperties relay || RelayContract(relay) != latest.ContractDigest
            || relay.Bindings.OfType<LiteralToolArgumentBinding>().SingleOrDefault(binding => binding.Path == "/query")
                ?.Value.Deserialize<DataSourceQueryReference>(Json) != reference)
            return false;

        var owner = (await definitions.GetExactAsync(ownerName, ns, scope, ct))?.Value;
        return owner?.Uid == publication.DefinitionUid
            && owner.Metadata.Annotations.GetValueOrDefault("agentstration.io/query-managed") == draft.Uid.ToString("D")
            && owner.Definition is RelayToolDefinitionProperties { Enabled: false } current
            && current.Version == relay.Version && RelayContract(current) == latest.ContractDigest;
    }

    private async Task<ToolDefinitionVersionResource?> ReadToolPublicationAsync(ToolResource tool, CancellationToken ct)
    {
        if (tool.ScopeRef is not { } scope || tool.Definition.ExternalId is not { } name
            || tool.Name != AgentstrationToolProvider.ToolResourceName(name)
            || !tool.Definition.Metadata.TryGetValue("agentstration.toolPublicationUid", out var identity)
            || !identity.TryGetGuid(out var uid))
            return null;
        var publication = (await definitions.GetPublicationAsync(name, tool.Namespace, scope, ct))?.Value;
        return publication?.Uid == uid ? publication : null;
    }

    private static string? RelayContract(RelayToolDefinitionProperties? relay) =>
        relay?.Bindings.OfType<LiteralToolArgumentBinding>().SingleOrDefault(binding => binding.Path == "/contract")?.Value.GetString();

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
        await authorization.EnsurePermissionAsync(execution.RequireContext("data_source_context_required"), AuthorizationPermissions.ResourcesWrite, ct);
        var exposure = await SetExposureCoreAsync(query, enabled, updateToVersion, ct);
        var selection = query.Definition.Selection;
        if (selection.StorePublication is null)
            await SynchronizeToolSetAsync(query.ScopeRef!.Value, selection.SourceUid, selection.Source, ct);
        return exposure;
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
                var currentQuery = await queries.ResolveAsync(new() { Query = new(query.Name, scope, query.Namespace), QueryUid = query.Uid }, ct);
                await documents.EnsureSourceUseAsync(currentQuery.Definition.Selection, ct);
            }
            if (existing is not null && existing.Value.Definition.Enabled != enabled)
                await definitions.SetEnabledAsync(scope, name, query.Namespace, enabled, existing.ETag, ct);
            if (existing is not null)
            {
                var publications = await definitions.ListVersionsAsync(name, query.Namespace, scope, ct);
                if (enabled && publications.All(version => version.Definition.Version != existing.Value.Definition.Version))
                    await definitions.PublishAsync(scope, name, query.Namespace, existing.Value.Definition.Version, ct);
                await UpdateVisibilityAsync(scope, query.Namespace, publications, enabled, ct);
            }
            return await ExposureAsync(query, ct);
        }

        var reference = new DataSourceQueryReference { Query = new(query.Name, scope, query.Namespace), QueryUid = query.Uid };
        var selected = await queries.ResolveAsync(reference with { Version = updateToVersion }, ct);
        if (selected.Shape is null) throw DataSourceQueryService.Error("data_source_query_shape_unavailable");
        var relay = existing?.Value.Definition as RelayToolDefinitionProperties;
        var current = RelayContract(relay);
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

    private async Task<ResourceReference> PublishAsync(DataSourceQueryReference reference, PublishDataSourceQueryToolRequest request,
        bool managed, string? resolvedVersion, CancellationToken ct)
    {
        await authorization.EnsurePermissionAsync(execution.RequireContext("data_source_context_required"), AuthorizationPermissions.ResourcesWrite, ct);
        DataSourceQueryService.Name(request.Name);
        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Length > 200) throw DataSourceQueryService.Error("data_source_query_name_invalid");
        reference = reference with { Version = request.QueryVersion };
        var selected = await queries.ResolveAsync(reference with { Version = resolvedVersion ?? reference.Version }, ct);
        var scope = managed ? reference.Query.ScopeRef!.Value : execution.ConsumerScope;
        if (!managed && request.Name == ManagedName(reference.QueryUid))
            throw DataSourceQueryService.Error("data_source_query_tool_conflict");
        var ns = reference.Query.Namespace!.Value;
        var existing = await definitions.GetExactAsync(request.Name, ns, scope, ct);
        if (existing is not null && (!existing.Value.Metadata.Annotations.TryGetValue("agentstration.io/query-uid", out var owner)
            || owner != reference.QueryUid.ToString("D"))) throw DataSourceQueryService.Error("data_source_query_tool_conflict");
        if (selected.Definition.Snapshot is not null || request.Snapshot is not null)
        {
            if (managed || request.Snapshot is not { } offer || request.Acquisition is not null || reference.Version is null
                || request.Name != offer.Name || request.Version != offer.Version)
                throw DataSourceQueryService.Error("data_source_query_snapshot_tool");
            await queries.VerifyOfferAsync(selected, offer, ct);
        }
        // Verify the selected acquisition and query contract without physically executing a query.
        var selection = selected.Definition.Selection;
        var standalone = selection.StorePublication is not null;
        if (standalone && request.Acquisition is not null)
            throw DataSourceQueryService.Error("data_source_query_acquisition_not_applicable");
        if (request.Acquisition is not null)
            selection = selection with
            {
                Mode = DataSourceDocumentSelectionModes.Exact,
                AcquisitionId = request.Acquisition.Id,
                AcquisitionUid = request.Acquisition.Uid
            };
        _ = await documents.ResolveAsync(selection, ct);
        List<ToolArgumentBinding> bindings =
        [
            new LiteralToolArgumentBinding { Path = "/query", Value = JsonSerializer.SerializeToElement(reference, Json) },
            new LiteralToolArgumentBinding { Path = "/contract", Value = JsonSerializer.SerializeToElement(selected.ContractDigest) }
        ];
        if (managed)
            bindings.Add(new LiteralToolArgumentBinding { Path = "/followCompatible", Value = JsonSerializer.SerializeToElement(true) });

        if (request.Snapshot is not null)
            bindings.Add(new LiteralToolArgumentBinding { Path = "/offer", Value = JsonSerializer.SerializeToElement(request.Snapshot, Json) });
        else if (request.Acquisition is not null)
        {
            bindings.Add(new LiteralToolArgumentBinding { Path = "/acquisition", Value = JsonSerializer.SerializeToElement(request.Acquisition, Json) });
            bindings.Add(new LiteralToolArgumentBinding { Path = "/request/acquisitionId", Value = JsonSerializer.SerializeToElement(request.Acquisition.Id) });
        }
        else bindings.Add(new OmittedToolArgumentBinding { Path = "/acquisition" });
        if (standalone) bindings.Add(new OmittedToolArgumentBinding { Path = "/request/acquisitionId" });
        ToolRelayTarget target;
        if (request.Snapshot is not null) target = await native.ResolveSnapshotAsync(scope, ct);
        else if (managed) target = await native.ResolveGovernedAsync(scope, ct);
        else
        {
            var generic = await EnsureGenericAsync(scope, ns, ct);
            var tool = (await resources.GetExactAsync<ToolResource>(new(scope, ns, ToolResourceKinds.Tool, generic.Name), ct))!.Value;
            target = new() { Name = tool.Name, Namespace = ns, ScopeRef = scope, Uid = tool.Uid, Generation = tool.Generation };
        }
        var annotations = new Dictionary<string, string>
        {
            ["agentstration.io/query-uid"] = reference.QueryUid.ToString("D")
        };
        // A standalone selection uses the Store UID and has no Data Source owner or ToolSet.
        if (!standalone) annotations[SourceAnnotation] = selection.SourceUid.ToString("D");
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
                    Description = request.Snapshot is { } snapshot
                        ? SnapshotDescription(snapshot, selected.Definition.DisplayName)
                        : (standalone ? "Read a sealed publication from Store '"
                            : selection.Direct ? "Query the connected Data Source '" : "Read documents already acquired from Data Source '")
                        + selected.Definition.Selection.Source.Name
                        + "' using saved Query '" + selected.Definition.DisplayName + "' (" + reference.Query.Name + "). "
                        + "All caller inputs are optional. Call with {} on the first call. "
                        + (standalone ? "The Query selects the sealed publication. Omit request.acquisitionId. "
                            : selection.Direct ? "An initial call reads the connected source. Leave request.acquisitionId empty. "
                            : request.Acquisition is null ? "The server automatically selects the latest successful retained acquisition. request.acquisitionId is optional, only for an explicitly requested acquisition; otherwise omit it. "
                            : "The configured acquisition is selected automatically. ")
                        + "Authorization is handled by the platform; do not ask the user for credentials or technical UIDs. "
                        + (managed ? "Resolve the latest compatible published Query version at each initial call." : reference.Version is null
                        ? "Resolve the latest published Query version at each initial call." : "Use exact Query version " + reference.Version + ".")
                        + " request.pageSize is optional. For a next page use request.cursor from the previous result. The Query and selected data stay fixed throughout pagination.",
                    Target = target,
                    Bindings = bindings,
                    RequiresApproval = request.RequiresApproval
                }
            }, existing?.ETag, existing is null, ct);
        }
        catch (ToolDefinitionValidationException e) { throw new DataSourceValidationException(e.Code, "The Query Tool publication is invalid."); }
        if (!managed && !standalone && request.Snapshot is null)
            await SynchronizeToolSetAsync(scope, selection.SourceUid, selection.Source, ct);
        return new(AgentstrationToolProvider.ToolResourceName(ToolDefinitionService.VersionName(request.Name, request.Version)), scope, ns);
    }

    internal static DataSourceQueryReference? ReadQueryReference(ToolDefinitionVersionResource version)
    {
        if (version.Definition is not RelayToolDefinitionProperties relay) return null;
        var value = relay.Bindings.OfType<LiteralToolArgumentBinding>().FirstOrDefault(binding => binding.Path == "/query");
        try { return value?.Value.Deserialize<DataSourceQueryReference>(Json); }
        catch (JsonException) { return null; }
    }

    public async Task<IReadOnlyList<DataSourceQueryToolPublication>> ListAsync(ResourceScopeRef scope, Guid sourceUid, CancellationToken ct)
    {
        var queryValues = await queries.ListAsync(scope, sourceUid, ct);
        var ownedQueries = queryValues.ToDictionary(q => q.Value.Uid, q => q.Value);
        var versions = await DataSourceQueryService.ReadInventoryAsync(10000, (skip, take, token) =>
            resources.ListVisibleAsync<ToolDefinitionVersionResource>(scope, ToolResourceKinds.ToolDefinitionVersion, skip, take, token), ct);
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
                var query = ReadQueryReference(version);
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
                    Definition: new(version.DefinitionName, version.ScopeRef, version.Namespace), Managed: managed, Exposed: exposure?.Enabled ?? true)
                {
                    Snapshot = relay.Bindings.OfType<LiteralToolArgumentBinding>().SingleOrDefault(b => b.Path == "/offer")
                    ?.Value.Deserialize<DataSourceSnapshotTool>(Json)
                });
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
