using System.Text.Json;

namespace Agentstration.Asc.Abstractions;

/// <summary>Additional set, mapping and permitted route resolved by the trusted binding host.</summary>
public sealed record AscRelatedSetBinding(string EntitySetId, string EntitySetName, AscModelDefinition Mapping, string Navigation, IReadOnlyList<string>? ParentReadProperties = null);

public sealed record AscRelatedIngestReceipt(AscDataSpaceTarget ChildTarget, AscDataSpaceTarget ParentTarget,
    AscDocumentPublication ChildPublication, AscDocumentPublication ParentPublication, string InputDigest,
    IReadOnlyList<AscMaterializationReference> Members);

public sealed record AscRelatedRead(string RequestId, string RecordId);
public sealed record AscRelatedRecord(AscDataSpaceTarget Target, string PublicationId, string PublicationDigest, AscDocument Record);

public interface IAscRelatedPublications
{
    ValueTask<AscRelatedIngestReceipt> PublishRelatedAsync(AscDocumentContext context, AscStructuredIngest request, CancellationToken ct);
    ValueTask<AscRelatedRecord> FollowRelatedAsync(AscDocumentContext context, AscRelatedRead request, CancellationToken ct);
}
