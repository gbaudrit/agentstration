using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Storage;

internal sealed class StorePublicationQuery(StoreService spaces, StructuredStoreStorage storage, AscStructuredIngestionLimits limits) : IStorePublicationQuery
{
    public async Task<StorageDocumentDescription> DescribeAsync(StoreMaterializationReference publication,
        StorageResolutionContext consumer, CancellationToken ct, Guid? readModelRevisionUid = null)
    {
        var (target, original) = await ResolveAsync(publication, readModelRevisionUid, ct);
        return await storage.ExecuteAsync(target, consumer, "inspect", null, Proof(publication), false, async (client, token) =>
        {
            var proof = Proof(publication);
            var confirmed = await client.InspectAsync(new("inspect-publication", proof.Id, proof.Digest), token);
            if (confirmed.Count != proof.Count || confirmed.SchemaDigest != proof.SchemaDigest)
                throw Invalid();
            return Describe(client.Description, target);
        }, ct, original);
    }

    public async Task<StorageDocumentDescription> DescribeModelAsync(StoreReference reference, Guid entitySetUid,
        StorageResolutionContext consumer, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(reference, entitySetUid, ct);
        return await storage.ExecuteAsync(target, consumer, "describe", null, null, false,
            (client, _) => Task.FromResult(Describe(client.Description, target)), ct);
    }

    public async Task<StorageDocumentDescription> DescribeRetainedModelAsync(StoreMaterializationReference publication,
        StorageResolutionContext consumer, CancellationToken ct)
    {
        var (target, _) = await ResolveAsync(publication, null, ct);
        return await storage.ExecuteAsync(target, consumer, "describe", null, Proof(publication), false,
            (client, _) => Task.FromResult(Describe(client.Description, target)), ct);
    }

    public async Task<JsonElement> DescribeRecordSchemaAsync(StoreReference reference, Guid entitySetUid, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(reference, entitySetUid, ct);
        return JsonSerializer.SerializeToElement(ODataRecordSchema.ObjectSchema(Profile(target).RootType));
    }

    private StorageDocumentDescription Describe(AscDocumentDescription description, StoreModelTarget target)
    {
        var policy = description.Policy;
        var profiles = description.QueryProfiles.Select(profile => new StorageQueryProfilePin(profile.Reference.Id,
            profile.Reference.Version, profile.Reference.Encoding, profile.Reference.ModelDigest)).ToArray();
        var capabilities = new StorageDocumentCapabilities(policy.Get, false, false, policy.Query, description.ImmutablePublications,
            profiles.Select(profile => new StorageQueryProfile(profile.Id, profile.Version, profile.Encoding)).ToArray());
        return new(capabilities,
            new(policy.Get, false, false, policy.Query, false, policy.MaximumPageSize, policy.MaximumDocumentBytes,
                policy.MaximumResultBytes, policy.QueryProfiles), profiles, JsonSerializer.SerializeToElement(ODataRecordSchema.ObjectSchema(Profile(target).RootType)), description.SchemaDigest)
        {
            SchemaSnapshot = target.Revision.Model,
            EntitySet = target.EntitySet.Name,
            ModelVersion = target.Revision.Version,
            QueryOptions = description.QueryProfiles.FirstOrDefault(profile => profile.Reference.Id == ODataDocumentProfile.Id)?.InputSchema,
            QueryOperations = description.QueryProfiles.Where(profile => profile.Reference.Id == ODataDocumentProfile.Id)
                .SelectMany(profile => profile.Features).Distinct(StringComparer.Ordinal).ToArray()
        };
    }

    public async Task<StorageQueryProfilePin> ValidateQueryAsync(StoreReference reference, Guid entitySetUid,
        JsonElement query, StorageQueryProfilePin? requestedProfile, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(reference, entitySetUid, ct);
        var profile = Profile(target);
        var accepted = profile.Descriptor.Reference;
        var pin = new StorageQueryProfilePin(accepted.Id, accepted.Version, accepted.Encoding, accepted.ModelDigest);
        if (requestedProfile is not null && requestedProfile != pin)
            throw new StoreException("knowledge_snapshot_query_profile_mismatch", "The query profile differs from the exact adopted model.");
        try { _ = profile.Parse(query); }
        catch (AscException ex) when (ex.Code is "invalid_query" or "unsupported_query" or "limit_exceeded")
        { throw new StoreException(ex.Code, ex.Message) { IsPublicDiagnostic = true }; }
        return pin;
    }

    private ODataDocumentProfile Profile(StoreModelTarget target)
    {
        var model = target.Revision.Model;
        var report = BuiltinCsdlJsonFormatHandler.Parse(model.Content, model.Dialect, CancellationToken.None, out var edm);
        var set = edm?.EntityContainer?.FindEntitySet(target.EntitySet.Name);
        return report.IsValid && edm is not null && set is not null
            ? new(model.Content, edm, set, limits)
            : throw Invalid();
    }

    public async Task<StorageDocumentPage> QueryAsync(StoreMaterializationReference publication,
        StorageResolutionContext consumer, StorageDocumentQuery request, CancellationToken ct, Guid? readModelRevisionUid = null)
    {
        var (target, original) = await ResolveAsync(publication, readModelRevisionUid, ct);
        return await storage.ExecuteAsync(target, consumer, "query", null, Proof(publication), false, async (client, token) =>
        {
            var proof = Proof(publication);
            var confirmed = await client.InspectAsync(new("inspect-publication", proof.Id, proof.Digest), token);
            if (confirmed.Count != proof.Count || confirmed.SchemaDigest != proof.SchemaDigest)
                throw Invalid();
            var profile = new AscQueryProfileReference(request.Profile.Id, request.Profile.Version, request.Profile.Encoding, request.Profile.ModelDigest);
            var page = await client.QueryAsync(new(request.RequestId, profile, request.Query, request.PageSize, request.Cursor), token);
            return new StorageDocumentPage(page.Documents.Select(record => new StorageDocumentValue(record.Id, record.Revision, record.Value)).ToArray(),
                page.Groups, page.Cursor);
        }, ct, original, requiredOperation: "inspect");
    }

    private async Task<(StoreModelTarget Target, StoreModelRevision? Original)> ResolveAsync(
        StoreMaterializationReference publication, Guid? readModelRevisionUid, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(new(publication.Address, publication.StoreUid, publication.ModelRevisionUid), publication.EntitySetUid, ct);
        if (AscStructuredEvidence.Digest(target.Revision.Model.Content) != publication.ModelDigest)
            throw Invalid();
        if (readModelRevisionUid is null || readModelRevisionUid == target.Revision.Uid) return (target, null);
        var revisions = target.Space.ModelRevisions.SkipWhile(revision => revision.Uid != target.Revision.Uid).Skip(1);
        var newer = revisions.SingleOrDefault(revision => revision.Uid == readModelRevisionUid)
            ?? throw Invalid();
        var entitySet = newer.EntitySets.SingleOrDefault(set => set.Uid == target.EntitySet.Uid) ?? throw Invalid();
        if (AscStructuredEvidence.Digest(newer.Model.Content) == publication.ModelDigest) return (new(target.Space, newer, entitySet), null);
        return (new(target.Space, newer, entitySet), target.Revision);
    }

    private static AscDocumentPublication Proof(StoreMaterializationReference publication) =>
        new(publication.PublicationId, publication.PublicationDigest, publication.Members.Count, publication.ModelDigest);

    private static StoreException Invalid() => new("store_publication_evidence_invalid", "Publication evidence does not match its adopted model.");
}
