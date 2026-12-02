using System.Text.Json;
using Agentstration.Functions.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSpaces;

public sealed record StructuredIngestionDesign(
    DataSpaceReference Destination, Guid EntitySetUid, SchemaBinding LogicalSource,
    JsonElement Mapping, string MappingVersion = "1", SchemaVersionReference? TechnicalAdaptation = null);

public sealed record AcceptedStructuredIngestion(
    DataSpaceReference Destination, Guid EntitySetUid, SchemaBindingSnapshot LogicalSource, JsonElement Mapping,
    string MappingVersion, ScopedResourceAddress Producer, TransformationSchemaSnapshot? Adaptation);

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
    Task<StructuredIngestionReceipt> PrepareRetainedAsync(AcceptedStructuredIngestion plan, string publicationId,
        StructuredRetainedInput input, DateTimeOffset notAfter, CancellationToken ct);
    Task SealAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt, CancellationToken ct);
    Task<StoragePublicationReference> RetainAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt, CancellationToken ct);
}
