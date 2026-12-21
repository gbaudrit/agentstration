using System.Text.Json;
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
            var retained = await client.InspectAsync(new("inspect-publication", publication.Id, publication.Digest), token);
            var expected = members.ToDictionary(member => member.Id, member => member.Digest, StringComparer.Ordinal);
            var encoded = new Dictionary<string, byte[]>(members.Count, StringComparer.Ordinal);
            long length = 2;
            void Append(AscDocument record)
            {
                if (!expected.TryGetValue(record.Id, out var digest) || AscStructuredEvidence.Digest(record.Value) != digest)
                    throw Invalid();
                var bytes = StorageDocumentEncoding.Encode(record.Value);
                length += bytes.Length + (encoded.Count == 0 ? 0 : 1);
                if (length > options.MaximumObjectBytes)
                    throw new StorageException("storage_content_limit_exceeded", "The retained record collection exceeds its byte limit.");
                if (!encoded.TryAdd(record.Id, bytes)) throw Invalid();
            }

            var profile = client.Description.QueryProfiles.FirstOrDefault(value => value.Reference.Encoding == "odata-options+json");
            if (members.Count > 1 && retained.Count == members.Count && client.Description.Policy.Get
                && client.Description.Policy.Query && profile is not null)
            {
                // A sealed publication can be read in pages while preserving the original member order.
                var query = JsonSerializer.SerializeToElement(new { });
                var size = Math.Min(client.Description.Policy.MaximumPageSize, members.Count);
                string? cursor = null;
                while (true)
                {
                    AscDocumentPage page;
                    try
                    {
                        page = await client.QueryAsync(new(Guid.NewGuid().ToString("N"), profile.Reference, query, size, cursor), token);
                    }
                    catch (AscException exception) when (exception.Code == "limit_exceeded" && size > 1)
                    {
                        size = Math.Max(1, size / 2);
                        continue;
                    }
                    foreach (var record in page.Documents) Append(record);
                    if (page.Groups.Count != 0 || page.Cursor is not null && (page.Documents.Count == 0 || encoded.Count == members.Count))
                        throw Invalid();
                    if (page.Cursor is null) break;
                    cursor = page.Cursor;
                }
            }
            else
            {
                foreach (var member in members)
                    Append(await client.GetAsync(new("get-" + member.Id, member.Id), token));
            }
            if (encoded.Count != members.Count) throw Invalid();

            using var aggregate = new MemoryStream((int)length);
            aggregate.WriteByte((byte)'[');
            foreach (var member in members)
            {
                if (aggregate.Length > 1) aggregate.WriteByte((byte)',');
                await aggregate.WriteAsync(encoded[member.Id], token);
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
