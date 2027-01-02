using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;

namespace Agentstration.DataSources;

/// <summary>Owns independently published queries; execution delegates to governed acquisition access.</summary>
public sealed partial class DataSourceQueryService(IResourceStore resources, IResourceScopeOperations scopeOperations,
    IResourceAccessPolicyService policies, DataSourceDocumentAccessService documents,
    ICurrentRequestContext current, IRequestContextScopeFactory scopes, IAuthorizationService authorization,
    IDataSourceDocumentCursorProtector protector, TimeProvider clock, ISecurityAuditWriter audit, IDataSourceQueryProfile profile,
    DataSourceContentOptions? contentOptions = null, IDataSourceSnapshotGateway? snapshots = null, IResourceLifecycleStore? lifecycle = null)
{
    private readonly DataSourceContentOptions limits = contentOptions ?? new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> publicationGates = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly DataSourceExecutionContext execution = new(current, scopes);
    private sealed record Continuation(string Format, string ReferenceHash, DataSourceQueryReference Exact,
        Guid VersionUid, string DefinitionDigest, string InnerCursor, JsonElement? EffectiveQuery = null, SnapshotReceipt? Snapshot = null);

    public async Task<IReadOnlyList<StoredResource<DataSourceQueryResource>>> ListAsync(ResourceScopeRef scope,
        Guid sourceUid, CancellationToken ct)
    {
        await ReadPermissionAsync(ct);
        var values = await ReadInventoryAsync(1000, (skip, take, token) =>
            resources.ListVisibleAsync<DataSourceQueryResource>(scope, DataSourceResourceKinds.DataSourceQuery, skip, take, token), ct);
        return values.Where(v => v.Value.Definition.Selection.SourceUid == sourceUid).ToArray();
    }

    internal static async Task<IReadOnlyList<StoredResource<T>>> ReadInventoryAsync<T>(
        int limit, Func<int, int, CancellationToken, Task<IReadOnlyList<StoredResource<T>>>> readPage,
        CancellationToken ct, Func<Exception>? limitError = null)
        where T : Resource
    {
        // Both stores cap a page at 1000. Probe one extra row before filtering the inventory by owner.
        const int pageSize = 1000;
        var values = new List<StoredResource<T>>();
        while (true)
        {
            var remaining = limit - values.Count;
            var take = remaining >= pageSize ? pageSize : remaining + 1;
            var page = await readPage(values.Count, take, ct);
            if (page.Count > remaining) throw limitError?.Invoke() ?? Error("data_source_query_inventory_limit");
            values.AddRange(page);
            if (page.Count < take) return values;
        }
    }

    public async Task<StoredResource<DataSourceQueryResource>> GetAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct)
    {
        await ReadPermissionAsync(ct);
        return await resources.GetExactAsync<DataSourceQueryResource>(new(scope, ns, DataSourceResourceKinds.DataSourceQuery, name), ct)
            ?? throw Error("data_source_query_not_found");
    }

    public Task<StoredResource<DataSourceQueryResource>> CreateAsync(DataSourceQueryResource desired, CancellationToken ct) =>
        CreateAsync(desired, managed: false, ct);

    private async Task<StoredResource<DataSourceQueryResource>> CreateAsync(DataSourceQueryResource desired, bool managed, CancellationToken ct)
    {
        await WritePermissionAsync(ct);
        var scope = desired.ScopeRef ?? execution.ConsumerScope;
        var definition = Normalize(desired.Definition);
        var value = desired with { ScopeRef = scope, Uid = Guid.NewGuid(), Generation = 1, Definition = definition };
        if (value.Metadata is null || value.Kind != DataSourceResourceKinds.DataSourceQuery || value.ApiVersion != ResourceApiVersions.CoreV1)
            throw Error("data_source_query_invalid");
        Name(value.Name);
        if (!managed && value.Name == DefaultName(definition.Selection.SourceUid)) throw Error("data_source_query_name_invalid");
        var saved = await scopeOperations.WriteAsync(value, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            if (scope != definition.Selection.AcquisitionScope) throw Error("data_source_query_scope_invalid");
            await ValidateDraftAsync(definition, token);
            return await resources.PutExactAsync(scope, value, null, true, token);
        }, ct);
        await AuditAsync(SecurityAuditActions.DataSourceQueryCreated, scope, ct);
        return saved;
    }

    public Task<StoredResource<DataSourceQueryResource>> UpdateAsync(ResourceScopeRef scope, ResourceNamespace ns,
        string name, DataSourceQueryProperties definition, string? etag, CancellationToken ct) =>
        UpdateAsync(scope, ns, name, definition, etag, false, ct);

    private async Task<StoredResource<DataSourceQueryResource>> UpdateAsync(ResourceScopeRef scope, ResourceNamespace ns,
        string name, DataSourceQueryProperties definition, string? etag, bool managed, CancellationToken ct)
    {
        await WritePermissionAsync(ct);
        var previous = await GetAsync(scope, ns, name, ct);
        definition = Normalize(definition);
        var old = previous.Value.Definition.Selection;
        if (!managed && name == DefaultName(old.SourceUid)) throw Error("data_source_query_managed");
        if (definition.Selection.Source != old.Source || definition.Selection.SourceUid != old.SourceUid
            || definition.Selection.AcquisitionScope != old.AcquisitionScope) throw Error("data_source_query_source_immutable");
        var saved = await scopeOperations.WriteAsync(previous.Value, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            if (definition.Enabled) await ValidateDraftAsync(definition, token);
            return await resources.PutExactAsync(scope, previous.Value with
            { Definition = definition, Generation = checked(previous.Value.Generation + 1) }, etag, false, token);
        }, ct);
        await AuditAsync(SecurityAuditActions.DataSourceQueryUpdated, scope, ct);
        return saved;
    }

    public async Task<IReadOnlyList<DataSourceQueryVersionResource>> VersionsAsync(ResourceScopeRef scope,
        ResourceNamespace ns, string name, CancellationToken ct, bool selectable = false)
    {
        var owner = await GetAsync(scope, ns, name, ct);
        return selectable ? await ListedVersionsAsync(owner.Value, ct) : await VersionsAsync(owner.Value, ct);
    }

    private async Task<IReadOnlyList<DataSourceQueryVersionResource>> ListedVersionsAsync(DataSourceQueryResource owner, CancellationToken ct)
    {
        if (lifecycle is null) return await VersionsAsync(owner, ct);
        if ((await lifecycle.FindUnlistedAsync([owner.Uid], ct)).Contains(owner.Uid)) return [];

        var versions = await VersionsAsync(owner, ct);
        var unlisted = await lifecycle.FindUnlistedAsync(versions.Select(version => version.Uid).ToArray(), ct);
        return versions.Where(version => !unlisted.Contains(version.Uid)).ToArray();
    }

    private async Task<IReadOnlyList<DataSourceQueryVersionResource>> VersionsAsync(DataSourceQueryResource owner, CancellationToken ct)
    {
        using var authorizedVersions = scopes.PushSystem();
        var values = await ReadInventoryAsync(10000, (skip, take, token) =>
            resources.ListExactAsync<DataSourceQueryVersionResource>(owner.ScopeRef!.Value,
                DataSourceResourceKinds.DataSourceQueryVersion, skip, take, token), ct);
        return values.Select(v => v.Value).Where(v => v.QueryUid == owner.Uid && v.Namespace == owner.Namespace && v.QueryName == owner.Name)
            .OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.QueryGeneration).ThenByDescending(v => v.Name, StringComparer.Ordinal).ToArray();
    }

    public async Task<DataSourceQueryVersionResource> PublishAsync(ResourceScopeRef scope, ResourceNamespace ns,
        string name, string version, string? etag, CancellationToken ct)
    {
        await WritePermissionAsync(ct);
        var owner = await GetAsync(scope, ns, name, ct);
        var gate = publicationGates.GetOrAdd(owner.Value.Uid, _ => new(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var result = await PublishCoreAsync(scope, ns, name, version, etag, ct);
            await AuditAsync(SecurityAuditActions.DataSourceQueryPublished, scope, ct);
            return result;
        }
        finally { gate.Release(); }
    }
    private async Task<DataSourceQueryVersionResource> PublishCoreAsync(ResourceScopeRef scope, ResourceNamespace ns,
        string name, string version, string? etag, CancellationToken ct)
    {
        Version(version);
        var draft = await GetAsync(scope, ns, name, ct);
        if (etag is null || etag != draft.ETag) throw new ResourceConcurrencyException("Reload the Query draft before publication.");
        return await scopeOperations.WriteAsync(draft.Value, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            if (!draft.Value.Definition.Enabled) throw Error("data_source_query_disabled");
            var model = await documents.ResolveAsync(draft.Value.Definition.Selection, token);
            var shape = DescribeShape(draft.Value.Definition, model.Documents);
            if (draft.Value.Definition.Snapshot is not null && shape is not { GroupSchema: null })
                throw Error("data_source_query_snapshot_contract");
            var existing = await resources.GetExactAsync<DataSourceQueryVersionResource>(new(scope, ns,
                DataSourceResourceKinds.DataSourceQueryVersion, VersionName(name, version)), token);
            if (existing is not null)
            {
                if (existing.Value.QueryUid == draft.Value.Uid && existing.Value.DefinitionDigest == Digest(draft.Value.Definition)) return existing.Value;
                throw Error("data_source_query_version_immutable");
            }
            // Take the same draft ETag immediately before publishing; publication snapshots never follow later draft edits.
            var latest = await resources.GetExactAsync<DataSourceQueryResource>(new(scope, ns, DataSourceResourceKinds.DataSourceQuery, name), token);
            if (latest?.ETag != etag) throw new ResourceConcurrencyException("The Query draft changed during publication.");
            var previous = await VersionsAsync(draft.Value, token);
            var now = clock.GetUtcNow();
            if (previous.Count > 0 && now <= previous[0].PublishedAt) now = previous[0].PublishedAt.AddTicks(1);
            var published = new DataSourceQueryVersionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceQueryVersion,
                Metadata = new() { Name = VersionName(name, version), Namespace = ns },
                ScopeRef = scope,
                Generation = 1,
                QueryUid = draft.Value.Uid,
                QueryName = name,
                QueryGeneration = draft.Value.Generation,
                Version = version,
                Definition = draft.Value.Definition,
                ContractDigest = Contract(draft.Value.Definition),
                DefinitionDigest = Digest(draft.Value.Definition),
                PublishedAt = now,
                Shape = shape
            };
            return (await resources.CreateImmutableAsync(published, token)).Value;
        }, ct);
    }

    public Task<DataSourceQueryVersionResource> ResolveAsync(DataSourceQueryReference reference, CancellationToken ct) =>
        ResolveAsync(reference, null, ct);

    public async Task<DataSourceQueryVersionResource> ResolveAsync(DataSourceQueryReference reference, string? compatibleContract, CancellationToken ct)
    {
        if (reference.Query?.ScopeRef is not { } scope || reference.Query.Namespace is not { } ns || reference.QueryUid == Guid.Empty)
            throw Error("data_source_query_reference_invalid");
        var owner = (await GetAsync(scope, ns, reference.Query.Name, ct)).Value;
        if (owner.Uid != reference.QueryUid || !owner.Definition.Enabled) throw Error("data_source_query_unavailable");
        if (scope != execution.ConsumerScope)
        {
            var decision = await policies.EvaluateAsync(new(owner.Uid, scope, ns, owner.Kind, owner.Generation),
                execution.ConsumerScope, ResourceAccessAction.Use, ct);
            if (!decision.Allowed) throw Error("data_source_query_access_denied");
        }
        return await SelectPublicationAsync(owner, reference.Version, compatibleContract, ct);
    }

    // Shared metadata selection for invocation and family-owned graph extraction. No content access.
    internal async Task<DataSourceQueryVersionResource> SelectPublicationAsync(DataSourceQueryResource owner, string? selectedVersion,
        string? compatibleContract, CancellationToken ct)
    {
        var scope = owner.ScopeRef!.Value;
        var ns = owner.Namespace;
        DataSourceQueryVersionResource? version;
        if (selectedVersion is { } selected)
        {
            Version(selected);
            using var authorizedVersion = scopes.PushSystem();
            version = (await resources.GetExactAsync<DataSourceQueryVersionResource>(new(scope, ns,
                DataSourceResourceKinds.DataSourceQueryVersion, VersionName(owner.Name, selected)), ct))?.Value;
        }
        else version = (await ListedVersionsAsync(owner, ct)).FirstOrDefault(item => compatibleContract is null || item.ContractDigest == compatibleContract);
        if (version is null || version.QueryUid != owner.Uid || version.QueryName != owner.Name || version.Namespace != ns
            || version.DefinitionDigest != Digest(version.Definition) || version.ContractDigest != Contract(version.Definition))
            throw Error("data_source_query_version_unavailable");
        return version;
    }

    private async Task ValidateDraftAsync(DataSourceQueryProperties definition, CancellationToken ct)
    {
        var description = await documents.ResolveAsync(definition.Selection, ct);
        if (definition.Fields is not null) _ = DescribeShape(definition, description.Documents);
    }

    private DataSourceQueryShape? DescribeShape(DataSourceQueryProperties definition, Agentstration.Storage.Contracts.StorageDocumentDescription model) =>
        definition.Selection.Contract.Profile.Id == "odata/4.01" ? profile.Describe(definition, model)
            : definition.Fields is null ? null : throw Error("data_source_query_invalid");

    public Task<DataSourceDocumentDescription> AuthoringSourceAsync(ResourceReference source, Guid sourceUid, ResourceScopeRef scope,
        string? acquisitionId, CancellationToken ct) => documents.AuthoringSourceAsync(source, sourceUid, scope, acquisitionId, ct);

    public async Task<JsonElement> DescribeRecordSchemaAsync(ResourceReference source, Guid sourceUid, ResourceScopeRef scope, CancellationToken ct)
    {
        var description = await documents.DescribeSourceModelAsync(source, sourceUid, scope, ct);
        var definition = new DataSourceQueryProperties
        {
            DisplayName = source.Name,
            Selection = description.Selection,
            Query = JsonSerializer.SerializeToElement(new { })
        };
        return (DescribeShape(definition, description.Documents) ?? throw Error("data_source_query_invalid")).MaterializedSchema;
    }

    public async Task<DataSourceQueryPreview> PreviewAsync(DataSourceQueryPreviewRequest request, CancellationToken ct)
    {
        var definition = Normalize(request.Definition);
        var description = await documents.ResolveAsync(definition.Selection, request.Execution?.AcquisitionId, ct);
        var shape = DescribeShape(definition, description.Documents) ?? throw Error("data_source_query_invalid");
        if (request.Execution is null) return new(shape, null, shape.Query);
        if (request.Execution.Cursor is not null) throw Error("data_source_query_cursor_invalid");
        if (definition.Snapshot is not null || HasSnapshotArguments(request.Execution))
            throw Error("data_source_query_snapshot_publication_required");
        var effective = profile.Apply(definition, shape, request.Execution);
        var result = await documents.QueryAsync(description.Selection, new()
        {
            Query = effective,
            Profile = description.Selection.Contract.Profile,
            PageSize = request.Execution.PageSize
        }, ct);
        return new(shape, result with { NextCursor = null }, effective);
    }

    public Task<DataSourceQueryExecutionResult> ExecuteAsync(DataSourceQueryReference reference,
        DataSourceQueryExecutionRequest request, string? expectedContract, DataSourceQueryAcquisitionPin? acquisition, CancellationToken ct) =>
        ExecuteAsync(reference, request, expectedContract, acquisition, false, ct);

    public Task<DataSourceQueryExecutionResult> ExecuteAsync(DataSourceQueryReference reference,
        DataSourceQueryExecutionRequest request, string? expectedContract, DataSourceQueryAcquisitionPin? acquisition, bool followCompatible, CancellationToken ct) =>
        ExecuteAsync(reference, request, expectedContract, acquisition, followCompatible, null, ct);

    public async Task<DataSourceQueryExecutionResult> ExecuteAsync(DataSourceQueryReference reference,
        DataSourceQueryExecutionRequest request, string? expectedContract, DataSourceQueryAcquisitionPin? acquisition, bool followCompatible,
        Guid? contextPreparationId, CancellationToken ct,
        DataSourceSnapshotTool? tool = null, SnapshotCaller? caller = null, bool throughTool = false,
        Func<ExecutionCausalEvidenceKind, string, CancellationToken, Task>? observePreparation = null)
    {
        await authorization.EnsurePermissionAsync(execution.RequireContext("data_source_context_required"), AuthorizationPermissions.RunsExecute, ct);
        DataSourceQueryVersionResource version;
        string? innerCursor = null;
        JsonElement? effective = null;
        SnapshotReceipt? receipt = null;
        var referenceHash = tool is null && caller is null
            ? Digest(new { reference, expectedContract, acquisition })
            : Digest(new { reference, expectedContract, acquisition, tool, caller });
        if (request.Cursor is { } cursor)
        {
            if (HasSnapshotArguments(request) || cursor.Length < 1 || cursor.Length > limits.NamedQueryMaximumCursorCharacters || request.PageSize is not null || request.Filters is not null || request.Orderby is not null
                || request.AcquisitionId is not null && request.AcquisitionId != acquisition?.Id) throw Error("data_source_query_cursor_invalid");
            Continuation continuation;
            try { continuation = JsonSerializer.Deserialize<Continuation>(protector.Unprotect(cursor), Json) ?? throw new JsonException(); }
            catch (Exception e) when (e is not OperationCanceledException) { throw Error("data_source_query_cursor_invalid"); }
            if (continuation.Format != "query/v1" || continuation.ReferenceHash != referenceHash || continuation.Exact is null
                || string.IsNullOrEmpty(continuation.InnerCursor)) throw Error("data_source_query_cursor_invalid");
            version = await ResolveAsync(continuation.Exact, ct);
            if (version.Uid != continuation.VersionUid || version.DefinitionDigest != continuation.DefinitionDigest)
                throw Error("data_source_query_cursor_invalid");
            innerCursor = continuation.InnerCursor;
            effective = continuation.EffectiveQuery;
            receipt = continuation.Snapshot;
        }
        else version = await ResolveAsync(reference, followCompatible ? expectedContract : null, ct);
        if (version.Definition.Snapshot is not null)
        {
            if (throughTool && tool is null || acquisition is not null || request.AcquisitionId is not null || contextPreparationId is not null
                || (innerCursor is null) != (receipt is null) || (caller is null) != (tool is null))
                throw Error("data_source_query_snapshot_selection");
            return await ExecuteSnapshotAsync(reference, request, expectedContract, version, tool, caller, receipt,
                referenceHash, innerCursor, effective, ct);
        }
        if (HasSnapshotArguments(request) || receipt is not null || tool is not null)
            throw Error("data_source_query_snapshot_not_applicable");
        if (expectedContract is not null && version.ContractDigest != expectedContract) throw Error("data_source_query_contract_mismatch");
        var selection = version.Definition.Selection;
        if (acquisition is not null)
        {
            if (selection.StorePublication is not null || selection.Direct) throw Error("data_source_query_acquisition_not_applicable");
            if (request.AcquisitionId is not null && request.AcquisitionId != acquisition.Id) throw Error("data_source_document_acquisition_mismatch");
            selection = selection with { Mode = DataSourceDocumentSelectionModes.Exact, AcquisitionId = acquisition.Id, AcquisitionUid = acquisition.Uid };
        }
        effective ??= innerCursor is null ? profile.Apply(version.Definition, version.Shape, request) : null;
        var result = await documents.QueryAsync(selection, new()
        {
            Profile = selection.Contract.Profile,
            Query = innerCursor is null ? effective : null,
            PageSize = innerCursor is null ? request.PageSize : null,
            AcquisitionId = request.AcquisitionId,
            Cursor = innerCursor
        }, contextPreparationId, ct, observePreparation);
        var exact = reference with { Version = version.Version };
        var next = result.NextCursor is null ? null : protector.Protect(JsonSerializer.Serialize(new Continuation("query/v1",
            referenceHash, exact, version.Uid, version.DefinitionDigest, result.NextCursor, effective), Json));
        await AuditAsync(SecurityAuditActions.DataSourceQueryExecuted, execution.ConsumerScope, ct);
        return new(exact, version.Uid, version.DefinitionDigest, version.ContractDigest,
            result with { NextCursor = null }, next)
        { EffectiveQuery = effective };
    }

    private Task WritePermissionAsync(CancellationToken ct) => authorization.EnsurePermissionAsync(execution.RequireContext("data_source_context_required"), AuthorizationPermissions.ResourcesWrite, ct);
    private Task AuditAsync(string action, ResourceScopeRef scope, CancellationToken ct) => audit.WriteAsync(new(action,
        TenantId: scope.Kind == ResourceScopeKind.Tenant ? scope.TargetId : null,
        WorkspaceId: scope.Kind == ResourceScopeKind.Workspace ? scope.TargetId : null), ct);
    private Task ReadPermissionAsync(CancellationToken ct) => authorization.EnsurePermissionAsync(
        execution.RequireContext("data_source_context_required"), AuthorizationPermissions.ResourcesRead, ct);
    private static DataSourceQueryProperties Normalize(DataSourceQueryProperties value)
    {
        if (value is null || value.Selection?.Contract?.Profile is null || string.IsNullOrWhiteSpace(value.DisplayName) || value.DisplayName.Length > 200
            || value.Query.ValueKind != JsonValueKind.Object || JsonSerializer.SerializeToUtf8Bytes(value.Query).Length > 8192)
            throw Error("data_source_query_invalid");
        ValidateSnapshotPolicy(value);
        return value with
        {
            Query = value.Query.Clone(),
            Selection = value.Selection with
            {
                Mode = DataSourceDocumentSelectionModes.Latest,
                AcquisitionId = null,
                AcquisitionUid = null,
                PreferCompatibleModel = (value.Selection.PreferCompatibleModel || value.Fields is not null) && !value.Selection.Direct
            }
        };
    }
    internal static string Contract(DataSourceQueryProperties value)
    {
        if (value.Snapshot is not null)
            return Digest(new { Query = Contract(value with { Snapshot = null }), value.Snapshot });
        // Filter/order/paging change values, not the exposed result shape. Unknown profile options remain conservative.
        var shape = value.Query.EnumerateObject().Where(p => value.Selection.Contract.Profile.Id != "odata/4.01"
            || p.Name is not ("$filter" or "$orderby" or "$top" or "$skip"))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Name, p => p.Value);
        var contract = new { value.Selection.Source, value.Selection.SourceUid, value.Selection.AcquisitionScope, value.Selection.Contract, shape };
        if (value.Fields is not null || value.Selection.Direct || value.Selection.PreferCompatibleModel)
            return Digest(new
            {
                contract,
                value.Fields,
                value.Selection.Direct,
                value.Selection.PreferCompatibleModel,
                value.Selection.StorePublication,
                value.Selection.ReadModelRevisionUid
            });
        if (value.Selection.StorePublication is { } standalone)
            return Digest(new { Contract = contract, standalone, value.Selection.ReadModelRevisionUid });
        return value.Selection.ReadModelRevisionUid is { } readModel
            ? Digest(new { Contract = contract, ReadModelRevisionUid = readModel })
            : Digest(contract);
    }
    internal static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
    private static string VersionName(string name, string version) => DataSourceSnapshotPolicy.VersionName(name, version);
    private static void Version(string version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Length > 32 || version.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-'))
            throw Error("data_source_query_version_invalid");
    }
    internal static void Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || !char.IsAsciiLetterOrDigit(name[0])
            || name.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not '.' and not '-'))
            throw Error("data_source_query_name_invalid");
    }
    internal static DataSourceValidationException Error(string code) => new(code, "The Data Source Query is unavailable or invalid.");
}
