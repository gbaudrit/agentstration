using Agentstration.Asc.Abstractions;
using Agentstration.DataSpaces;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Storage;

internal sealed class DataSpacePublicationQuery(DataSpaceService spaces, StructuredDataSpaceStorage storage) : IDataSpacePublicationQuery
{
    public async Task<StorageDocumentDescription> DescribeAsync(DataSpaceMaterializationReference publication,
        StorageResolutionContext consumer, CancellationToken ct, Guid? readModelRevisionUid = null)
    {
        var (target, original) = await ResolveAsync(publication, readModelRevisionUid, ct);
        return await storage.ExecuteAsync(target, consumer, null, Proof(publication), false, async (client, token) =>
        {
            var proof = Proof(publication);
            var confirmed = await client.InspectAsync(new("inspect-publication", proof.Id, proof.Digest), token);
            if (confirmed.Count != proof.Count || confirmed.SchemaDigest != proof.SchemaDigest)
                throw Invalid();
            return Describe(client.Description, target);
        }, ct, original);
    }

    public async Task<StorageDocumentDescription> DescribeModelAsync(DataSpaceReference reference, Guid entitySetUid,
        StorageResolutionContext consumer, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(reference, entitySetUid, ct);
        return await storage.ExecuteAsync(target, consumer, null, null, false,
            (client, _) => Task.FromResult(Describe(client.Description, target)), ct);
    }

    private static StorageDocumentDescription Describe(AscDocumentDescription description, DataSpaceModelTarget target)
    {
        var policy = description.Policy;
        var profiles = description.QueryProfiles.Select(profile => new StorageQueryProfilePin(profile.Reference.Id,
            profile.Reference.Version, profile.Reference.Encoding, profile.Reference.ModelDigest)).ToArray();
        var capabilities = new StorageDocumentCapabilities(policy.Get, false, false, policy.Query, description.ImmutablePublications,
            profiles.Select(profile => new StorageQueryProfile(profile.Id, profile.Version, profile.Encoding)).ToArray());
        return new(capabilities,
            new(policy.Get, false, false, policy.Query, false, policy.MaximumPageSize, policy.MaximumDocumentBytes,
                policy.MaximumResultBytes, policy.QueryProfiles), profiles, description.DocumentSchema, description.SchemaDigest)
        { SchemaSnapshot = target.Revision.Model, EntitySet = target.EntitySet.Name };
    }

    public async Task<StorageDocumentPage> QueryAsync(DataSpaceMaterializationReference publication,
        StorageResolutionContext consumer, StorageDocumentQuery request, CancellationToken ct, Guid? readModelRevisionUid = null)
    {
        var (target, original) = await ResolveAsync(publication, readModelRevisionUid, ct);
        return await storage.ExecuteAsync(target, consumer, null, Proof(publication), false, async (client, token) =>
        {
            var proof = Proof(publication);
            var confirmed = await client.InspectAsync(new("inspect-publication", proof.Id, proof.Digest), token);
            if (confirmed.Count != proof.Count || confirmed.SchemaDigest != proof.SchemaDigest)
                throw Invalid();
            var profile = new AscQueryProfileReference(request.Profile.Id, request.Profile.Version, request.Profile.Encoding, request.Profile.ModelDigest);
            var page = await client.QueryAsync(new(request.RequestId, profile, request.Query, request.PageSize, request.Cursor), token);
            return new StorageDocumentPage(page.Documents.Select(record => new StorageDocumentValue(record.Id, record.Revision, record.Value)).ToArray(),
                page.Groups, page.Cursor);
        }, ct, original);
    }

    private async Task<(DataSpaceModelTarget Target, DataSpaceModelRevision? Original)> ResolveAsync(
        DataSpaceMaterializationReference publication, Guid? readModelRevisionUid, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(new(publication.Address, publication.DataSpaceUid, publication.ModelRevisionUid), publication.EntitySetUid, ct);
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

    private static AscDocumentPublication Proof(DataSpaceMaterializationReference publication) =>
        new(publication.PublicationId, publication.PublicationDigest, publication.Members.Count, publication.ModelDigest);

    private static DataSpaceException Invalid() => new("data_space_publication_evidence_invalid", "Publication evidence does not match its adopted model.");
}
