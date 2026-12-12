using System.Text.Json;
using Agentstration.DataSpaces;
using Agentstration.Knowledge.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Knowledge;

public sealed partial class KnowledgeAccessService
{
    public async Task<StorageDocumentDescription> DescribeDocumentsAsync(KnowledgeSourceId id, string? snapshotId,
        CancellationToken ct, KnowledgeContributionSelection? contribution = null, string? publicationId = null)
    {
        var source = await SourceAsync(id, KnowledgePermissions.DescribeDocuments, false, ct);
        var snapshot = await DocumentSnapshotAsync(source, snapshotId, ct);
        if (snapshot is not null)
        {
            var (_, retained) = DocumentPublication(snapshot, contribution, publicationId);
            return await DescribeRetainedModelAsync(retained, source, ct);
        }
        var (space, set) = DeclaredDocumentModel(source, contribution);
        return await DescribeModelAsync(space, set, source, ct);
    }

    private async Task<KnowledgeSnapshotResource?> DocumentSnapshotAsync(KnowledgeSourceResource source, string? snapshotId, CancellationToken ct)
    {
        var view = snapshotId is null ? await snapshots.GetActiveAuthorizedAsync(Id(source), ct)
            : (await snapshots.ListAuthorizedAsync(Id(source), ct)).SingleOrDefault(candidate => candidate.Snapshot.Name == snapshotId)
                ?? throw Error("knowledge_access_snapshot_not_found");
        return view?.Snapshot;
    }

    private async Task<StorageDocumentDescription> DescribeModelAsync(DataSpaceReference space, Guid set,
        KnowledgeSourceResource source, CancellationToken ct)
    {
        try { return await DocumentGateway().DescribeModelAsync(space, set, new(Consumer(), source.Address), ct); }
        catch (DataSpaceException error) { throw DocumentDiagnostic(error); }
    }

    private async Task<StorageDocumentDescription> DescribeRetainedModelAsync(DataSpaceMaterializationReference retained,
        KnowledgeSourceResource source, CancellationToken ct)
    {
        try { return await DocumentGateway().DescribeRetainedModelAsync(retained, new(Consumer(), source.Address), ct); }
        catch (DataSpaceException error) { throw DocumentDiagnostic(error); }
    }

    public Task<KnowledgeAccessResult> QueryDocumentsAsync(KnowledgeSourceId id,
        KnowledgeDocumentQueryRequest request, CancellationToken ct) =>
        QueryDocumentsAsync(id, request, waitForPreparation: false, ct);

    public async Task<KnowledgeAccessResult> QueryDocumentsAsync(KnowledgeSourceId id,
        KnowledgeDocumentQueryRequest request, bool waitForPreparation, CancellationToken ct)
    {
        var source = await SourceAsync(id, KnowledgePermissions.QueryDocuments, true, ct);
        var gateway = DocumentGateway();
        AccessToken token;
        KnowledgeSnapshotResource snapshot;
        StorageDocumentQuery query;
        string? publicationId;
        if (request.Cursor is { } cursor)
        {
            if (request.SnapshotId is not null || request.PreparationId is not null || request.Query is not null
                || request.PageSize is not null || request.PublicationId is not null)
                throw Error("knowledge_access_cursor_parameters");
            token = Open(cursor, "documents", source);
            ContinueContribution(token, request.Contribution);
            query = token.DocumentQuery ?? throw Error("knowledge_access_cursor_invalid");
            publicationId = token.PublicationId;
            if (request.Profile is not null && request.Profile != query.Profile)
                throw Error("knowledge_access_cursor_parameters");
            snapshot = await ContinueAsync(source, token, ct);
        }
        else
        {
            if (request.Query is null || request.PageSize is < 1)
                throw Error("knowledge_documents_query_invalid");
            publicationId = request.PublicationId;
            if (publicationId is { Length: < 1 or > 200 } || publicationId is not null && request.SnapshotId is null)
                throw new KnowledgeAccessException("knowledge_documents_publication_requires_snapshot", "Select an exact snapshotId when supplying publicationId.");
            var modelSnapshot = await DocumentSnapshotAsync(source, request.SnapshotId, ct);
            DataSpaceReference space;
            Guid set;
            if (modelSnapshot is not null && (request.SnapshotId is not null || !NeedsPreparation(source, modelSnapshot)))
            {
                var (_, retained) = DocumentPublication(modelSnapshot, request.Contribution, publicationId);
                space = new(retained.Address, retained.DataSpaceUid, retained.ModelRevisionUid);
                set = retained.EntitySetUid;
            }
            else (space, set) = DeclaredDocumentModel(source, request.Contribution);

            var profile = await ValidateDocumentQueryAsync(space, set, request.Query.Value, request.Profile, ct);
            var description = await DescribeModelAsync(space, set, source, ct);
            if (!description.Policy.Query || !description.QueryProfiles.Contains(profile))
                throw Error("knowledge_snapshot_query_profile_mismatch");
            var pageSize = request.PageSize ?? Math.Min(limits.DefaultDocumentPageSize, description.Policy.MaximumPageSize);
            if (pageSize > description.Policy.MaximumPageSize)
                throw new KnowledgeAccessException("invalid_query", $"pageSize exceeds this entity set's limit of {description.Policy.MaximumPageSize}.") { IsPublicDiagnostic = true };
            query = new(Guid.NewGuid().ToString("N"), profile, request.Query.Value, pageSize);
            var fingerprint = Hash(JsonSerializer.Serialize(new { request.Profile, request.Query, request.PageSize, request.Contribution }, Json));
            if (request.PreparationId is { } preparation
                && Open(preparation, "preparation", source).PreparationQueryHash != fingerprint)
                throw new KnowledgeAccessException("knowledge_documents_preparation_parameters", "Retry preparation with the same contribution, profile, query and page size.");

            var selection = await SelectAsync(source, request.SnapshotId, request.PreparationId,
                waitForPreparation ? limits.ToolPreparationWait : limits.ClientPreparationWait, ct);
            if (selection.Pending is { } pending)
            {
                return pending.State == "preparing" && pending.PreparationId is { } preparationId
                    ? pending with { PreparationId = Seal(Open(preparationId, "preparation", source) with { PreparationQueryHash = fingerprint }) }
                    : pending;
            }
            snapshot = selection.Snapshot!;
            token = (await SessionAsync(source, snapshot, "documents", ct)) with { Contribution = request.Contribution };
            var cursorExpiry = clock.GetUtcNow().Add(limits.DocumentCursorLifetime);
            token = token with { Expires = token.Expires < cursorExpiry ? token.Expires : cursorExpiry };
        }

        var (artifact, publication) = DocumentPublication(snapshot, request.Contribution, publicationId);
        StorageDocumentPage page;
        try
        {
            var reference = artifact.Content!;
            var consumer = reference.Target.Consumer with { ConsumerScopeRef = Consumer() };
            // Recheck the exact adopted model and access, including for cursor continuations.
            await ValidateDocumentQueryAsync(new(publication.Address, publication.DataSpaceUid, publication.ModelRevisionUid),
                publication.EntitySetUid, query.Query, query.Profile, ct);
            page = await gateway.QueryAsync(publication, consumer, query with { RequestId = Guid.NewGuid().ToString("N") }, ct);
        }
        catch (DataSpaceException error) { throw DocumentDiagnostic(error); }
        var lineage = publication.Members.Select((member, index) => new KnowledgeDocumentRecord(member.Id, artifact.ArtifactId, index))
            .ToDictionary(member => member.DocumentId, StringComparer.Ordinal);
        if (page.Documents.Any(document => !lineage.ContainsKey(document.Id)))
            throw Error("knowledge_snapshot_documents_outside");
        var next = page.Cursor is null ? null : Seal(token with
        {
            PublicationId = publication.PublicationId,
            DocumentQuery = query with { Cursor = page.Cursor }
        });
        return new()
        {
            Contribution = request.Contribution,
            DocumentArtifacts = page.Documents.ToDictionary(d => d.Id, _ => artifact.ArtifactId),
            State = page.Documents.Count == 0 && page.Groups.Count == 0 && next is null ? "empty" : "ready",
            SourceUid = source.Uid,
            SnapshotId = snapshot.Name,
            PublishedAt = snapshot.PublishedAt,
            DocumentPage = page with { Cursor = null },
            QueryProfile = query.Profile,
            Records = page.Documents.Select(document => lineage[document.Id]).ToArray(),
            NextCursor = next,
            CursorExpiresAt = next is null ? null : token.Expires,
            EndOfSelection = next is null
        };
    }

    private async Task<StorageQueryProfilePin> ValidateDocumentQueryAsync(DataSpaceReference reference, Guid set, JsonElement query, StorageQueryProfilePin? profile, CancellationToken ct)
    {
        try { return await DocumentGateway().ValidateQueryAsync(reference, set, query, profile, ct); }
        catch (DataSpaceException error) { throw DocumentDiagnostic(error); }
    }

    private static (KnowledgeSnapshotArtifact Artifact, DataSpaceMaterializationReference Publication) DocumentPublication(
        KnowledgeSnapshotResource snapshot, KnowledgeContributionSelection? contribution, string? publicationId)
    {
        var selected = SelectContribution(snapshot, contribution);
        var publications = selected.Artifacts.Where(artifact => artifact.Content?.DataSpace is { } publication
            && (publicationId is null || publication.PublicationId == publicationId)).ToArray();
        if (publications.Length > 1)
            throw new KnowledgeAccessException("knowledge_documents_selection_required", "Select one contribution or supply the publicationId reported by describe.");
        if (publications.Length == 0) throw Error("knowledge_snapshot_documents_unsupported");
        return (publications[0], publications[0].Content!.DataSpace!);
    }

    internal static (DataSpaceReference Space, Guid Set)? ContributionModel(KnowledgeSourceResource source,
        KnowledgeContributionSelection selection)
    {
        var pin = source.Composition?.DataSources.SingleOrDefault(binding =>
            binding.BindingName == selection.BindingName && binding.DataSourceUid == selection.DataSourceUid);
        var design = source.Definition.StructuredOutput;
        var binding = source.Definition.DataSources.SingleOrDefault(input => input.Name == selection.BindingName);
        var transforms = binding is { TransformationFlow: not null } or { Transformations.Count: > 0 }
            || source.Definition.Transformations.Count > 0 || source.Definition.Compositions.Count > 0
            || source.Definition.ProjectionFlow is { Name: not "knowledge-projection-builtin" };
        if (pin is { DataSpace: { } reference, EntitySetUid: { } set } && (design is null || !transforms))
            return (reference, set);
        return design is null ? null : (design.Destination, design.EntitySetUid);
    }

    private static (DataSpaceReference Space, Guid Set) DeclaredDocumentModel(KnowledgeSourceResource source,
        KnowledgeContributionSelection? selection)
    {
        if (selection is not null && ContributionModel(source, selection) is { } model) return model;
        if (selection is null && source.Composition?.DataSources is [var input]
            && ContributionModel(source, new(input.BindingName, input.DataSourceUid)) is { } only) return only;
        throw new KnowledgeAccessException("knowledge_documents_selection_required", "Select a structured contribution before executing a query.");
    }

    private IDataSpacePublicationQuery DocumentGateway() =>
        structuredDocuments ?? throw Error("knowledge_documents_unavailable");

    private static KnowledgeAccessException DocumentDiagnostic(DataSpaceException error) =>
        error.IsPublicDiagnostic || error.Code == "knowledge_snapshot_query_profile_mismatch"
            ? new(error.Code, error.Message) { IsPublicDiagnostic = true }
            : Error(error.Code);
}
