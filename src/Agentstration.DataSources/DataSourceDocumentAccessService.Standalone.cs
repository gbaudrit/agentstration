using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.DataSources;

public sealed partial class DataSourceDocumentAccessService
{
    private sealed record StandaloneCursor(string SelectionHash, Guid User, Guid Tenant, Guid Workspace,
        string ConsumerScope, DateTimeOffset Expires, StorageDocumentQuery Query);

    private async Task<DataSourceDocumentDescription> DescribeStandaloneAsync(
        DataSourceDocumentSelection selection, StoreMaterializationReference publication, CancellationToken ct)
    {
        var consumer = ValidateStandaloneSelection(selection, publication);
        try
        {
            var capabilities = await structured!.DescribeAsync(publication, consumer, ct, selection.ReadModelRevisionUid);
            EnsureStructuredContract(selection, capabilities);
            return new(selection, "", Guid.Empty, publication.PublicationId, capabilities);
        }
        catch (StoreException exception) { throw Error(exception.Code); }
    }

    internal async Task<DataSourceDocumentQueryResult> QuerySnapshotAsync(DataSourceDocumentSelection selected,
        SnapshotTarget target, DataSourceDocumentQueryRequest request, CancellationToken ct)
    {
        var caller = await RequireReadAsync(ct);
        await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, ct);
        await AuthorizeSourceAsync(selected, caller, ct);
        var publication = target.Publication;
        var address = publication.Address;
        var retained = selected with
        {
            Source = new(address.Name, address.ScopeRef, address.Namespace),
            SourceUid = publication.StoreUid,
            AcquisitionScope = execution.ConsumerScope,
            StorePublication = publication,
            ReadModelRevisionUid = target.Evidence.ReadModelRevisionUid
        };
        return await QueryStandaloneAsync(retained, publication, request, caller, ct,
            target.Consumer with { ConsumerScopeRef = execution.ConsumerScope });
    }

    private async Task<DataSourceDocumentQueryResult> QueryStandaloneAsync(DataSourceDocumentSelection selection,
        StoreMaterializationReference publication, DataSourceDocumentQueryRequest request, RequestContext caller, CancellationToken ct,
        StorageResolutionContext? snapshotConsumer = null, bool capturePage = false)
    {
        var consumer = ValidateStandaloneSelection(selection, publication);
        if (snapshotConsumer is not null) consumer = snapshotConsumer;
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
            var evidence = snapshotConsumer is not null || capturePage
                ? request.Cursor ?? protector.Protect(JsonSerializer.Serialize(cursor, Json)) : null;
            return new("", Guid.Empty, publication.PublicationId, selection.Contract, page with { Cursor = null }, next,
                next is null ? null : cursor.Expires)
            {
                // Seal the page we actually read, even the first or the last. A continuation always reads
                // the same principal-bound immutable publication and cannot start an acquisition.
                SnapshotPageEvidence = snapshotConsumer is not null ? evidence : null,
                StandalonePageEvidence = snapshotConsumer is null ? evidence : null,
                StoreUid = publication.StoreUid,
                Records = page.Documents.Select(document => membership[document.Id]).ToArray()
            };
        }
        catch (StoreException exception) { throw Error(exception.Code); }
    }

    private StorageResolutionContext ValidateStandaloneSelection(DataSourceDocumentSelection selection,
        StoreMaterializationReference publication)
    {
        if (structured is null || selection.Source is null || selection.Contract?.Profile is null
            || publication.Address.Kind != StoreResourceKinds.Store || publication.Address.Name != selection.Source.Name
            || publication.Address.ScopeRef != selection.Source.ScopeRef || publication.Address.Namespace != selection.Source.Namespace
            || selection.SourceUid != publication.StoreUid || selection.AcquisitionId is not null || selection.AcquisitionUid is not null
            || selection.AcquisitionScope != execution.ConsumerScope || publication.Members is null
            || publication.Members.Select(member => member.Id).Distinct(StringComparer.Ordinal).Count() != publication.Members.Count)
            throw Error("store_query_selection_invalid");
        return new(execution.ConsumerScope, ResourceAddress.Create(publication.Address.Namespace, publication.Address.Kind, publication.Address.Name));
    }
}
