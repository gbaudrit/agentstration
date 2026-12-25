using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Security.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSources;

public sealed record RetainedDocumentTraversal(
    DataSourceDocumentSelection Selection, string PublicationId, Guid PrincipalId, Guid TenantId, Guid WorkspaceId,
    string Consumer, string LeaseId, DateTimeOffset ExpiresAt, StorageDocumentQuery Query);

public sealed record RetainedQueryTraversal(DataSourceQueryReference Query, Guid VersionUid,
    string DefinitionDigest, string ContractDigest, RetainedDocumentTraversal Documents);

public sealed record RetainedQueryPosition(int Ordinal, string? Cursor = null, DateTimeOffset? ExpiresAt = null);

public sealed partial class DataSourceDocumentAccessService
{
    private static readonly TimeSpan RetainedTraversalLifetime = TimeSpan.FromMinutes(20);

    internal async Task<RetainedDocumentTraversal> AdmitTraversalAsync(DataSourceDocumentSelection selection,
        DataSourceDocumentQueryRequest request, Guid admissionId,
        Func<DataSourceResource, DataSourceDocumentSelection, Guid, Guid, CancellationToken, Task<DataSourceQueryAcquisitionPin>> prepareLatest, CancellationToken ct)
    {
        if (admissionId == Guid.Empty || selection.Direct || selection.StorePublication is not null
            || request.Cursor is not null || request.Profile != selection.Contract.Profile
            || request.Query is not { ValueKind: JsonValueKind.Object } query || request.PageSize is < 1
            || JsonSerializer.SerializeToUtf8Bytes(query).Length > documentOptions.DocumentQueryMaximumBytes)
            throw Error("data_source_traversal_invalid");
        var caller = await RequireReadAsync(ct);
        await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, ct);
        var (source, workspace) = await AuthorizeSourceAsync(selection, caller, ct);
        if (selection.Mode == DataSourceDocumentSelectionModes.Latest && request.AcquisitionId is null)
        {
            var pin = await prepareLatest(source, selection, workspace.TenantId, workspace.WorkspaceId, ct);
            selection = selection with
            {
                Mode = DataSourceDocumentSelectionModes.Exact,
                AcquisitionId = pin.Id,
                AcquisitionUid = pin.Uid
            };
        }
        var acquisition = await ResolveAcquisitionAsync(selection, request.AcquisitionId, workspace, ct);

        var capabilities = await DescribeSelectedAsync(acquisition, selection, ct);
        var pageSize = request.PageSize ?? Math.Min(documentOptions.DocumentQueryDefaultPageSize, capabilities.Policy.MaximumPageSize);
        if (!capabilities.Policy.Query || !capabilities.QueryProfiles.Contains(selection.Contract.Profile)
            || pageSize > capabilities.Policy.MaximumPageSize) throw Error("data_source_document_query_invalid");

        var exact = selection with
        {
            Mode = DataSourceDocumentSelectionModes.Exact,
            AcquisitionId = acquisition.Name,
            AcquisitionUid = acquisition.Uid
        };
        var leaseId = "collection-" + admissionId.ToString("N");
        var expiresAt = clock.GetUtcNow() + RetainedTraversalLifetime;
        await ChangeLeaseAsync(acquisition, leaseId, expiresAt, false, ct);
        return new(exact, StructuredPublication(acquisition).PublicationId,
            caller.PrincipalId, caller.TenantId, caller.WorkspaceId, execution.ConsumerScope.Value,
            leaseId, expiresAt, new(Guid.NewGuid().ToString("N"), request.Profile!, query.Clone(), pageSize));
    }

    internal async Task<DataSourceAcquisitionResource> RequireTraversalAsync(RetainedDocumentTraversal traversal, CancellationToken ct)
    {
        var caller = await RequireReadAsync(ct);
        await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, ct);
        if (traversal.PrincipalId != caller.PrincipalId || traversal.TenantId != caller.TenantId
            || traversal.WorkspaceId != caller.WorkspaceId || traversal.Consumer != execution.ConsumerScope.Value
            || traversal.Selection.Mode != DataSourceDocumentSelectionModes.Exact
            || traversal.Selection.AcquisitionUid is null || traversal.Selection.AcquisitionId is null)
            throw Error("data_source_traversal_scope_invalid");
        if (traversal.ExpiresAt <= clock.GetUtcNow()) throw Error("data_source_traversal_lease_expired");

        var (_, workspace) = await AuthorizeSourceAsync(traversal.Selection, caller, ct);
        var acquisition = await ResolveAcquisitionAsync(traversal.Selection, null, workspace, ct);
        if (!acquisition.ProjectionLeases.TryGetValue(traversal.LeaseId, out var expiresAt)
            || expiresAt < traversal.ExpiresAt)
            throw Error("data_source_traversal_lease_expired");
        if (StructuredPublication(acquisition).PublicationId != traversal.PublicationId)
            throw Error("data_source_traversal_publication_changed");
        _ = await DescribeSelectedAsync(acquisition, traversal.Selection, ct);
        return acquisition;
    }

    internal async Task<(DataSourceDocumentQueryResult Result, RetainedQueryPosition? Next)> ReadTraversalAsync(
        RetainedDocumentTraversal traversal, RetainedQueryPosition position, CancellationToken ct)
    {
        if (position.Ordinal is < 0 or >= 128) throw Error("data_source_traversal_position_unavailable");
        var acquisition = await RequireTraversalAsync(traversal, ct);
        if (position.Cursor is { } saved && position.ExpiresAt > clock.GetUtcNow())
        {
            try { return await ReadPageAsync(saved); }
            catch (DataSourceValidationException error) when (error.Code == "store_provider_invalid_reference")
            {
                // A provider can expire the continuation independently of Core's clock.
            }
        }

        string? cursor = null;
        for (var index = 0; index < position.Ordinal; index++)
            cursor = (await ReadPageAsync(cursor)).Next?.Cursor ?? throw Error("data_source_traversal_position_unavailable");
        return await ReadPageAsync(cursor);

        async Task<(DataSourceDocumentQueryResult Result, RetainedQueryPosition? Next)> ReadPageAsync(string? current)
        {
            var expires = clock.GetUtcNow() + documentOptions.DocumentQueryCursorLifetime;
            var (publication, page, lineage) = await QuerySelectedAsync(acquisition, traversal.Selection,
                traversal.Query with { RequestId = Guid.NewGuid().ToString("N"), Cursor = current }, ct);
            if (publication != traversal.PublicationId || page.Documents.Any(document => !lineage.ContainsKey(document.Id)))
                throw Error("data_source_traversal_publication_changed");
            if (traversal.ExpiresAt <= clock.GetUtcNow()) throw Error("data_source_traversal_lease_expired");
            return (new(acquisition.Name, acquisition.Uid, publication, traversal.Selection.Contract, page with { Cursor = null }, null, null)
            {
                ArtifactId = acquisition.Manifest?.Artifacts.Count == 1 ? acquisition.Manifest.Artifacts[0].ArtifactId : null,
                Records = page.Documents.Select(document => lineage[document.Id]).ToArray()
            }, page.Cursor is null ? null : new(position.Ordinal + 1, page.Cursor, expires));
        }
    }
}

public sealed partial class DataSourceQueryService
{
    public async Task<RetainedQueryTraversal> AdmitTraversalAsync(DataSourceQueryReference reference,
        DataSourceQueryExecutionRequest request, string expectedContract, bool followCompatible,
        DataSourceQueryAcquisitionPin? requiredAcquisition, Guid admissionId,
        Func<DataSourceResource, DataSourceDocumentSelection, Guid, Guid, CancellationToken, Task<DataSourceQueryAcquisitionPin>> prepareLatest, CancellationToken ct)
    {
        await authorization.EnsurePermissionAsync(execution.RequireContext("data_source_context_required"), AuthorizationPermissions.RunsExecute, ct);
        if (request.Cursor is not null || HasSnapshotArguments(request)) throw Error("data_source_traversal_invalid");
        var query = await ResolveAsync(reference, followCompatible ? expectedContract : null, ct);
        if (query.Definition.Snapshot is not null) throw Error("data_source_traversal_invalid");
        if (query.ContractDigest != expectedContract) throw Error("data_source_query_contract_mismatch");
        var selection = query.Definition.Selection;
        if (requiredAcquisition is not null)
        {
            if (request.AcquisitionId is not null && request.AcquisitionId != requiredAcquisition.Id)
                throw Error("data_source_document_acquisition_mismatch");
            selection = selection with
            {
                Mode = DataSourceDocumentSelectionModes.Exact,
                AcquisitionId = requiredAcquisition.Id,
                AcquisitionUid = requiredAcquisition.Uid
            };
        }
        var effective = profile.Apply(query.Definition, query.Shape, request);
        var admitted = await documents.AdmitTraversalAsync(selection, new()
        {
            Query = effective,
            Profile = selection.Contract.Profile,
            PageSize = request.PageSize,
            AcquisitionId = request.AcquisitionId
        }, admissionId, prepareLatest, ct);
        return new(reference with { Version = query.Version }, query.Uid, query.DefinitionDigest, query.ContractDigest, admitted);
    }

    public async Task AuthorizeTraversalAsync(RetainedQueryTraversal traversal, CancellationToken ct)
    {
        var query = await ResolveAsync(traversal.Query, ct);
        if (query.Definition.Snapshot is not null) throw Error("data_source_traversal_invalid");
        if (query.Uid != traversal.VersionUid || query.DefinitionDigest != traversal.DefinitionDigest
            || query.ContractDigest != traversal.ContractDigest)
            throw Error("data_source_query_contract_mismatch");
        _ = await documents.RequireTraversalAsync(traversal.Documents, ct);
    }

    public async Task<(DataSourceQueryExecutionResult Result, RetainedQueryPosition? Next)> ReadTraversalAsync(
        RetainedQueryTraversal traversal, RetainedQueryPosition position, CancellationToken ct)
    {
        await AuthorizeTraversalAsync(traversal, ct);
        var (result, next) = await documents.ReadTraversalAsync(traversal.Documents, position, ct);
        await AuditAsync(SecurityAuditActions.DataSourceQueryExecuted, execution.ConsumerScope, ct);
        return (new(traversal.Query, traversal.VersionUid, traversal.DefinitionDigest, traversal.ContractDigest, result, null)
        {
            EffectiveQuery = traversal.Documents.Query.Query
        }, next);
    }
}
