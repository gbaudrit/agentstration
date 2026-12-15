using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Functions.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Stores;

[method: JsonConstructor]
public sealed record StructuredIngestionDesign(StoreReference Destination, Guid EntitySetUid,
    string MappingVersion = "1", SchemaVersionReference? TechnicalAdaptation = null)
{
    public StructuredIngestionDesign(StoreReference Destination, Guid EntitySetUid, SchemaBinding LogicalSource,
        JsonElement Mapping, string MappingVersion = "1", SchemaVersionReference? TechnicalAdaptation = null)
        : this(Destination, EntitySetUid, MappingVersion, TechnicalAdaptation)
    {
        this.LogicalSource = LogicalSource;
        this.Mapping = Mapping;
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SchemaBinding? LogicalSource { get; init; }

    // Keep the absent mapping off the constructor defaults. OpenAPI exports defaults,
    // and an undefined JsonElement cannot be represented as a JSON value.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Mapping { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataMaterializationReference? Materialization { get; init; }
}

public sealed record AcceptedStructuredIngestion(
    StoreReference Destination, Guid EntitySetUid, SchemaBindingSnapshot LogicalSource, JsonElement Mapping,
    string MappingVersion, ScopedResourceAddress Producer, TransformationSchemaSnapshot? Adaptation)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataMaterializationReference? Materialization { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StoreProducerReference? ProducerRevision { get; init; }
}

public sealed record StructuredIngestionMember(string Id, string ContentDigest);

public sealed record StructuredIngestionReceipt(string PublicationId, string Digest, string ModelDigest,
    int Count, string SourceSchemaDigest, string InputDigest, string LogicalDigest, string MappingDigest, string MediaType, string? AdaptationDigest,
    IReadOnlyList<StructuredIngestionMember> Members);

public sealed record StructuredRetainedInput(StorageContentRequest Target, string Reference, string ExpectedSha256, string MediaType);

public interface IStructuredIngestion
{
    Task<AcceptedStructuredIngestion> AdmitAsync(StructuredIngestionDesign design, ScopedResourceAddress producer, CancellationToken ct);
    Task<StructuredIngestionReceipt> PrepareAsync(AcceptedStructuredIngestion plan, string publicationId,
        string mediaType, Stream data, DateTimeOffset notAfter, CancellationToken ct);
    Task<StructuredIngestionReceipt> PrepareWithProgressAsync(AcceptedStructuredIngestion plan, string publicationId,
        string mediaType, Stream data, DateTimeOffset notAfter, IProgress<(int Processed, int Total)> progress, CancellationToken ct) =>
        PrepareAsync(plan, publicationId, mediaType, data, notAfter, ct);
    Task<StructuredIngestionReceipt> PrepareRetainedAsync(AcceptedStructuredIngestion plan, string publicationId,
        StructuredRetainedInput input, DateTimeOffset notAfter, CancellationToken ct);
    /// <summary>Checks an upper bound for the retained reference before the prepared content becomes readable.</summary>
    Task ValidateRetentionSizeAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt,
        Action<StoragePublicationReference> validate, CancellationToken ct);
    Task SealAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt, CancellationToken ct);
    Task SealAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt, Guid executionUid,
        DateTimeOffset acquiredAt, CancellationToken ct) => SealAsync(plan, receipt, ct);
    Task RecordPublicationAsync(AcceptedStructuredIngestion plan, StoreProducerPublication publication, CancellationToken ct);
    Task<StoragePublicationReference> RetainAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt, CancellationToken ct);
}
