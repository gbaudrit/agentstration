using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;

namespace Agentstration.Asc.Server;

public sealed partial class AscDocumentServer
{
    private static IAscStructuredMaterializer Materializer(IAscDocumentProvider provider) =>
        provider as IAscStructuredMaterializer
        ?? throw new AscException("unsupported_capability", "The provider cannot materialize the adopted model.");

    private async ValueTask<AscIngestionReceipt> IngestAsync(
        IAscDocumentProvider provider, AscDocumentContext context, AscStructuredIngest input, int maximumReceiptBytes, CancellationToken ct,
        AscNativeProfile? native = null, string? retainedDigest = null)
    {
        var binding = context.ModelBinding!;
        AscDocumentValidation.Identity(input.PublicationId);
        AscValidation.Deadline(input.NotAfter, clock, limits.DocumentRequestValidity);
        AscValidation.Require(input.Input is not null && AscStructuredEvidence.IsDigest(input.Input.Digest)
            && input.Input.AdaptationDigest == binding.Adaptation?.Digest, "invalid_input", "The original input evidence differs from the accepted adaptation.");
        AscValidation.RequestId(input.Input.MediaType);
        AscValidation.Require(input.LogicalData.ValueKind is JsonValueKind.Array or JsonValueKind.Object,
            "invalid_input", "Structured logical input must be an object or collection.");
        CheckLogicalInputSize(input.LogicalData);
        var mapper = Materializer(provider);
        AscValidation.Require(binding.Source is not null && binding.Mapping is not null && binding.IngestionProfile is not null
            && mapper.StructuredCapabilities.Any(c => c.ModelFormat == binding.Model.Format
                && c.ModelDialect == binding.Model.Dialect && c.Ingestion == binding.IngestionProfile),
            "unsupported_capability", "The provider does not implement the exact model and mapping combination.");
        var sourcePointer = binding.Mapping.Format == "structural-selection" && binding.Mapping.Content.ValueKind == JsonValueKind.Object
            && binding.Mapping.Content.TryGetProperty("sourcePointer", out var pointer) && pointer.ValueKind == JsonValueKind.String
            ? pointer.GetString() : null;
        var logicalDigest = AscStructuredEvidence.IngestionInputDigest(input.LogicalData, sourcePointer, limits);
        var accepted = await mapper.CheckModelAsync(context, ct);
        AscValidation.Require(accepted is not null && accepted.ModelDigest == binding.Model.Digest && accepted.Accepted,
            "incompatible_model", "The provider could not adopt the declared model and mapping.");

        var documents = await mapper.MaterializeAsync(context, input, ct);
        AscValidation.Require(documents is not null, "invalid_result", "The provider did not return a materialized collection.");
        if (documents.Count > limits.MaximumRecordsPerPublication)
            throw limits.PublicationCountExceeded(documents.Count, "ASC structured ingestion");
        AscValidation.Require(documents.Select(d => d.Id).Distinct(StringComparer.Ordinal).Count() == documents.Count,
            "invalid_input", "The projected collection contains duplicate keys.");
        foreach (var document in documents)
        {
            AscDocumentValidation.Identity(document.Id);
            AscDocumentValidation.Document(document.Value, context.Policy.MaximumDocumentBytes, limits);
        }

        ct.ThrowIfCancellationRequested();
        var digest = AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(new
        {
            context.Store,
            binding.Target,
            binding.IngestionProfile,
            Source = binding.Source.Digest,
            Mapping = binding.Mapping.Digest,
            Native = native,
            Retained = retainedDigest,
            Original = input.Input,
            Logical = logicalDigest
        }, AscContract.JsonOptions));
        var request = new AscDocumentPrepare(input.RequestId, input.NotAfter, input.PublicationId, documents) { IngestionDigest = digest };
        // The provider returns a fixed-width hexadecimal digest. The other publication fields are already known.
        var expectedPublication = new AscDocumentPublication(input.PublicationId, binding.Model.Digest, documents.Count, binding.Model.Digest);
        var receipt = new AscIngestionReceipt(binding.Target, expectedPublication, input.Input, logicalDigest,
            binding.Source.Digest, binding.Mapping.Digest, binding.IngestionProfile, documents.Select(document =>
                new AscMaterializationReference(binding.Target.EntitySetId, document.Id, AscStructuredEvidence.Digest(document.Value))).ToArray());
        var receiptBytes = Encoding.UTF8.GetByteCount(SerializeReply(input.RequestId,
            native is null ? receipt : new AscNativeReceipt(native, receipt, retainedDigest)).GetRawText());
        if (receiptBytes > maximumReceiptBytes)
            throw new AscException("structured_ingestion_receipt_limit", FormattableString.Invariant(
                $"The structured ingestion receipt requires {receiptBytes} bytes and exceeds the effective limit of {maximumReceiptBytes} bytes."))
            { ProviderFailure = AscProviderFailureKind.Rejected };

        var publication = await Publisher(provider).PrepareAsync(context, request, ct);
        AscValidation.Require(publication is not null && publication.Id == input.PublicationId && publication.Count == documents.Count
            && AscStructuredEvidence.IsDigest(publication.Digest) && publication.SchemaDigest == binding.Model.Digest
            && publication.Contract == AscDocuments.PublicationContract,
            "invalid_result", "The provider changed the immutable publication evidence.");
        return receipt with { Publication = publication };
    }

    private void CheckLogicalInputSize(JsonElement logicalData)
    {
        if (logicalData.ValueKind != JsonValueKind.Undefined)
            AscValidation.Require(System.Text.Encoding.UTF8.GetByteCount(logicalData.GetRawText()) <= limits.MaximumLogicalBytes,
                "structured_ingestion_logical_limit", "Structured logical input exceeds its configured byte limit.");
    }

    private static async ValueTask VerifyPublicationAsync(IAscDocumentProvider provider, AscDocumentContext context, CancellationToken ct)
    {
        if (context.Selection.Target is null)
            return;
        AscValidation.Require(context.Selection.Publication is { } && context.Selection.PublicationDigest is { },
            "invalid_reference", "Structured reads require an exact retained publication.");
        var proof = new AscDocumentPublicationRequest(Guid.NewGuid().ToString("N"), context.Selection.Publication, context.Selection.PublicationDigest);
        var actual = await Publisher(provider).InspectAsync(context, proof, ct);
        AscValidation.Require(actual is not null && actual.Id == proof.PublicationId && actual.Digest == proof.Digest
            && actual.Contract == AscDocuments.PublicationContract,
            "invalid_reference", "The retained publication evidence differs.");
    }
}
