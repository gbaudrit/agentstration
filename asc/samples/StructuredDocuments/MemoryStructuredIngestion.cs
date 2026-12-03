using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;

namespace Asc.Samples.StructuredDocuments;

public sealed partial class MemoryDocumentProvider
{
    internal static AscProfileReference ReferenceIngestion { get; } = new("property-selection", "1", "json");

    public IReadOnlyList<AscStructuredCapability> StructuredCapabilities { get; } =
    [
        new("json-schema", "2020-12", ReferenceIngestion,
            new(ODataDocumentProfile.Id, ODataDocumentProfile.Version, ODataDocumentProfile.Encoding),
            ["object", "string", "homogeneous-collection", "property-selection"])
    ];

    public ValueTask<AscStructuredCheck> CheckModelAsync(AscDocumentContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AscStructuredEvidence.ValidateBinding(context.ModelBinding!, context.Selection);
        var binding = context.ModelBinding!;
        var accepted = binding.Model.Digest == AscStructuredEvidence.Digest(schema)
            && (binding.IngestionProfile is null || binding.IngestionProfile == ReferenceIngestion
                && binding.Source is { Format: "json-schema", Dialect: "2020-12" }
                && binding.Mapping is { Format: "property-selection", Dialect: "1" });
        return ValueTask.FromResult(new AscStructuredCheck(binding.Model.Digest, accepted,
            accepted ? [] : ["The sample provider does not implement the supplied definition combination."]));
    }

    public ValueTask<IReadOnlyList<AscDocumentInput>> MaterializeAsync(
        AscDocumentContext context, AscStructuredIngest input, CancellationToken ct)
    {
        AscDocumentValidation.Demand(context, "ingest");
        var binding = context.ModelBinding!;
        DocumentModel.Validate(binding.Source!.Content, input.LogicalData);
        var mapping = binding.Mapping!.Content;
        AscValidation.Require(mapping.TryGetProperty("collection", out var path) && path.ValueKind == JsonValueKind.String,
            "invalid_mapping", "An exact collection path is required.");
        AscValidation.Require(input.LogicalData.TryGetProperty(path.GetString()!, out var selected) && selected.ValueKind == JsonValueKind.Array,
            "invalid_input", "The selected source collection is unavailable.");
        AscValidation.Require(mapping.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Array,
            "invalid_mapping", "The mapped properties are unavailable.");
        var selectedProperties = properties.EnumerateArray().Select(property => property.GetString()!).ToArray();
        AscValidation.Require(selected.GetArrayLength() <= 100, "limit_exceeded", "The projected collection exceeds its bound.");

        var documents = new List<AscDocumentInput>(selected.GetArrayLength());
        foreach (var item in selected.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var projected = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var name in selectedProperties)
            {
                if (item.TryGetProperty(name, out var value))
                {
                    AscValidation.Require(value.ValueKind == JsonValueKind.String, "invalid_input", "The sample title must be a string.");
                    projected.Add(name, value);
                }
            }

            var identity = AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(new
            {
                context.Store,
                context.Selection.Target!.DataSpaceId,
                context.Selection.Target.EntitySetId,
                input.PublicationId,
                Ordinal = documents.Count
            }, AscContract.JsonOptions));
            documents.Add(new(identity, JsonSerializer.SerializeToElement(projected)));
        }

        return ValueTask.FromResult<IReadOnlyList<AscDocumentInput>>(documents);
    }
}
