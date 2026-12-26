using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Storage.Contracts;

public sealed record StorageQueryProfile(string Id, string Version, string Encoding);
public sealed record StorageStructuredCapability(string ModelFormat, string ModelDialect,
    StorageQueryProfile Ingestion, StorageQueryProfile Query, IReadOnlyList<string> SupportedConstructs);

public sealed record StorageDocumentCapabilities(bool Get, bool Put, bool Delete, bool Query,
    bool ImmutablePublications, IReadOnlyList<StorageQueryProfile> QueryProfiles)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DocumentSelection { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StorageStructuredCapability>? Structured { get; init; }
}
public sealed record StorageDocumentPolicy(bool Get = true, bool Put = false, bool Delete = false,
    bool Query = true, bool Publish = false, int MaximumPageSize = 50, int MaximumDocumentBytes = 65536,
    int MaximumResultBytes = 196608, IReadOnlyList<string>? QueryProfiles = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? WriteModes { get; init; }
}
public sealed record StoreDocumentCollection
{
    public Guid Uid { get; init; }
    public required string Name { get; init; }
    public required string DisplayName { get; init; }
    public bool Enabled { get; init; } = true;
    public JsonElement Schema { get; init; } = JsonSerializer.SerializeToElement(new { type = "object" });
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SchemaBinding? SchemaBinding { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SchemaBindingSnapshot? SchemaSnapshot { get; init; }
    public StorageDocumentPolicy Policy { get; init; } = new(Query: false, QueryProfiles: []);
}
public sealed record StoreDocumentCollectionReference(ScopedResourceAddress Store, Guid StoreUid, Guid CollectionUid);

public sealed record StorageDocumentTarget(StorageRevisionReference Storage, StorageResolutionContext Consumer,
    StoreDocumentCollectionReference Collection, StorageDocumentPolicy Policy, string? Publication = null)
{
    [JsonIgnore]
    public Guid CollectionUid => Collection.CollectionUid;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? DocumentIds { get; init; }
}
public sealed record StorageQueryProfilePin(string Id, string Version, string Encoding, string ModelDigest);
public sealed record StorageDocumentValue(string Id, string Revision, JsonElement Value);
public sealed record StorageDocumentQuery(string RequestId, StorageQueryProfilePin Profile, JsonElement Query,
    int PageSize = 50, string? Cursor = null);
public sealed record StorageDocumentPage(IReadOnlyList<StorageDocumentValue> Documents, IReadOnlyList<JsonElement> Groups, string? Cursor = null);
public sealed record StorageDocumentWrite(string RequestId, DateTimeOffset NotAfter, string Id, JsonElement Value, string? ExpectedRevision = null);
public sealed record StorageDocumentDelete(string RequestId, DateTimeOffset NotAfter, string Id, string ExpectedRevision);
public sealed record StorageDocumentPublication(string Id, string Digest, int Count, string SchemaDigest);
public sealed record StorageDocumentPublicationReference(StorageDocumentTarget Target, StorageDocumentPublication Publication,
    StorageQueryProfilePin QueryProfile)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SchemaBindingSnapshot? SchemaSnapshot { get; init; }
}
public sealed record StorageDocumentDescription(StorageDocumentCapabilities Capabilities, StorageDocumentPolicy Policy,
    IReadOnlyList<StorageQueryProfilePin> QueryProfiles, JsonElement Schema, string SchemaDigest)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SchemaBindingSnapshot? SchemaSnapshot { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EntitySet { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? QueryOptions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? QueryOperations { get; init; }
}

/// <summary>Shared API/Flow/Tool boundary. Metadata inspection performs no physical I/O or Secret resolution.</summary>
public interface IStorageDocumentGateway
{
    Task<StorageDocumentDescription> DescribeAsync(StorageDocumentTarget target, CancellationToken ct);
    Task<StorageDocumentValue> GetAsync(StorageDocumentTarget target, string id, string? revision, CancellationToken ct);
    Task<StorageDocumentValue> PutAsync(StorageDocumentTarget target, StorageDocumentWrite request, CancellationToken ct);
    Task<StorageDocumentValue> DeleteAsync(StorageDocumentTarget target, StorageDocumentDelete request, CancellationToken ct);
    Task<StorageDocumentPage> QueryAsync(StorageDocumentTarget target, StorageDocumentQuery request, CancellationToken ct);
    Task<StorageDocumentPublicationReference> PrepareAsync(StorageDocumentTarget target, string publicationId,
        IReadOnlyList<StorageDocumentValue> documents, string requestId, DateTimeOffset notAfter, CancellationToken ct);
    Task<StorageDocumentPublicationReference> PrepareWithProgressAsync(StorageDocumentTarget target, string publicationId,
        IReadOnlyList<StorageDocumentValue> documents, string requestId, DateTimeOffset notAfter,
        IProgress<(int Processed, int Total)> progress, CancellationToken ct) =>
        PrepareAsync(target, publicationId, documents, requestId, notAfter, ct);
    Task SealAsync(StorageDocumentPublicationReference reference, CancellationToken ct);
    Task ValidatePublicationAsync(StorageDocumentPublicationReference reference, CancellationToken ct);
    Task RetireAsync(StorageDocumentPublicationReference reference, CancellationToken ct);
}
