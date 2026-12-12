using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.DataSpaces;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSources;

public sealed partial class DataSourceDocumentAccessService
{
    private sealed record StandaloneCursor(string SelectionHash, Guid User, Guid Tenant, Guid Workspace,
        string ConsumerScope, DateTimeOffset Expires, StorageDocumentQuery Query);

    private async Task<DataSourceDocumentDescription> DescribeStandaloneAsync(
        DataSourceDocumentSelection selection, DataSpaceMaterializationReference publication, CancellationToken ct)
    {
        var consumer = ValidateStandaloneSelection(selection, publication);
        try
        {
            var capabilities = await structured!.DescribeAsync(publication, consumer, ct, selection.ReadModelRevisionUid);
            EnsureStructuredContract(selection, capabilities);
            return new(selection, "", Guid.Empty, publication.PublicationId, capabilities);
        }
        catch (DataSpaceException exception) { throw Error(exception.Code); }
    }

    private async Task<DataSourceDocumentQueryResult> QueryStandaloneAsync(DataSourceDocumentSelection selection,
        DataSpaceMaterializationReference publication, DataSourceDocumentQueryRequest request, RequestContext caller, CancellationToken ct)
    {
        var consumer = ValidateStandaloneSelection(selection, publication);
        if (request.AcquisitionId is not null || request.Profile != selection.Contract.Profile)
            throw Error("data_source_document_query_invalid");
        var hash = Hash(selection);
        StandaloneCursor cursor;
        try
        {
            if (request.Cursor is { } token)
            {
                if (token.Length < 1 || token.Length > documentOptions.DocumentQueryMaximumCursorCharacters || request.Query is not null || request.PageSize is not null)
                    throw Error("data_source_document_cursor_parameters");
                try { cursor = JsonSerializer.Deserialize<StandaloneCursor>(protector.Unprotect(token), Json) ?? throw new JsonException(); }
                catch (Exception error) when (error is not OperationCanceledException)
                { throw Error("data_source_document_cursor_invalid"); }
                if (cursor.SelectionHash != hash || cursor.User != caller.PrincipalId || cursor.Tenant != caller.TenantId
                    || cursor.Workspace != caller.WorkspaceId || cursor.ConsumerScope != execution.ConsumerScope.Value
                    || cursor.Expires <= clock.GetUtcNow() || cursor.Query?.Profile != selection.Contract.Profile)
                    throw Error("data_source_document_cursor_invalid");
            }
            else
            {
                var document = await structured!.DescribeAsync(publication, consumer, ct, selection.ReadModelRevisionUid);
                EnsureStructuredContract(selection, document);
                var pageSize = request.PageSize ?? Math.Min(documentOptions.DocumentQueryDefaultPageSize, document.Policy.MaximumPageSize);
                if (request.Query is not { ValueKind: JsonValueKind.Object } query || JsonSerializer.SerializeToUtf8Bytes(query).Length > documentOptions.DocumentQueryMaximumBytes
                    || pageSize < 1 || pageSize > document.Policy.MaximumPageSize)
                    throw Error("data_source_document_query_invalid");
                cursor = new(hash, caller.PrincipalId, caller.TenantId, caller.WorkspaceId, execution.ConsumerScope.Value,
                    clock.GetUtcNow().Add(documentOptions.DocumentQueryCursorLifetime), new(Guid.NewGuid().ToString("N"), selection.Contract.Profile, query.Clone(), pageSize));
            }
            var page = await structured!.QueryAsync(publication, consumer, cursor.Query with { RequestId = Guid.NewGuid().ToString("N") },
                ct, selection.ReadModelRevisionUid);
            var membership = publication.Members.Select((member, position) => new DataSourceDocumentRecord(member.Id, position))
                .ToDictionary(member => member.DocumentId, StringComparer.Ordinal);
            if (page.Documents.Any(document => !membership.ContainsKey(document.Id)))
                throw Error("data_source_document_result_outside");
            var next = page.Cursor is null ? null : protector.Protect(JsonSerializer.Serialize(cursor with
            { Query = cursor.Query with { Cursor = page.Cursor } }, Json));
            if (next?.Length > documentOptions.DocumentQueryMaximumCursorCharacters) throw Error("data_source_document_cursor_limit");
            return new("", Guid.Empty, publication.PublicationId, selection.Contract, page with { Cursor = null }, next,
                next is null ? null : cursor.Expires)
            {
                DataSpaceUid = publication.DataSpaceUid,
                Records = page.Documents.Select(document => membership[document.Id]).ToArray()
            };
        }
        catch (DataSpaceException exception) { throw Error(exception.Code); }
    }

    private StorageResolutionContext ValidateStandaloneSelection(DataSourceDocumentSelection selection,
        DataSpaceMaterializationReference publication)
    {
        if (structured is null || selection.Source is null || selection.Contract?.Profile is null
            || publication.Address.Kind != DataSpaceResourceKinds.DataSpace || publication.Address.Name != selection.Source.Name
            || publication.Address.ScopeRef != selection.Source.ScopeRef || publication.Address.Namespace != selection.Source.Namespace
            || selection.SourceUid != publication.DataSpaceUid || selection.AcquisitionId is not null || selection.AcquisitionUid is not null
            || selection.AcquisitionScope != execution.ConsumerScope || publication.Members is null
            || publication.Members.Select(member => member.Id).Distinct(StringComparer.Ordinal).Count() != publication.Members.Count)
            throw Error("data_space_query_selection_invalid");
        return new(execution.ConsumerScope, ResourceAddress.Create(publication.Address.Namespace, publication.Address.Kind, publication.Address.Name));
    }
}
