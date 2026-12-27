using Agentstration.Asc.Abstractions;

namespace Agentstration.Asc.Client;

public sealed partial class AscDocumentClient
{
    public async Task<AscNativeDescription> DescribeInputsAsync(string requestId, CancellationToken ct = default)
    {
        RequireNativeMappings();
        var result = await CallAsync<AscNativeDescription>("describe_inputs", new AscDescribeRequest(requestId), ct);
        AscValidation.Require(result.Target == Description.Selection.Target && result.MaximumInputBytes > 0
            && result.Profiles is { Count: > 0 and <= 32 } && result.Profiles.Distinct().Count() == result.Profiles.Count,
            "invalid_result", "The provider returned invalid native input capabilities.");
        foreach (var profile in result.Profiles)
        {
            AscValidation.Require(profile is not null && profile.Encoding == "utf-8" && profile.Mode is "inline" or "progressive" or "retained"
                && AscStructuredEvidence.IsDigest(profile.SourceDigest) && AscStructuredEvidence.IsDigest(profile.MappingDigest)
                && Description.Structured!.Capabilities.Any(c => c.Ingestion == profile.Ingestion),
                "invalid_result", "The native input profile differs from the selected ingestion capability.");
            AscValidation.RequestId(profile.MediaType);
            AscValidation.Require(profile.MediaType == "application/json" || profile.Adaptation is not null,
                "invalid_result", "A non-JSON input requires an exact conversion declaration.");
            if (profile.Adaptation is { } pin)
            {
                AscValidation.RequestId(pin.Id);
                AscValidation.RequestId(pin.Version);
                AscValidation.RequestId(pin.EngineRevision);
                AscValidation.Require(AscStructuredEvidence.IsDigest(pin.Digest), "invalid_result", "Invalid adaptation digest.");
            }
        }
        AscValidation.Require(result.Profiles.Any(p => p.Mode == "progressive")
            ? result.MaximumChunkBytes is > 0 and <= AscContract.MaxContentBytes : result.MaximumChunkBytes == 0,
            "invalid_result", "The provider returned an invalid transfer bound.");
        return result with { MaximumInputBytes = Math.Min(limits.MaximumInputBytes, result.MaximumInputBytes) };
    }

    public async Task<AscNativeReceipt> IngestNativeAsync(AscNativeIngest request, CancellationToken ct = default)
    {
        RequireNativeMappings();
        AscValidation.Require(request.Length >= 0 && request.Length <= limits.MaximumInputBytes,
            "limit_exceeded", "Native content exceeds the local input limit.");
        var result = await CallAsync<AscNativeReceipt>("ingest_native", request, ct);
        var receipt = result.Receipt;
        var profile = request.Profile;
        AscValidation.Require(result.Profile == profile && result.RetainedDigest == request.Retained?.IdentityDigest()
            && receipt.SourceDigest == profile.SourceDigest
            && receipt.MappingDigest == profile.MappingDigest && receipt.Profile == profile.Ingestion,
            "invalid_result", "The provider changed the admitted native input profile.");
        ValidateReceipt(receipt, request.PublicationId, new(profile.MediaType, request.Sha256, profile.Adaptation?.Digest), null);
        return result;
    }

    public async Task<AscNativeChunkResult> StageInputAsync(AscNativeChunk request, CancellationToken ct = default)
    {
        RequireNativeMappings();
        var count = AscValidation.Content(request.ContentBase64, AscContract.MaxContentBytes).Length;
        AscValidation.Require(request.Input.Length >= 0 && request.Input.Length <= limits.MaximumInputBytes
            && request.Offset >= 0
            && request.Offset <= request.Input.Length - count, "limit_exceeded", "The chunk exceeds the declared input.");
        var result = await CallAsync<AscNativeChunkResult>("stage_input", request, ct);
        AscValidation.Require(result.SessionRef is { Length: > 0 and <= 4096 }
            && (request.SessionRef is null || request.SessionRef == result.SessionRef)
            && result.WrittenBytes == request.Offset + count && result.Sequence == request.Sequence
            && result.Final == request.Final && result.Final == (result.WrittenBytes == request.Input.Length),
            "invalid_result", "The provider changed the input session, sequence or byte count.");
        return result;
    }

    public async Task<AscSessionResult> AbortInputAsync(AscNativeAbort request, CancellationToken ct = default)
    {
        RequireNativeMappings();
        var result = await CallAsync<AscSessionResult>("abort_input", request, ct);
        AscValidation.Require(result.SessionRef == request.SessionRef && result.Receipt is null
            && result.State is "aborted" or "finalized" or "unknown", "invalid_result", "Invalid input session status.");
        return result;
    }

    private void RequireNativeMappings() =>
        AscValidation.Require(NativeMappings && Description.ImmutablePublications && Description.Selection.Target is not null,
            "unsupported_capability", "The selected target does not offer native ingestion.");
}
