using System.Buffers;
using System.Text.Json;

namespace Agentstration.Asc.Abstractions;

/// <summary>A versioned native definition resolved before the provider call.</summary>
public sealed record AscModelDefinition(string Format, string Dialect, string Version, string Digest, JsonElement Content);

public sealed record AscProfileReference(string Id, string Version, string Encoding);

public sealed record AscDataSpaceTarget(string DataSpaceId, string EntitySetId, string AdoptionId, string ModelDigest);

public sealed record AscModelBinding(
    AscDataSpaceTarget Target, string EntitySetName, AscModelDefinition Model,
    AscModelDefinition? Source = null, AscModelDefinition? Mapping = null, AscProfileReference? IngestionProfile = null,
    AscModelDefinition? Adaptation = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AscModelDefinition? PublishedModel { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AscRelatedSetBinding? RelatedSet { get; init; }
}

/// <summary>Provider-specific combinability evidence, independent of model and query languages.</summary>
public sealed record AscStructuredCapability(
    string ModelFormat, string ModelDialect, AscProfileReference Ingestion, AscProfileReference Query,
    IReadOnlyList<string> SupportedConstructs);

public sealed record AscStructuredDescription(AscDataSpaceTarget Target, IReadOnlyList<AscStructuredCapability> Capabilities)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? WriteModes { get; init; }
}

public sealed record AscStructuredCheck(string ModelDigest, bool Accepted, IReadOnlyList<string> Diagnostics);

public sealed record AscInputEvidence(string MediaType, string Digest, string? AdaptationDigest = null);

/// <summary>Logical data and evidence of the original technical input, bound to protected definitions.</summary>
public sealed record AscStructuredIngest(string RequestId, DateTimeOffset NotAfter,
    string PublicationId, JsonElement LogicalData, AscInputEvidence Input);

public sealed record AscMaterializationReference(string EntitySetId, string RecordId, string ContentDigest);

public sealed record AscIngestionReceipt(
    AscDataSpaceTarget Target, AscDocumentPublication Publication, AscInputEvidence Input,
    string LogicalDigest, string SourceDigest, string MappingDigest, AscProfileReference Profile,
    IReadOnlyList<AscMaterializationReference> Members);

/// <summary>Adopts native model/profile semantics and projects logical input before the publication transaction.</summary>
public interface IAscStructuredMaterializer
{
    IReadOnlyList<AscStructuredCapability> StructuredCapabilities { get; }

    ValueTask<AscStructuredCheck> CheckModelAsync(AscDocumentContext context, CancellationToken ct);

    ValueTask<IReadOnlyList<AscDocumentInput>> MaterializeAsync(
        AscDocumentContext context, AscStructuredIngest input, CancellationToken ct);
}

public static class AscStructuredEvidence
{
    /// <summary>Sorts object properties ordinally while preserving array order and numeric representation.</summary>
    public static string Digest(JsonElement data)
    {
        AscDocumentValidation.ValidateJson(data);
        return CanonicalDigest(data);
    }

    public static string IngestionInputDigest(JsonElement data, string? sourcePointer, AscStructuredIngestionLimits limits)
    {
        if (sourcePointer is null)
            AscDocumentValidation.ValidateJson(data, limits);
        else
            AscDocumentValidation.ValidateIngestionInput(data, sourcePointer, limits);
        return CanonicalDigest(data);
    }

    private static string CanonicalDigest(JsonElement data)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, data);
        }
        return AscValidation.Digest(buffer.WrittenSpan);
    }

    private static void Write(Utf8JsonWriter writer, JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in node.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var value in node.EnumerateArray())
                    Write(writer, value);
                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

    public static void ValidateBinding(AscModelBinding binding, AscDocumentSelection selection, AscStructuredIngestionLimits? limits = null)
    {
        var maximumDefinitionBytes = (limits ?? new()).MaximumDefinitionBytes;
        AscValidation.Require(binding is not null && selection.Target is not null && binding.Target == selection.Target,
            "forbidden", "The model binding is outside the authorized structured target.");
        var target = binding.Target;
        AscDocumentValidation.Identity(target.DataSpaceId);
        AscDocumentValidation.Identity(target.EntitySetId);
        AscDocumentValidation.Identity(target.AdoptionId);
        AscValidation.Require(target.EntitySetId == selection.Collection, "forbidden", "The authorized entity set differs from the target.");
        AscDocumentValidation.Identity(binding.EntitySetName);
        ValidateDefinition(binding.Model, maximumDefinitionBytes);
        AscValidation.Require(target.ModelDigest == binding.Model.Digest, "invalid_model_digest", "The adopted model fingerprint differs.");
        if (binding.Source is not null)
            ValidateDefinition(binding.Source, maximumDefinitionBytes);
        if (binding.Mapping is not null)
            ValidateDefinition(binding.Mapping, maximumDefinitionBytes);
        if (binding.Adaptation is not null)
            ValidateDefinition(binding.Adaptation, maximumDefinitionBytes);
        AscValidation.Require((binding.Source is null) == (binding.Mapping is null)
            && (binding.Mapping is null) == (binding.IngestionProfile is null)
            && (binding.Adaptation is null || binding.Mapping is not null),
            "invalid_mapping", "An ingestion binding requires source, mapping and exact profile definitions.");
        if (binding.RelatedSet is { } related)
        {
            AscDocumentValidation.Identity(related.EntitySetId);
            AscDocumentValidation.Identity(related.EntitySetName);
            AscDocumentValidation.Identity(related.Navigation);
            ValidateDefinition(related.Mapping, maximumDefinitionBytes);
            if (related.ParentReadProperties is { } properties)
            {
                AscValidation.Require(properties is { Count: > 0 and <= 32 } && selection.Publication is not null
                    && properties.Distinct(StringComparer.Ordinal).Count() == properties.Count,
                    "invalid_mapping", "A navigation must declare a bounded projection over exact retained sets.");
                foreach (var property in properties) AscDocumentValidation.Identity(property);
            }
            AscValidation.Require(binding.PublishedModel is null && binding.Mapping is not null
                && related.EntitySetName != binding.EntitySetName && related.EntitySetId != target.EntitySetId
                && related.Mapping.Format == binding.Mapping.Format && related.Mapping.Dialect == binding.Mapping.Dialect,
                "invalid_mapping", "The related set requires its own compatible mapping in the same adoption.");
        }
        if (binding.PublishedModel is { } published)
        {
            ValidateDefinition(published, maximumDefinitionBytes);
            AscValidation.Require(binding.Source is null && selection.Publication is not null && selection.PublicationDigest is not null
                && published.Format == binding.Model.Format && published.Dialect == binding.Model.Dialect
                && published.Digest != binding.Model.Digest, "invalid_reference", "An explicit historical read needs a different compatible model.");
        }
        if (binding.IngestionProfile is { } profile)
        {
            AscValidation.RequestId(profile.Id);
            AscValidation.RequestId(profile.Version);
            AscValidation.RequestId(profile.Encoding);
        }
    }

    public static void ValidateSelection(AscDocumentSelection selection)
    {
        AscValidation.Require(selection is not null, "invalid_request", "A structured target is required.");
        if (selection.Target is null)
        {
            AscValidation.Require(selection.PublicationDigest is null, "invalid_reference", "A publication fingerprint requires a structured target.");
            return;
        }
        AscValidation.Require(selection.Collection == selection.Target.EntitySetId && IsDigest(selection.Target.ModelDigest)
            && (selection.Publication is null ? selection.PublicationDigest is null : IsDigest(selection.PublicationDigest)),
            "invalid_reference", "An exact adopted target and retained publication fingerprint are required.");
    }

    public static void ValidateDefinition(AscModelDefinition definition, int? maximumBytes = null)
    {
        AscValidation.Require(definition is not null, "invalid_model", "An effective definition is required.");
        AscValidation.RequestId(definition.Format);
        AscValidation.RequestId(definition.Dialect);
        AscValidation.RequestId(definition.Version);
        AscValidation.Require(definition.Content.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.String,
            "invalid_model_digest", "An effective definition must have valid content.");
        if (maximumBytes is { } limit)
            AscValidation.Require(System.Text.Encoding.UTF8.GetByteCount(definition.Content.GetRawText()) <= limit,
                "limit_exceeded", $"An effective definition exceeds its limit of {limit} bytes.");
        AscValidation.Require(IsDigest(definition.Digest) && Digest(definition.Content) == definition.Digest,
            "invalid_model_digest", "The effective definition is invalid or its fingerprint differs.");
    }

    public static string PublicationDigest(AscDocumentPrepare request, AscStructuredIngestionLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var documents = request.Documents.OrderBy(document => document.Id, StringComparer.Ordinal).ToArray();
        if (request.IngestionDigest is null)
            return AscDocumentValidation.Digest(JsonSerializer.SerializeToElement(documents));

        var evidence = JsonSerializer.SerializeToElement(new { request.IngestionDigest, Documents = documents }, AscContract.JsonOptions);
        AscDocumentValidation.ValidatePublicationEvidence(evidence, limits ?? new());
        return CanonicalDigest(evidence);
    }

    public static bool IsDigest(string? digest) =>
        digest is { Length: 64 } && digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
