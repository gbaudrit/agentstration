using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.DataSpaces;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSources;

public sealed partial class DataSourceDocumentAccessService
{
    private sealed record DirectCursor(string Selection, Guid Principal, Guid Workspace, Guid Tenant, string Consumer,
        string AcquisitionId, Guid AcquisitionUid, DateTimeOffset ExpiresAt, JsonElement Query, int Offset, int PageSize);

    public async Task<DataSourceDocumentDescription> AuthoringSourceAsync(ResourceReference source, Guid sourceUid,
        ResourceScopeRef scope, string? acquisitionId, CancellationToken ct)
    {
        var caller = await RequireReadAsync(ct);
        return await DescribeForQueryAsync(source, sourceUid, scope, acquisitionId, caller, modelOnly: false, ct);
    }

    internal Task<DataSourceDocumentDescription> AuthoringForQueryAsync(ResourceReference source, Guid sourceUid,
        ResourceScopeRef scope, string? acquisitionId, bool modelOnly, CancellationToken ct) =>
        DescribeForQueryAsync(source, sourceUid, scope, acquisitionId, execution.RequireContext("data_source_context_required"), modelOnly, ct);

    private async Task<DataSourceDocumentDescription> DescribeForQueryAsync(ResourceReference source, Guid sourceUid,
        ResourceScopeRef scope, string? acquisitionId, RequestContext caller, bool modelOnly, CancellationToken ct)
    {
        var selection = new DataSourceDocumentSelection
        {
            Source = source,
            SourceUid = sourceUid,
            AcquisitionScope = scope,
            Contract = new(new("", "", "", ""))
        };
        var (resource, workspace) = await AuthorizeSourceAsync(selection, caller, ct);
        if (modelOnly || acquisitionId is null && resource.Definition.Dataset is
        { Retained: false, Lifecycle.AllowDirect: true } or { Structured: not null })
            return await DescribeSourceModelAsync(resource, selection, ct);

        var acquisition = await ResolveAcquisitionAsync(selection, acquisitionId, workspace, ct);
        var retained = StructuredPublication(acquisition);
        var description = await StructuredDescriptionAsync(acquisition, retained, ct);
        var profile = description.QueryProfiles.FirstOrDefault() ?? throw Error("data_source_document_contract_mismatch");
        return new(selection with { Contract = StructuredContract(description, profile) }, acquisition.Name,
            acquisition.Uid, retained.PublicationId, description);
    }

    private async Task<DataSourceDocumentDescription> DescribeSourceModelAsync(DataSourceResource resource,
        DataSourceDocumentSelection selection, CancellationToken ct)
    {
        if (resource.Definition.Dataset is { Retained: false, Lifecycle.AllowDirect: true })
            return await DescribeDirectAsync(resource, selection with { Direct = true }, ct);
        if (structured is null || resource.Definition.Dataset?.Structured is not { } design)
            throw Error("data_source_document_acquisition_unsupported");
        try
        {
            var description = await structured.DescribeModelAsync(design.Destination, design.EntitySetUid,
                new(execution.ConsumerScope, resource.Address), ct);
            var profile = description.QueryProfiles.FirstOrDefault() ?? throw Error("data_source_document_contract_mismatch");
            return new(selection with { Contract = StructuredContract(description, profile) }, "", Guid.Empty, "", description);
        }
        catch (DataSpaceException exception) { throw Error(exception.Code); }
    }

    private async Task<DataSourceDocumentDescription> ResolveDirectAsync(DataSourceResource source,
        DataSourceDocumentSelection selection, CancellationToken ct)
    {
        var description = await DescribeDirectAsync(source, selection, ct);
        if (selection.Contract != description.Selection.Contract) throw Error("data_source_document_contract_mismatch");
        return description;
    }

    private async Task<DataSourceDocumentDescription> DescribeDirectAsync(DataSourceResource source,
        DataSourceDocumentSelection selection, CancellationToken ct)
    {
        if (compositions is null || source.Definition.Dataset is not { Retained: false, Lifecycle.AllowDirect: true }
            || selection.Mode != DataSourceDocumentSelectionModes.Latest || selection.DataSpacePublication is not null
            || selection.ReadModelRevisionUid is not null)
            throw Error("data_source_direct_query_unavailable");
        var dataset = await compositions.ResolveAsync(source, execution.ConsumerScope, ct);
        var schema = DirectDataSourceRecords.Schema(dataset.OutputSchema);
        if (!schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "object")
            throw Error("data_source_direct_query_schema_required");
        var digest = DataSourceQueryService.Digest(new
        {
            schema,
            SourceUid = source.Uid,
            OperationUid = dataset.Operation.Uid,
            dataset.Operation.Definition.DefinitionDigest,
            dataset.OutputSchema
        });
        var profile = new StorageQueryProfilePin("odata/4.01", "1.0", "odata-options+json", digest);
        var contract = new DataSourceDocumentContractPin(profile, DefinitionHash: digest);
        var description = new StorageDocumentDescription(new(true, false, false, true, false,
            [new(profile.Id, profile.Version, profile.Encoding)]),
            new(MaximumPageSize: documentOptions.DirectQueryMaximumPageSize), [profile], schema, digest);
        return new(selection with { Contract = contract }, "", Guid.Empty, "", description);
    }

    private async Task<DataSourceDocumentQueryResult> QueryDirectAsync(DataSourceResource source,
        DataSourceDocumentSelection selection, DataSourceDocumentQueryRequest request, RequestContext caller, CancellationToken ct)
    {
        if (queryProfile is null || datasets is null || request.AcquisitionId is not null)
            throw Error("data_source_query_acquisition_not_applicable");
        var description = await DescribeDirectAsync(source, selection, ct);
        if (selection.Contract != description.Selection.Contract || request.Profile is not null && request.Profile != selection.Contract.Profile)
            throw Error("data_source_document_contract_mismatch");
        var options = documentOptions;
        DataSourceAcquisitionResource acquisition;
        DirectCursor cursor;
        if (request.Cursor is { } protectedCursor)
        {
            if (protectedCursor.Length < 1 || protectedCursor.Length > documentOptions.DocumentQueryMaximumCursorCharacters || request.Query is not null || request.PageSize is not null)
                throw Error("data_source_document_cursor_parameters");
            try { cursor = JsonSerializer.Deserialize<DirectCursor>(protector.Unprotect(protectedCursor), Json)!; }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { throw Error("data_source_document_cursor_invalid"); }
            if (cursor is null || cursor.Selection != Hash(selection) || cursor.Principal != caller.PrincipalId
                || cursor.Workspace != caller.WorkspaceId || cursor.Tenant != caller.TenantId || cursor.Consumer != execution.ConsumerScope.Value
                || cursor.ExpiresAt <= clock.GetUtcNow()) throw Error("data_source_document_cursor_invalid");
            acquisition = (await acquisitions.GetAsync(source.Namespace, cursor.AcquisitionId, ct)).Value;
            if (acquisition.Uid != cursor.AcquisitionUid || acquisition.DataSourceUid != source.Uid)
                throw Error("data_source_document_acquisition_mismatch");
        }
        else
        {
            var query = request.Query is { ValueKind: JsonValueKind.Object } value ? value : JsonSerializer.SerializeToElement(new { });
            var size = request.PageSize ?? description.Documents.Policy.MaximumPageSize;
            if (size < 1 || size > description.Documents.Policy.MaximumPageSize) throw Error("data_source_document_page_size_invalid");
            // Validate the bounded plan locally before the connector is invoked.
            _ = queryProfile.Evaluate(description.Documents, query, JsonSerializer.SerializeToElement(Array.Empty<object>()), 0, size);
            await acquisitions.EnsureReadPermissionAsync(ct);
            var started = await acquisitions.StartAsync(source.Namespace, source.Name, source.ScopeRef,
                JsonSerializer.SerializeToElement(new { }), null, null, ct);
            var deadline = clock.GetUtcNow().Add(options.DirectQueryTimeout);
            while (true)
            {
                acquisition = (await acquisitions.GetAsync(source.Namespace, started.Value.Name, ct)).Value;
                if (acquisition.State is not (DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running)) break;
                if (clock.GetUtcNow() >= deadline) throw Error("data_source_direct_query_timeout");
                await Task.Delay(options.DirectQueryPollInterval, clock, ct);
            }
            if (acquisition.State != DataSourceAcquisitionState.Succeeded || acquisition.DirectResult is not { } result)
                throw Error(acquisition.ErrorCode ?? "data_source_direct_query_unavailable");
            cursor = new(Hash(selection), caller.PrincipalId, caller.WorkspaceId, caller.TenantId, execution.ConsumerScope.Value,
                acquisition.Name, acquisition.Uid, result.ExpiresAt, query, 0, size);
        }

        if (acquisition.DirectResult is not { } receipt) throw Error("data_source_direct_query_unavailable");
        var records = await datasets.ReadDirectAsync(acquisition, receipt.RequestId, ct);
        if (System.Text.Encoding.UTF8.GetByteCount(records.GetRawText()) > options.MaximumValueBytes
            || records.GetArrayLength() > options.DirectQueryMaximumRecords) throw Error("data_source_direct_query_limit");
        var page = queryProfile.Evaluate(description.Documents, cursor.Query, records, cursor.Offset, cursor.PageSize);
        var next = page.Cursor is { } position && int.TryParse(position, out var offset)
            ? protector.Protect(JsonSerializer.Serialize(cursor with { Offset = offset }, Json)) : null;
        return new(acquisition.Name, acquisition.Uid, acquisition.Name, selection.Contract,
            page with { Cursor = null }, next, next is null ? null : cursor.ExpiresAt);
    }
}
