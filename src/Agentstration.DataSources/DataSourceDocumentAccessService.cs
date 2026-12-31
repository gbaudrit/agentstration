using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.DataSources;

/// <summary>Queries exact retained acquisition evidence, including the first acquisition chosen by a dynamic request.</summary>
public sealed partial class DataSourceDocumentAccessService(DataSourceAcquisitionService acquisitions,
    DataSourceManagementService sources, IResourceStore store,
    ICurrentRequestContext current, IRequestContextScopeFactory scopes, IAuthorizationService authorization,
    DescendantResourceUseAuthorizer useAuthorizer, IOperationalTopologyProvisioner topology,
    IDataSourceDocumentCursorProtector protector, TimeProvider clock,
    IStorePublicationQuery? structured = null, DataSourceDatasetCompositionService? compositions = null,
    DataSourceDatasetAcquisitionService? datasets = null, IDataSourceQueryProfile? queryProfile = null,
    DataSourceContentOptions? contentOptions = null)
{
    private readonly DataSourceContentOptions documentOptions = contentOptions ?? new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly DataSourceExecutionContext execution = new(current, scopes);

    private sealed record Stream(Guid WorkspaceId, Guid TenantId);
    private sealed record CursorState(DataSourceDocumentSelection Selection, string SelectorHash,
        Guid Principal, Guid Tenant, Guid Workspace, string Consumer, DateTimeOffset Expires,
        string LeaseId, StorageDocumentQuery Query);
    private sealed record MaterializedPageReceipt(DataSourceDocumentSelection Selection, Guid Principal, Guid Tenant,
        Guid Workspace, string Consumer, string PublicationId, StorageDocumentQuery Query);

    public async Task<DataSourceDocumentDescription> DescribeAsync(ResourceNamespace ns, string id, CancellationToken ct)
    {
        var acquisition = (await acquisitions.GetAsync(ns, id, ct)).Value;
        var retained = StructuredPublication(acquisition);
        var description = await StructuredDescriptionAsync(acquisition, retained, ct);
        var profile = description.QueryProfiles.FirstOrDefault() ?? throw Error("data_source_document_contract_mismatch");
        var selection = Selection(acquisition, StructuredContract(description, profile));
        _ = await AuthorizeAsync(selection, ct);
        return new(selection, acquisition.Name, acquisition.Uid, retained.PublicationId, description);
    }

    public async Task<DataSourceDocumentQueryResult> QueryAcquisitionAsync(ResourceNamespace ns, string id,
        DataSourceDocumentQueryRequest request, CancellationToken ct) =>
        await QueryAsync((await DescribeAsync(ns, id, ct)).Selection, request, ct);

    public Task<DataSourceDocumentDescription> ResolveAsync(DataSourceDocumentSelection selection, CancellationToken ct) =>
        ResolveAsync(selection, null, ct);

    internal async Task<DataSourceDocumentDescription> ResolveAsync(DataSourceDocumentSelection selection,
        string? previewAcquisitionId, CancellationToken ct)
    {
        var caller = await RequireReadAsync(ct);
        if (selection.StorePublication is { } standalone)
        {
            if (selection.Direct || previewAcquisitionId is not null) throw Error("data_source_query_acquisition_not_applicable");
            return await DescribeStandaloneAsync(selection, standalone, ct);
        }
        var (source, workspace) = await AuthorizeSourceAsync(selection, caller, ct);
        if (selection.Direct) return await ResolveDirectAsync(source, selection, ct);

        var acquisitionSelection = previewAcquisitionId is null ? selection : selection with
        {
            Mode = DataSourceDocumentSelectionModes.Latest,
            AcquisitionId = null,
            AcquisitionUid = null
        };
        DataSourceAcquisitionResource acquisition;
        try { acquisition = await ResolveAcquisitionAsync(acquisitionSelection, previewAcquisitionId, workspace, ct); }
        catch (DataSourceValidationException exception) when (exception.Code == "data_source_document_acquisition_unavailable"
            && previewAcquisitionId is null && selection.Mode == DataSourceDocumentSelectionModes.Latest && selection.PreferCompatibleModel
            && source.Definition.Dataset?.Structured is not null)
        {
            var model = await DescribeSourceModelAsync(source, selection, ct);
            EnsureStructuredContract(selection, model.Documents);
            return model;
        }
        var retained = StructuredPublication(acquisition);
        var capabilities = await StructuredDescriptionAsync(acquisition, retained, ct, selection.ReadModelRevisionUid);
        EnsureStructuredContract(selection, capabilities);
        if (previewAcquisitionId is not null)
            selection = selection with { Mode = DataSourceDocumentSelectionModes.Exact, AcquisitionId = acquisition.Name, AcquisitionUid = acquisition.Uid };
        return new(selection, acquisition.Name, acquisition.Uid, retained.PublicationId, capabilities);
    }

    public Task<DataSourceDocumentQueryResult> QueryAsync(DataSourceDocumentSelection selection,
        DataSourceDocumentQueryRequest request, CancellationToken ct) => QueryAsync(selection, request, null, ct);

    internal async Task<DataSourceDocumentQueryResult> QueryAsync(DataSourceDocumentSelection selection,
        DataSourceDocumentQueryRequest request, Guid? contextPreparationId, CancellationToken ct,
        Func<ExecutionCausalEvidenceKind, string, CancellationToken, Task>? observePreparation = null,
        bool capturePage = false)
    {
        var caller = await RequireReadAsync(ct);
        await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, ct);
        if (selection.StorePublication is { } standalone)
        {
            if (selection.Direct) throw Error("store_query_selection_invalid");
            return await QueryStandaloneAsync(selection, standalone, request, caller, ct, capturePage: capturePage);
        }
        var (source, workspace) = await AuthorizeSourceAsync(selection, caller, ct);
        if (selection.Direct) return await QueryDirectAsync(source, selection, request, caller, ct);
        CursorState session;
        DataSourceAcquisitionResource acquisition;
        if (request.Cursor is { } cursor)
        {
            if (cursor.Length < 1 || cursor.Length > documentOptions.DocumentQueryMaximumCursorCharacters || request.Query is not null || request.PageSize is not null
                || request.AcquisitionId is not null && (selection.Mode != DataSourceDocumentSelectionModes.Exact
                    || request.AcquisitionId != selection.AcquisitionId)) throw Error("data_source_document_cursor_parameters");
            try { session = JsonSerializer.Deserialize<CursorState>(protector.Unprotect(cursor), Json) ?? throw Error("data_source_document_cursor_invalid"); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { throw Error("data_source_document_cursor_invalid"); }
            if (session.Selection is null || session.Query is null || string.IsNullOrWhiteSpace(session.LeaseId)
                || session.Principal != caller.PrincipalId || session.Tenant != caller.TenantId || session.Workspace != caller.WorkspaceId
                || session.Consumer != execution.ConsumerScope.Value || session.SelectorHash != Hash(selection)
                || request.Profile is not null && request.Profile != selection.Contract.Profile)
                throw Error("data_source_document_cursor_invalid");
            if (session.Expires <= clock.GetUtcNow()) throw Error("data_source_document_cursor_expired");
            acquisition = await ResolveAcquisitionAsync(session.Selection, null, workspace, ct);
            if (contextPreparationId.HasValue && source.Definition.Dataset?.Lifecycle is { } policy
                && !IsCurrentInput(acquisition, source, policy))
                throw Error("data_source_document_acquisition_unavailable");
            if (!acquisition.ProjectionLeases.TryGetValue(session.LeaseId, out var expiry) || expiry < session.Expires)
                throw Error("data_source_document_cursor_expired");
        }
        else
        {
            if (request.Profile != selection.Contract.Profile || request.Query is not { ValueKind: JsonValueKind.Object } query
                || JsonSerializer.SerializeToUtf8Bytes(query).Length > documentOptions.DocumentQueryMaximumBytes || request.PageSize is < 1)
                throw Error("data_source_document_query_invalid");
            acquisition = contextPreparationId is { } preparation && source.Definition.Dataset?.Lifecycle is { } policy
                ? await ResolveContextInputAsync(source, policy, selection, request.AcquisitionId, workspace, preparation, observePreparation, ct)
                : await ResolveAcquisitionAsync(selection, request.AcquisitionId, workspace, ct);
            var capabilities = await DescribeSelectedAsync(acquisition, selection, ct);
            var size = request.PageSize ?? Math.Min(documentOptions.DocumentQueryDefaultPageSize, capabilities.Policy.MaximumPageSize);
            if (!capabilities.Policy.Query || !capabilities.QueryProfiles.Contains(selection.Contract.Profile)
                || size > capabilities.Policy.MaximumPageSize) throw Error("data_source_document_query_invalid");
            var exact = selection with { Mode = DataSourceDocumentSelectionModes.Exact, AcquisitionId = acquisition.Name, AcquisitionUid = acquisition.Uid };
            session = new(exact, Hash(selection), caller.PrincipalId, caller.TenantId, caller.WorkspaceId,
                execution.ConsumerScope.Value, clock.GetUtcNow().Add(documentOptions.DocumentQueryCursorLifetime), "document-query-" + Guid.NewGuid().ToString("N"),
                new(Guid.NewGuid().ToString("N"), request.Profile!, query.Clone(), size));
            await ChangeLeaseAsync(acquisition, session.LeaseId, session.Expires, false, ct);
        }
        try
        {
            var (publicationId, page, lineage) = await QuerySelectedAsync(acquisition, selection,
                session.Query with { RequestId = Guid.NewGuid().ToString("N") }, ct);
            if (page.Documents.Any(document => !lineage.ContainsKey(document.Id)))
                throw Error("data_source_document_result_outside");
            var next = page.Cursor is null ? null : protector.Protect(JsonSerializer.Serialize(session with
            { Query = session.Query with { Cursor = page.Cursor } }, Json));
            if (next?.Length > documentOptions.DocumentQueryMaximumCursorCharacters) throw Error("data_source_document_cursor_limit");
            if (next is null) await ChangeLeaseAsync(acquisition, session.LeaseId, session.Expires, true, ct);
            if (observePreparation is not null && (contextPreparationId is not { } preparation
                || !IsOwnedPreparation(acquisition, preparation, caller)))
                await observePreparation(ExecutionCausalEvidenceKind.ReusedPreparation, acquisition.FlowRunId, ct);
            return new(acquisition.Name, acquisition.Uid, publicationId, selection.Contract,
                page with { Cursor = null }, next, next is null ? null : session.Expires)
            {
                ArtifactId = acquisition.Manifest?.Artifacts.Count == 1 ? acquisition.Manifest.Artifacts[0].ArtifactId : null,
                MaterializedPageEvidence = capturePage
                    ? protector.Protect(JsonSerializer.Serialize(new MaterializedPageReceipt(session.Selection,
                        session.Principal, session.Tenant, session.Workspace, session.Consumer, publicationId, session.Query), Json)) : null,
                Records = page.Documents.Select(document => lineage[document.Id]).ToArray()
            };
        }
        catch
        {
            try { await ChangeLeaseAsync(acquisition, session.LeaseId, session.Expires, true, ct); }
            catch (Exception exception) when (exception is ResourceConcurrencyException or DataSourceValidationException) { }
            throw;
        }
    }

    /// <summary>Reads the exact page while its publication is retained. The Run retains the sealed receipt independently of pagination.</summary>
    public async Task<DataSourceDocumentQueryResult> ReadMaterializedPageAsync(DataSourceDocumentSelection selection,
        string proof, CancellationToken ct)
    {
        if (selection.Direct || selection.StorePublication is not null ||
            proof.Length < 1 || proof.Length > documentOptions.DocumentQueryMaximumCursorCharacters)
            throw Error("data_source_document_cursor_invalid");
        var caller = await RequireReadAsync(ct);
        await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, ct);
        var (_, workspace) = await AuthorizeSourceAsync(selection, caller, ct);
        MaterializedPageReceipt? receipt;
        try { receipt = JsonSerializer.Deserialize<MaterializedPageReceipt>(protector.Unprotect(proof), Json); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { throw Error("data_source_document_cursor_invalid"); }
        if (receipt is not
            {
                Selection:
                {
                    Mode: DataSourceDocumentSelectionModes.Exact,
                    AcquisitionId.Length: > 0 and <= 128, AcquisitionUid: { } acquisitionUid
                } exact, Query: not null
            } ||
            acquisitionUid == Guid.Empty ||
            receipt.Principal != caller.PrincipalId || receipt.Tenant != caller.TenantId || receipt.Workspace != caller.WorkspaceId ||
            receipt.Consumer != execution.ConsumerScope.Value ||
            exact != (selection with { Mode = DataSourceDocumentSelectionModes.Exact, AcquisitionId = exact.AcquisitionId, AcquisitionUid = acquisitionUid }) ||
            selection.Mode == DataSourceDocumentSelectionModes.Exact && (selection.AcquisitionId != exact.AcquisitionId || selection.AcquisitionUid != exact.AcquisitionUid))
            throw Error("data_source_document_cursor_invalid");

        var acquisition = await ResolveAcquisitionAsync(exact, null, workspace, ct);
        var (publicationId, documents, lineage) = await QuerySelectedAsync(acquisition, exact,
            receipt.Query with { RequestId = Guid.NewGuid().ToString("N") }, ct);
        if (publicationId != receipt.PublicationId || documents.Documents.Any(document => !lineage.ContainsKey(document.Id)))
            throw Error("data_source_document_result_outside");
        return new(acquisition.Name, acquisition.Uid, publicationId, selection.Contract, documents with { Cursor = null });
    }

    public async Task EnsureSourceUseAsync(DataSourceDocumentSelection selection, CancellationToken ct)
    {
        if (selection.StorePublication is not null)
            _ = await ResolveAsync(selection, ct);
        else
            _ = await AuthorizeAsync(selection, ct);
    }

    private async Task<RequestContext> RequireReadAsync(CancellationToken ct)
    {
        var context = execution.RequireContext("data_source_context_required");
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsRead, ct);
        return context;
    }

    private async Task<(DataSourceResource Source, Stream Workspace)> AuthorizeAsync(DataSourceDocumentSelection selection, CancellationToken ct) =>
        await AuthorizeSourceAsync(selection, await RequireReadAsync(ct), ct);

    private async Task<(DataSourceResource Source, Stream Workspace)> AuthorizeSourceAsync(DataSourceDocumentSelection selection,
        RequestContext context, CancellationToken ct)
    {
        if (selection.Source?.ScopeRef is not { } owner || selection.Source.Namespace is null || selection.SourceUid == Guid.Empty
            || selection.Contract?.Profile is null || selection.Mode is not (DataSourceDocumentSelectionModes.Latest or DataSourceDocumentSelectionModes.Exact)
            || selection.Mode == DataSourceDocumentSelectionModes.Exact && (selection.AcquisitionId is not { Length: > 0 and <= 128 } || !selection.AcquisitionUid.HasValue || selection.AcquisitionUid.Value == Guid.Empty))
            throw Error("data_source_document_selection_invalid");
        if (selection.Mode == DataSourceDocumentSelectionModes.Latest && (selection.AcquisitionId is not null || selection.AcquisitionUid is not null))
            throw Error("data_source_document_selection_invalid");
        if (!await useAuthorizer.IsSameOrDescendantAsync(owner, selection.AcquisitionScope, ct)
            || !await useAuthorizer.IsSameOrDescendantAsync(selection.AcquisitionScope, execution.ConsumerScope, ct))
            throw Error("data_source_document_selection_forbidden");
        var source = (await sources.ResolveForUseAsync(selection.Source.Namespace.Value, selection.Source.Name, owner, execution.ConsumerScope, ct)).Value;
        if (source.Uid != selection.SourceUid || !source.Definition.Enabled) throw Error("data_source_document_source_unavailable");
        if (selection.AcquisitionScope.Kind == ResourceScopeKind.Workspace)
            return (source, new(context.WorkspaceId, context.TenantId));
        var operational = selection.AcquisitionScope.Kind == ResourceScopeKind.Instance
            ? await topology.GetInstanceOperationsWorkspaceAsync(ct)
            : await topology.GetTenantOperationsWorkspaceAsync(selection.AcquisitionScope.TargetId!.Value, ct);
        return (source, new(operational.Id, operational.TenantId));
    }

    private bool IsCurrentInput(DataSourceAcquisitionResource acquisition, DataSourceResource source, DataSourceAcquisitionPolicy policy) =>
        acquisition.DataSourceGeneration == source.Generation && acquisition.CompletedAt is { } completed
        && !policy.IsExpired(completed, clock.GetUtcNow());

    private static bool IsOwnedPreparation(DataSourceAcquisitionResource acquisition, Guid preparationId, RequestContext caller) =>
        caller.VerifiedOrigin is { IsValid: true } && acquisition.CreatedBy == caller.PrincipalId
        && acquisition.IdempotencyKey == DataSourceAcquisitionService.ContextAcquisitionKey(preparationId)
        && ExecutionOriginEvidence.SameInvocation(acquisition.VerifiedOrigin, DataSourceExecutionContext.AdmissionOrigin(caller, acquisition.FlowRunId));

    private async Task<DataSourceAcquisitionResource> ResolveContextInputAsync(DataSourceResource source,
        DataSourceAcquisitionPolicy policy, DataSourceDocumentSelection selection, string? requested, Stream workspace,
        Guid preparationId, Func<ExecutionCausalEvidenceKind, string, CancellationToken, Task>? observePreparation, CancellationToken ct)
    {
        // A historical selection cannot authorize a replacement. A descendant may read a shared
        // publication, but cannot initiate work in the owning scope with its local credentials.
        var mayAcquire = selection.Mode == DataSourceDocumentSelectionModes.Latest && requested is null
            && selection.AcquisitionScope == execution.ConsumerScope && current.Current.WorkspaceId == workspace.WorkspaceId;
        try
        {
            var previous = await ResolveAcquisitionAsync(selection, requested, workspace, ct);
            if (IsCurrentInput(previous, source, policy))
            {
                if (observePreparation is not null && IsOwnedPreparation(previous, preparationId, current.Current))
                    await observePreparation(ExecutionCausalEvidenceKind.AttributedPreparation, previous.FlowRunId, ct);
                return previous;
            }
        }
        catch (DataSourceValidationException exception) when (mayAcquire && exception.Code == "data_source_document_acquisition_unavailable")
        {
            // The first retained acquisition may still be missing.
        }
        if (!mayAcquire || preparationId == Guid.Empty || current.Current.VerifiedOrigin is not { IsValid: true })
            throw Error("data_source_document_acquisition_unavailable");

        var started = await acquisitions.StartContextAcquisitionAsync(source, preparationId, ct);
        if (observePreparation is not null)
            await observePreparation(ExecutionCausalEvidenceKind.AttributedPreparation, started.Value.FlowRunId, ct);
        var value = await WaitForAcquisitionAsync(started.Value, ct);
        if (value.State != DataSourceAcquisitionState.Succeeded || !Matches(value, selection, workspace)
            || !IsCurrentInput(value, source, policy))
            throw Error("data_source_document_acquisition_unavailable");

        var (authorized, _) = await AuthorizeAsync(selection, ct);
        if (authorized.Generation != source.Generation)
            throw Error("data_source_document_source_unavailable");
        return value;
    }

    private async Task<DataSourceAcquisitionResource> WaitForAcquisitionAsync(DataSourceAcquisitionResource started, CancellationToken ct)
    {
        var deadline = clock.GetUtcNow().Add(documentOptions.DirectQueryTimeout);
        while (true)
        {
            var value = (await acquisitions.GetAsync(started.Namespace, started.Name, ct)).Value;
            if (value.State is not (DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running or DataSourceAcquisitionState.WaitingForChild))
                return value;
            if (clock.GetUtcNow() >= deadline) throw Error("data_source_direct_query_timeout");
            await Task.Delay(documentOptions.DirectQueryPollInterval, clock, ct);
        }
    }

    private async Task<DataSourceAcquisitionResource> ResolveAcquisitionAsync(DataSourceDocumentSelection selection,
        string? requested, Stream workspace, CancellationToken ct)
    {
        if (requested is { Length: > 128 } || requested is not null && string.IsNullOrWhiteSpace(requested)
            || selection.Mode == DataSourceDocumentSelectionModes.Exact && requested is not null && requested != selection.AcquisitionId)
            throw Error("data_source_document_acquisition_mismatch");
        var id = selection.Mode == DataSourceDocumentSelectionModes.Exact ? selection.AcquisitionId : requested;
        DataSourceAcquisitionResource? acquisition;
        using (scopes.PushSystem())
        {
            if (id is not null)
                acquisition = (await store.GetExactAsync<DataSourceAcquisitionResource>(new(ResourceScopeRef.Workspace(workspace.WorkspaceId),
                    selection.Source.Namespace!.Value, DataSourceResourceKinds.DataSourceAcquisition, id), ct))?.Value;
            else
            {
                var records = await ReadAcquisitionInventoryAsync(store, workspace.WorkspaceId, documentOptions.DocumentQueryMaximumInventory,
                    static () => Error("data_source_document_inventory_limit"), ct);
                acquisition = records.Select(r => r.Value).Where(a => Matches(a, selection, workspace)
                    && a.State == DataSourceAcquisitionState.Succeeded && a.ContentRetiredAt is null && a.ContentRetiringAt is null && a.Content is not null
                    && (!selection.PreferCompatibleModel || selection.ReadModelRevisionUid is not null
                        || a.Publication?.Store?.ModelDigest == selection.Contract.Profile.ModelDigest))
                    .OrderByDescending(a => a.CompletedAt ?? a.CreatedAt).ThenByDescending(a => a.Name, StringComparer.Ordinal).FirstOrDefault();
            }
        }
        if (acquisition is null || !Matches(acquisition, selection, workspace)
            || selection.Mode == DataSourceDocumentSelectionModes.Exact && acquisition.Uid != selection.AcquisitionUid)
            throw Error("data_source_document_acquisition_unavailable");
        _ = StructuredPublication(acquisition);
        return acquisition;
    }

    /// <summary>Reads the bounded inventory within the caller's authorized resource scope.</summary>
    public static Task<IReadOnlyList<StoredResource<DataSourceAcquisitionResource>>> ReadAcquisitionInventoryAsync(
        IResourceStore store, Guid workspaceId, int limit, Func<Exception> limitError, CancellationToken ct) =>
        DataSourceQueryService.ReadInventoryAsync(limit, (skip, take, token) =>
            store.ListExactAsync<DataSourceAcquisitionResource>(ResourceScopeRef.Workspace(workspaceId),
                DataSourceResourceKinds.DataSourceAcquisition, skip, take, token), ct, limitError);

    private static bool Matches(DataSourceAcquisitionResource a, DataSourceDocumentSelection s, Stream workspace) =>
        a.WorkspaceId == workspace.WorkspaceId && a.TenantId == workspace.TenantId && a.LogicalScopeRef == s.AcquisitionScope && a.DataSourceUid == s.SourceUid
        && a.DataSourceScopeRef == s.Source.ScopeRef && a.DataSourceName == s.Source.Name && a.DataSourceNamespace == s.Source.Namespace;

    private async Task<StorageDocumentDescription> DescribeSelectedAsync(DataSourceAcquisitionResource acquisition,
        DataSourceDocumentSelection selection, CancellationToken ct)
    {
        var retained = StructuredPublication(acquisition);
        var capabilities = await StructuredDescriptionAsync(acquisition, retained, ct, selection.ReadModelRevisionUid);
        EnsureStructuredContract(selection, capabilities);
        return capabilities;
    }

    private async Task<(string PublicationId, StorageDocumentPage Page, Dictionary<string, DataSourceDocumentRecord> Lineage)> QuerySelectedAsync(
        DataSourceAcquisitionResource acquisition, DataSourceDocumentSelection selection, StorageDocumentQuery request, CancellationToken ct)
    {
        var retained = StructuredPublication(acquisition);
        _ = await DescribeSelectedAsync(acquisition, selection, ct);
        try
        {
            var result = await structured!.QueryAsync(retained, acquisition.Publication!.Target.Consumer with { ConsumerScopeRef = execution.ConsumerScope }, request, ct, selection.ReadModelRevisionUid);
            return (retained.PublicationId, result, retained.Members.Select((member, index) =>
                new DataSourceDocumentRecord(member.Id, index)).ToDictionary(record => record.DocumentId, StringComparer.Ordinal));
        }
        catch (StoreException ex) { throw Error(ex.Code); }
    }

    private async Task<StorageDocumentDescription> StructuredDescriptionAsync(DataSourceAcquisitionResource acquisition,
        StoreMaterializationReference retained, CancellationToken ct, Guid? readModelRevisionUid = null)
    {
        if (structured is null) throw Error("data_source_document_acquisition_unsupported");
        try
        {
            return await structured.DescribeAsync(retained,
                acquisition.Publication!.Target.Consumer with { ConsumerScopeRef = execution.ConsumerScope }, ct, readModelRevisionUid);
        }
        catch (StoreException ex) { throw Error(ex.Code); }
    }

    private static DataSourceDocumentContractPin StructuredContract(StorageDocumentDescription description, StorageQueryProfilePin profile) =>
        new(profile, description.SchemaSnapshot?.Source, description.SchemaSnapshot?.SchemaUid,
            description.SchemaSnapshot?.DefinitionHash, description.SchemaSnapshot?.ParentDefinitionHash);

    private static void EnsureStructuredContract(DataSourceDocumentSelection selection, StorageDocumentDescription description)
    {
        if (!description.Policy.Query || !description.QueryProfiles.Contains(selection.Contract.Profile)
            || StructuredContract(description, selection.Contract.Profile) != selection.Contract)
            throw Error("data_source_document_contract_mismatch");
    }

    private static StoreMaterializationReference StructuredPublication(DataSourceAcquisitionResource acquisition)
    {
        if (acquisition.Publication is not { Store: { } retained } reference)
            throw Error("data_source_document_acquisition_unsupported");
        if (acquisition.State != DataSourceAcquisitionState.Succeeded || acquisition.ContentRetiredAt is not null
            || acquisition.ContentRetiringAt is not null || acquisition.Content is not { } content
            || acquisition.Dataset?.StructuredIngestion is not { } plan || acquisition.StructuredReceipt is not { } receipt
            || retained.Address != plan.Destination.Address || retained.StoreUid != plan.Destination.Uid
            || retained.ModelRevisionUid != plan.Destination.ModelRevisionUid || retained.EntitySetUid != plan.EntitySetUid
            || retained.PublicationId != receipt.PublicationId || retained.PublicationDigest != receipt.Digest
            || retained.ModelDigest != receipt.ModelDigest || retained.MappingDigest != receipt.MappingDigest
            || retained.AdaptationDigest != receipt.AdaptationDigest || retained.Members.Count != receipt.Count
            || !retained.Members.Select(record => (record.Id, record.Digest)).SequenceEqual(receipt.Members.Select(record => (record.Id, record.ContentDigest)))
            || reference.Key != content.Key || reference.Version != content.Version || reference.Length != content.Length || reference.Sha256 != content.Sha256)
            throw Error("data_source_document_publication_inconsistent");
        return retained;
    }

    private static DataSourceDocumentSelection Selection(DataSourceAcquisitionResource acquisition, DataSourceDocumentContractPin contract) => new()
    {
        Source = new(acquisition.DataSourceName, acquisition.DataSourceScopeRef, acquisition.DataSourceNamespace),
        SourceUid = acquisition.DataSourceUid,
        AcquisitionScope = acquisition.LogicalScopeRef ?? throw Error("data_source_document_selection_invalid"),
        Contract = contract,
        Mode = DataSourceDocumentSelectionModes.Exact,
        AcquisitionId = acquisition.Name,
        AcquisitionUid = acquisition.Uid
    };

    private async Task ChangeLeaseAsync(DataSourceAcquisitionResource acquisition, string id, DateTimeOffset expiry, bool release, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var system = scopes.PushSystem();
            var address = new ScopedResourceAddress(acquisition.ScopeRef!.Value, acquisition.Namespace, acquisition.Kind, acquisition.Name);
            var stored = await store.GetExactAsync<DataSourceAcquisitionResource>(address, ct);
            if (stored is null || stored.Value.Uid != acquisition.Uid) { if (release) return; throw Error("data_source_document_acquisition_unavailable"); }
            if (!release && (stored.Value.ContentRetiredAt is not null || stored.Value.ContentRetiringAt is not null))
                throw Error("data_source_document_acquisition_unavailable");
            var leases = stored.Value.ProjectionLeases.Where(p => p.Value > clock.GetUtcNow()).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            if (release) { if (!leases.Remove(id)) return; }
            else { if (leases.Count >= 32 && !leases.ContainsKey(id)) throw Error("data_source_document_cursor_capacity"); leases[id] = expiry; }
            try
            {
                _ = await store.PutExactAsync(acquisition.ScopeRef.Value, stored.Value with
                { Generation = checked(stored.Value.Generation + 1), ProjectionLeases = leases }, stored.ETag, false, ct);
                return;
            }
            catch (ResourceConcurrencyException) when (attempt < 2) { }
        }
    }

    private static string Hash(DataSourceDocumentSelection selection) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(selection, Json)));
    private static DataSourceValidationException Error(string code) => new(code, "The selected acquisition document access is unavailable or invalid.");
}
