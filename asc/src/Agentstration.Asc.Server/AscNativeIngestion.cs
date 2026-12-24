using System.Text.Json;
using Agentstration.Asc.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Server;

public sealed partial class AscDocumentServer
{
    /// <summary>Opt-in additional mappings. Each binding must also authorize its exact inputs.</summary>
    public bool EnableNativeIngestion { get; init; }

    public AscNativeUploads? Uploads { get; init; }

    private async ValueTask<object> ExecuteNativeAsync(RequestContext<CallToolRequestParams> call,
        AscDocumentBinding binding, AscDocumentContext context,
        string operation, JsonElement args, int maximumReplyBytes, CancellationToken ct)
    {
        var model = context.ModelBinding!;
        AscValidation.Require(model is { Source: not null, Mapping: not null, IngestionProfile: not null, RelatedSet: null }
            && binding.Provider is IAscDocumentPublisher && binding.NativeInputs is { Count: > 0 and <= 32 }
            && Materializer(binding.Provider).StructuredCapabilities.Any(c => c.ModelFormat == model.Model.Format
                && c.ModelDialect == model.Model.Dialect && c.Ingestion == model.IngestionProfile),
            "unsupported_capability", "The selected target does not accept native input.");
        var profiles = new Dictionary<AscNativeProfile, AscNativeAdapter>();
        foreach (var adapter in binding.NativeInputs)
        {
            if (model.Adaptation is { } fixedProfile && (adapter.Definition is not { } offered
                || fixedProfile.Format != offered.Format || fixedProfile.Dialect != offered.Dialect
                || fixedProfile.Version != offered.Version || fixedProfile.Digest != offered.Digest)) continue;
            if (adapter.Definition is { } declaration)
                AscStructuredEvidence.ValidateDefinition(declaration, limits.MaximumDefinitionBytes);
            foreach (var mode in adapter.Modes)
            {
                AscValidation.Require(mode == "inline" || mode == "progressive" && Uploads is not null
                    || mode == "retained" && binding.RetainedInputs is not null,
                    "invalid_policy", "The host cannot serve the declared input mode.");
                var profile = new AscNativeProfile(adapter.MediaType, "utf-8", mode,
                    model.Source.Digest, model.Mapping.Digest, model.IngestionProfile, adapter.Pin);
                AscValidation.Require(profiles.Count < 32 && profiles.TryAdd(profile, adapter),
                    "invalid_policy", "Duplicate or excessive native input declarations.");
            }
        }

        AscValidation.Require(profiles.Count > 0, "unsupported_capability", "No compatible native input is available.");
        if (operation == "describe_inputs")
        {
            _ = AscValidation.Parse<AscDescribeRequest>(args);
            return new AscNativeDescription(model.Target, profiles.Keys.ToArray(), limits.MaximumInputBytes,
                profiles.Keys.Any(p => p.Mode == "progressive") ? Uploads!.MaximumChunkBytes : 0);
        }

        var chunk = operation == "stage_input" ? AscValidation.Parse<AscNativeChunk>(args) : null;
        var abort = operation == "abort_input" ? AscValidation.Parse<AscNativeAbort>(args) : null;
        var request = chunk?.Input ?? abort?.Input ?? AscValidation.Parse<AscNativeIngest>(args);
        AscValidation.RequestId(request.RequestId);
        AscDocumentValidation.Identity(request.PublicationId);
        AscValidation.Deadline(request.NotAfter, clock, limits.DocumentRequestValidity);
        AscValidation.Require(profiles.TryGetValue(request.Profile, out var selected),
            "unsupported_capability", "The native input combination is not authorized.");
        AscValidation.Require(request.Length >= 0 && AscStructuredEvidence.IsDigest(request.Sha256),
            "invalid_input", "Invalid native input length or digest.");
        AscValidation.Require(request.Length <= limits.MaximumInputBytes, "limit_exceeded", "Native content exceeds the input limit.");
        ReadOnlyMemory<byte> bytes;
        AscValidation.Require((request.Profile.Mode == "retained") == (request.Retained is not null),
            "invalid_input", "The source does not match the retained input mode.");
        if (request.Retained is { } retained)
        {
            AscValidation.Require(operation == "ingest_native" && request.ContentBase64 is null && request.SessionRef is null,
                "invalid_input", "A retained input cannot also supply transferred bytes.");
            bytes = await binding.RetainedInputs!.ReadRetainedAsync(call, context.Subject, retained, request.Length, ct);
        }
        else if (request.Profile.Mode == "progressive")
        {
            AscValidation.Require(request.ContentBase64 is null && (operation == "ingest_native") == (request.SessionRef is not null),
                "invalid_input", "Progressive input requires an exact session and no inline content.");
            var authority = Uploads!.Authority(context, request);
            if (chunk is not null) return await Uploads.Transfers.StageAsync(authority, chunk, ct);
            if (abort is not null) return await Uploads.Transfers.AbortInputAsync(authority, abort, ct);
            bytes = await Uploads.Transfers.ReadInputAsync(authority, request.SessionRef!, ct);
        }
        else
        {
            AscValidation.Require(operation == "ingest_native" && request.ContentBase64 is not null && request.SessionRef is null,
                "invalid_input", "Inline ingestion requires only original bytes.");
            bytes = AscValidation.Content(request.ContentBase64, limits.MaximumInputBytes);
        }
        AscValidation.Require(request.Length == bytes.Length && request.Sha256 == AscValidation.Digest(bytes.Span),
            "integrity_mismatch", "The complete input differs from its declared length or digest.");
        var logical = selected.Adapt(bytes, limits, ct);
        var input = new AscStructuredIngest(request.RequestId, request.NotAfter, request.PublicationId, logical,
            new(selected.MediaType, request.Sha256, selected.Definition?.Digest));
        var accepted = context with { ModelBinding = model with { Adaptation = selected.Definition } };
        var retainedDigest = request.Retained?.IdentityDigest();
        var receipt = await IngestAsync(binding.Provider, accepted, input, maximumReplyBytes, ct, request.Profile, retainedDigest);
        return new AscNativeReceipt(request.Profile, receipt, retainedDigest);
    }
}
