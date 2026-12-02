using Agentstration.Asc.Abstractions;
using Agentstration.DataSpaces;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Storage;

internal sealed class DataSpaceMaterialization(
    DataSpaceService spaces, StructuredDataSpaceStorage storage, IResourceScopeOperations scopes,
    ICurrentRequestContext current, IAuthorizationService authorization, StorageContentOptions options) : IStorageStructuredMaterialization
{
    internal async Task<byte[]> CollectAsync(DataSpaceModelTarget target, StorageResolutionContext consumer,
        DataSpaceMaterializationReference evidence, CancellationToken ct)
    {
        if (evidence.Members is not { } members
            || members.Select(member => member.Id).Distinct(StringComparer.Ordinal).Count() != members.Count)
            throw Invalid();
        var publication = Proof(evidence);
        return await storage.ExecuteAsync(target, consumer, null, publication, false, async (client, token) =>
        {
            await client.InspectAsync(new("inspect-publication", publication.Id, publication.Digest), token);
            using var aggregate = new MemoryStream();
            aggregate.WriteByte((byte)'[');
            foreach (var member in members)
            {
                var record = await client.GetAsync(new("get-" + member.Id, member.Id), token);
                if (AscStructuredEvidence.Digest(record.Value) != member.Digest)
                    throw Invalid();
                var bytes = StorageDocumentEncoding.Encode(record.Value);
                if (aggregate.Length + bytes.Length + 2 > options.MaximumObjectBytes)
                    throw new StorageException("storage_content_limit_exceeded", "The retained record collection exceeds its byte limit.");
                if (aggregate.Length > 1) aggregate.WriteByte((byte)',');
                await aggregate.WriteAsync(bytes, token);
            }
            aggregate.WriteByte((byte)']');
            return aggregate.ToArray();
        }, ct);
    }

    public async Task<ReadOnlyMemory<byte>> ReadAsync(StoragePublicationReference reference, long offset, int length, CancellationToken ct)
    {
        var proof = reference.DataSpace ?? throw Invalid();
        if (offset < 0 || offset > reference.Length || length < 1
            || length > Math.Min(options.MaximumReadBytes, reference.Target.Policy.MaximumReadBytes)
            || reference.Key != proof.PublicationId || reference.Version != proof.PublicationDigest || !reference.Target.Policy.Read)
            throw Invalid();
        var (target, consumer) = await ResolveAsync(reference, proof, ct);
        var bytes = await CollectAsync(target, consumer, proof, ct);
        if (bytes.LongLength != reference.Length || StorageRecordSets.Digest(bytes) != reference.Sha256)
            throw Invalid();
        return bytes.AsMemory((int)offset, (int)Math.Min(length, bytes.LongLength - offset));
    }

    public async Task<bool> RetireAsync(StoragePublicationReference reference, CancellationToken ct)
    {
        var proof = reference.DataSpace ?? throw Invalid();
        if (current.AccessMode != ControlPlaneAccessMode.System)
            await authorization.EnsurePermissionAsync(current.Current, AuthorizationPermissions.ResourcesWrite, ct);
        var (target, consumer) = await ResolveAsync(reference, proof, ct);
        var publication = Proof(proof);
        await storage.ExecuteAsync(target, consumer, null, publication, true,
            (client, token) => client.RetireAsync(new("retire-publication", publication.Id, publication.Digest), token), ct);
        return true;
    }

    private async Task<(DataSpaceModelTarget, StorageResolutionContext)> ResolveAsync(
        StoragePublicationReference reference, DataSpaceMaterializationReference proof, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(new(proof.Address, proof.DataSpaceUid, proof.ModelRevisionUid), proof.EntitySetUid, ct);
        if (target.Space.Definition.Storage != reference.Target.Storage
            || AscStructuredEvidence.Digest(target.Revision.Model.Content) != proof.ModelDigest)
            throw Invalid();
        var scope = scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace);
        return (target, reference.Target.Consumer with { ConsumerScopeRef = scope });
    }

    private static AscDocumentPublication Proof(DataSpaceMaterializationReference proof) =>
        new(proof.PublicationId, proof.PublicationDigest, proof.Members.Count, proof.ModelDigest);

    private static StorageException Invalid() =>
        new("storage_structured_reference_invalid", "The exact structured publication evidence is inconsistent.");
}
