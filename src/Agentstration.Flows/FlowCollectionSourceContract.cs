using System.Globalization;
using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Flows;

public sealed record FlowCollectionSourceChoice(string Kind, ResourceReference Resource, string Unit, string Operation,
    string Revision, string Label, bool Active, JsonElement ArgumentSchema, JsonElement ResultSchema)
{
    public bool Matches(FlowCollectionSource source, ResourceScopeRef owner, ResourceNamespace ownerNamespace) =>
        source.Kind == Kind && source.Resource.Name == Resource.Name
        && (source.Resource.ScopeRef ?? owner) == Resource.ScopeRef
        && (source.Resource.Namespace ?? ownerNamespace) == Resource.Namespace && source.Output == Unit
        && (source.Operation is null || source.Operation == Operation)
        && (source.OutputRevision is null ? Active : source.OutputRevision == Revision);
}

public sealed record FlowCollectionArray(IReadOnlyList<string> Path, JsonElement ItemSchema);

public static class FlowCollectionSourceContract
{
    private static readonly JsonElement AnySchema = JsonSerializer.SerializeToElement(new { });

    public static IReadOnlyList<FlowCollectionArray> Arrays(JsonElement schema)
    {
        var arrays = new List<FlowCollectionArray>();
        Describe(schema, [], arrays);
        return arrays.Count > 0 && arrays[0].Path.Count == 0 ? [arrays[0]] : arrays;
    }

    public static JsonElement? ItemSchema(JsonElement schema, IReadOnlyList<string> path)
    {
        foreach (var segment in path)
        {
            if (TryItems(schema, out var item) &&
                int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                schema = item;
            else if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var props)
                && props.ValueKind == JsonValueKind.Object && props.TryGetProperty(segment, out var property))
                schema = property;
            else return null;
        }
        return TryItems(schema, out var schemaItem) ? schemaItem : null;
    }

    private static void Describe(JsonElement schema, string[] path, List<FlowCollectionArray> arrays)
    {
        if (path.Length > 16 || arrays.Count >= FlowCollectionSource.MaximumPageCount)
            return;
        if (TryItems(schema, out var item))
        {
            arrays.Add(new(path, item));
            if (path.Length > 0)
                Describe(item, [.. path, "0"], arrays);
        }
        else if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var props)
            && props.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in props.EnumerateObject())
                Describe(property.Value, [.. path, property.Name], arrays);
        }
    }

    private static bool TryItems(JsonElement schema, out JsonElement item)
    {
        item = AnySchema;
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String || type.GetString() != "array")
            return false;
        if (schema.TryGetProperty("items", out var items) && items.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False)
            item = items;
        return true;
    }
}
