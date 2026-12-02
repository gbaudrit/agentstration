using Agentstration.Asc.Abstractions;
using Agentstration.DataSpaces;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Storage;

internal sealed class DataSpacePublicationQuery(DataSpaceService spaces, StructuredDataSpaceStorage storage) : IDataSpacePublicationQuery
{
    public async Task<StorageDocumentDescription> DescribeAsync(DataSpaceMaterializationReference publication,
        StorageResolutionContext consumer, CancellationToken ct)
    {
        var target = await ResolveAsync(publication, ct);
        return await storage.ExecuteAsync(target, consumer, null, Proof(publication), false, (client, _) =>
        {
            var description = client.Description;
            var policy = description.Policy;
            var profiles = description.QueryProfiles.Select(profile => new StorageQueryProfilePin(profile.Reference.Id,
                profile.Reference.Version, profile.Reference.Encoding, profile.Reference.ModelDigest)).ToArray();
            var capabilities = new StorageDocumentCapabilities(policy.Get, false, false, policy.Query, description.ImmutablePublications,
                profiles.Select(profile => new StorageQueryProfile(profile.Id, profile.Version, profile.Encoding)).ToArray());
            return Task.FromResult(new StorageDocumentDescription(capabilities,
                new(policy.Get, false, false, policy.Query, false, policy.MaximumPageSize, policy.MaximumDocumentBytes,
                    policy.MaximumResultBytes, policy.QueryProfiles), profiles, description.DocumentSchema, description.SchemaDigest)
            { SchemaSnapshot = target.Revision.Model });
        }, ct);
    }

    public async Task<StorageDocumentPage> QueryAsync(DataSpaceMaterializationReference publication,
        StorageResolutionContext consumer, StorageDocumentQuery request, CancellationToken ct)
    {
        var target = await ResolveAsync(publication, ct);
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
        }, ct);
    }

    private async Task<DataSpaceModelTarget> ResolveAsync(DataSpaceMaterializationReference publication, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(new(publication.Address, publication.DataSpaceUid, publication.ModelRevisionUid), publication.EntitySetUid, ct);
        if (AscStructuredEvidence.Digest(target.Revision.Model.Content) != publication.ModelDigest)
            throw Invalid();
        return target;
    }

    private static AscDocumentPublication Proof(DataSpaceMaterializationReference publication) =>
        new(publication.PublicationId, publication.PublicationDigest, publication.Members.Count, publication.ModelDigest);

    private static DataSpaceException Invalid() => new("data_space_publication_evidence_invalid", "Publication evidence does not match its adopted model.");
}
