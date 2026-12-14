using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Storage;

/// <summary>Retains the established Artifact publication boundary while selecting the actual representation explicitly.</summary>
public sealed class StoragePublicationGateway(LocalStoragePublicationGateway local, IStorageDocumentGateway documents,
    IStorageResolver storages, ICurrentRequestContext current, TimeProvider? clock = null,
    StorageContentOptions? options = null, IStorageStructuredMaterialization? structured = null,
    AscStructuredIngestionLimits? ingestionLimits = null, StoreService? stores = null) : IStoragePublicationGateway
{
    private readonly StorageContentOptions limits = options ?? new();
    private readonly AscStructuredIngestionLimits documentLimits = ingestionLimits ?? new();
    public async Task ValidateAsync(StorageContentRequest target, CancellationToken ct)
    {
        if (target.DocumentCollection is null) { await local.ValidateAsync(target, ct); return; }
        var collection = await ResolveDocumentTargetAsync(target, ct);
        var description = await documents.DescribeAsync(collection, ct);
        if (!description.Capabilities.ImmutablePublications || !description.Policy.Publish || !description.Policy.Get
            || !description.Policy.Query || description.QueryProfiles.Count == 0)
            throw new StorageException("storage_document_publication_unsupported", "Structured output requires retained immutable publication, read and a compatible query profile.");
    }
    public Task<StoragePublicationReference> PrepareAsync(StorageContentRequest target, string id, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        if (target.DocumentCollection is not null) throw new StorageException("storage_document_publication_required", "Structured output uses the document publication pipeline.");
        return local.PrepareAsync(target, id, content, ct);
    }
    public async Task<StoragePublicationReference> PrepareRecordsAsync(StorageContentRequest target, string id,
        IReadOnlyList<JsonElement> records, CancellationToken ct, DateTimeOffset? notAfter = null)
    {
        var aggregate = StorageRecordSets.Encode(records);
        if (aggregate.Length > Math.Min(limits.MaximumObjectBytes, Math.Min(limits.MaximumWriteBytes, target.Policy.MaximumWriteBytes)))
            throw new StorageException("storage_publication_limit", "The record set exceeds the publication limit.");
        if (target.DocumentCollection is null) return await local.PrepareRecordsAsync(target, id, records, ct, notAfter);
        await ValidateAsync(target, ct);
        var resolved = await storages.ResolveAsync(target.Storage, target.Consumer, ct);
        var collection = await ResolveDocumentTargetAsync(target, ct);
        var identity = StorageRecordSets.Digest(Encoding.UTF8.GetBytes(id));
        var values = records.Select((record, index) => new StorageDocumentValue(identity + "-" + index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture), string.Empty, record)).ToArray();
        var publication = await documents.PrepareAsync(collection,
            "records-" + identity, values, "records-" + identity, notAfter ?? (clock ?? TimeProvider.System).GetUtcNow().AddMinutes(4), ct);
        return new(target, "records-" + identity, publication.Publication.Digest, aggregate.Length, StorageRecordSets.Digest(aggregate))
        {
            Binding = new(resolved.Type, resolved.ConnectedService, resolved.ConnectedServiceType,
                StorageDigests.Schema(JsonSerializer.SerializeToElement(resolved.Bindings)),
                StorageDigests.Schema(JsonSerializer.SerializeToElement(resolved.Documents)), "asc.document-publication/1"),
            Records = new(values.Select(value =>
            {
                var bytes = StorageDocumentEncoding.Encode(value.Value);
                return new StorageRecordMember(value.Id, bytes.Length, StorageRecordSets.Digest(bytes));
            }).ToArray(), publication)
        };
    }

    private async Task<StorageDocumentTarget> ResolveDocumentTargetAsync(StorageContentRequest target, CancellationToken ct)
    {
        if (stores is null || target.DocumentCollection is not { } collection)
            throw new StorageException("store_collection_unavailable", "The publication requires a Store collection.");
        var resolved = await stores.ResolveCollectionAsync(collection, target.Consumer, ct);
        if (resolved.Store.Definition.Storage != target.Storage)
            throw new StorageException("store_collection_storage_mismatch", "The collection is not on the selected Storage.", 403);
        return new(target.Storage, target.Consumer, collection, resolved.Collection.Policy);
    }
    public async Task SealAsync(StoragePublicationReference reference, CancellationToken ct)
    {
        if (reference.Records is not null)
        {
            var members = RecordMembers(reference);
            if (reference.Records.DocumentPublication is { } batch) await documents.SealAsync(batch, ct);
            else foreach (var member in members) await local.SealAsync(member, ct);
        }
        else if (reference.Document is { } document) await documents.SealAsync(document.Publication, ct);
        else await local.SealAsync(reference, ct);
    }
    public async Task<ReadOnlyMemory<byte>> ReadAsync(StoragePublicationReference reference, long offset, int length, CancellationToken ct)
    {
        if (reference.Store is not null)
        {
            if (structured is null)
                throw new StorageException("storage_structured_materialization_unavailable", "Structured materialization is unavailable.");
            return await structured.ReadAsync(reference, offset, length, ct);
        }
        if (reference.Records is not null)
        {
            if (reference.Length > limits.MaximumObjectBytes || offset < 0 || offset > reference.Length
                || length < 1 || length > Math.Min(limits.MaximumReadBytes, reference.Target.Policy.MaximumReadBytes))
                throw new StorageException("storage_publication_range_invalid", "The record read exceeds its bounds.");
            var members = RecordMembers(reference);
            using var aggregate = new MemoryStream();
            if (reference.Records.DocumentPublication is not { } batch || members.Count < 2
                || !await ReadDocumentRecordSetAsync(aggregate, batch, reference.Records.Members, ct))
            {
                aggregate.WriteByte((byte)'[');
                foreach (var member in members)
                {
                    if (aggregate.Length > 1) aggregate.WriteByte((byte)',');
                    long position = 0;
                    do
                    {
                        var chunk = await ReadAsync(member, position, (int)Math.Min(member.Length - position,
                            Math.Min(limits.TransferChunkBytes, Math.Min(limits.MaximumReadBytes, member.Target.Policy.MaximumReadBytes))), ct);
                        if (chunk.Length == 0 || chunk.Length > member.Length - position)
                            throw new StorageException("storage_record_integrity", "The record member is incomplete.");
                        await aggregate.WriteAsync(chunk, ct);
                        position += chunk.Length;
                    } while (position < member.Length);
                }
                aggregate.WriteByte((byte)']');
            }
            var aggregateBytes = aggregate.ToArray();
            if (aggregateBytes.Length != reference.Length || StorageRecordSets.Digest(aggregateBytes) != reference.Sha256)
                throw new StorageException("storage_record_integrity", "The logical record collection differs from its evidence.");
            return aggregateBytes.AsMemory((int)offset, (int)Math.Min(length, aggregateBytes.Length - offset));
        }
        if (reference.Document is not { } document) return await local.ReadAsync(reference, offset, length, ct);
        if (reference.Target.Storage != document.Publication.Target.Storage || reference.Target.DocumentCollection != document.Publication.Target.Collection
            || reference.Key != document.DocumentId || reference.Version != document.Revision || reference.Length < 0 || reference.Length > documentLimits.MaximumDocumentBytes
            || offset < 0 || offset > reference.Length || length < 1)
            throw new StorageException("storage_document_reference_invalid", "The exact document materialization evidence is inconsistent.");
        var target = ReadTarget(document.Publication.Target);
        await documents.ValidatePublicationAsync(document.Publication with { Target = target }, ct);
        var result = await documents.GetAsync(target, document.DocumentId, document.Revision, ct);
        var bytes = StorageDocumentEncoding.Encode(result.Value);
        if (bytes.Length != reference.Length || Convert.ToHexStringLower(SHA256.HashData(bytes)) != reference.Sha256)
            throw new StorageException("storage_document_integrity", "The structured document differs from its Artifact evidence.");
        return bytes.AsMemory((int)offset, (int)Math.Min(length, bytes.Length - offset));
    }
    private async Task<bool> ReadDocumentRecordSetAsync(MemoryStream aggregate, StorageDocumentPublicationReference batch,
        IReadOnlyList<StorageRecordMember> members, CancellationToken ct)
    {
        var target = ReadTarget(batch.Target);
        if (target.DocumentIds is not null || batch.QueryProfile.Encoding != "odata-options+json") return false;
        var description = await documents.DescribeAsync(target, ct);
        if (!description.Capabilities.DocumentSelection || !description.Policy.Get || !description.Policy.Query
            || !description.QueryProfiles.Any(profile => profile.Id == batch.QueryProfile.Id
                && profile.Version == batch.QueryProfile.Version && profile.Encoding == batch.QueryProfile.Encoding)) return false;

        await documents.ValidatePublicationAsync(batch with { Target = target }, ct);
        var query = JsonSerializer.SerializeToElement(new { });
        var maximumPageSize = Math.Min(description.Policy.MaximumPageSize, documentLimits.MaximumSelectedDocumentIds);
        aggregate.WriteByte((byte)'[');
        // Keep each authorized read subset bounded and never include a sibling record set.
        foreach (var chunk in members.Chunk(maximumPageSize))
        {
            var subset = target with { DocumentIds = chunk.Select(member => member.Id).ToArray() };
            var expected = chunk.ToDictionary(member => member.Id, StringComparer.Ordinal);
            var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            string? cursor = null;
            var pageSize = chunk.Length;
            while (true)
            {
                StorageDocumentPage page;
                try
                {
                    page = await documents.QueryAsync(subset, new(Guid.NewGuid().ToString("N"), batch.QueryProfile, query, pageSize, cursor), ct);
                }
                catch (StorageException exception) when (exception.Code == "storage_documents_limit_exceeded" && pageSize > 1)
                {
                    pageSize = Math.Max(1, pageSize / 2);
                    continue;
                }
                if (page.Groups.Count != 0) throw RecordIntegrity();
                foreach (var document in page.Documents)
                {
                    if (!expected.TryGetValue(document.Id, out var member) || document.Revision != batch.Publication.Digest)
                        throw RecordIntegrity();
                    var bytes = StorageDocumentEncoding.Encode(document.Value);
                    if (bytes.Length != member.Length || StorageRecordSets.Digest(bytes) != member.Sha256
                        || !contents.TryAdd(member.Id, bytes)) throw RecordIntegrity();
                }
                if (page.Cursor is null) break;
                if (page.Documents.Count == 0 || contents.Count == chunk.Length) throw RecordIntegrity();
                cursor = page.Cursor;
            }
            if (contents.Count != chunk.Length) throw RecordIntegrity();
            foreach (var member in chunk)
            {
                if (aggregate.Length > 1) aggregate.WriteByte((byte)',');
                await aggregate.WriteAsync(contents[member.Id], ct);
            }
        }
        aggregate.WriteByte((byte)']');
        return true;
    }

    private static StorageException RecordIntegrity() =>
        new("storage_record_integrity", "The logical record collection differs from its evidence.");

    public async Task<bool> RetireAsync(StoragePublicationReference reference, CancellationToken ct)
    {
        if (reference.Store is not null)
        {
            if (structured is null)
                throw new StorageException("storage_structured_materialization_unavailable", "Structured materialization is unavailable.");
            return await structured.RetireAsync(reference, ct);
        }
        if (reference.Records is not null)
        {
            var members = RecordMembers(reference);
            if (reference.Records.DocumentPublication is { } batch) { await documents.RetireAsync(batch, ct); return true; }
            var success = true;
            foreach (var member in members) success &= await local.RetireAsync(member, ct);
            return success;
        }
        if (reference.Document is not { } document) return await local.RetireAsync(reference, ct);
        await documents.RetireAsync(document.Publication, ct); return true;
    }
    private static IReadOnlyList<StoragePublicationReference> RecordMembers(StoragePublicationReference reference)
    {
        try { return StorageRecordSets.Members(reference); }
        catch (ArgumentException)
        { throw new StorageException("storage_record_reference_invalid", "The exact record membership evidence is inconsistent."); }
    }

    private StorageDocumentTarget ReadTarget(StorageDocumentTarget target)
    {
        var scope = current.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(current.Current.TenantId),
            _ => ResourceScopeRef.Workspace(current.Current.WorkspaceId)
        };
        return target with
        {
            Consumer = target.Consumer with { ConsumerScopeRef = scope },
            Policy = target.Policy with { Put = false, Delete = false, Publish = false }
        };
    }
}
