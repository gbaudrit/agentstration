using System.Text.Json;
using Agentstration.Schemas;

namespace Agentstration.DataSources;

/// <summary>Retains the boundaries of a declared root collection in a bounded direct result.</summary>
internal static class DirectDataSourceRecords
{
    internal static JsonElement Schema(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String && type.GetString() == "array"
            && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
            return items;
        return root;
    }

    internal static JsonRecordProjection Normalize(JsonElement output, ResolvedDataContract? rootContract)
    {
        if (output.ValueKind != JsonValueKind.Array) return JsonRecordProjection.Normalize(output, rootContract);
        if (rootContract?.Schema is not { } root) throw new ArgumentException("Direct collections require a declared record schema.");
        var schema = Schema(root);
        if (schema.Equals(root) || !schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
            || type.GetString() != "object" || output.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Object))
            throw new ArgumentException("Direct collections must contain records conforming to their declared object schema.");
        return new()
        {
            Value = output.Clone(),
            SelectionPath = "",
            RecordContract = DataContracts.Declared(schema, rootContract.Origin, rootContract.MediaType)! with { Validated = true }
        };
    }
}
