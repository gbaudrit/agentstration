using System.Text.Json;

namespace Agentstration.Web.Components.Pages;

internal sealed record StructuredSchemaField(string Name, string Pointer, IReadOnlyList<StructuredSchemaField> Children, string Type);

internal sealed record StructuredSchemaNode(string Pointer, bool Collection, IReadOnlyList<StructuredSchemaField> Fields);

internal static class StructuredSchemaFields
{
    internal static IReadOnlyList<StructuredSchemaNode> Read(JsonElement root)
    {
        var nodes = new List<StructuredSchemaNode>();
        var remaining = 1024;
        _ = Walk(root, root, "", "", true, 0, nodes, ref remaining);
        return nodes;
    }

    private static IReadOnlyList<StructuredSchemaField> Walk(JsonElement root, JsonElement schema, string pointer, string fieldPath,
        bool materializable, int depth, List<StructuredSchemaNode> nodes, ref int remaining)
    {
        if (depth > 8 || remaining-- <= 0 || !Resolve(root, ref schema)) return [];
        var collection = HasType(schema, "array");
        if (collection && (!schema.TryGetProperty("items", out schema) || !Resolve(root, ref schema))) return [];
        if (!HasType(schema, "object")
            || !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return [];

        var fields = new List<StructuredSchemaField>();
        if (materializable) nodes.Add(new(pointer, collection, fields));
        foreach (var property in properties.EnumerateObject())
        {
            if (remaining <= 0) break;
            var segment = "/" + Escape(property.Name);
            var children = Walk(root, property.Value, pointer + segment, fieldPath + segment,
                materializable && !collection, depth + 1, nodes, ref remaining);
            var definition = property.Value;
            var type = Resolve(root, ref definition) && definition.TryGetProperty("type", out var declared)
                ? declared.ValueKind == JsonValueKind.String ? declared.GetString() ?? "" : declared.GetRawText()
                : "";
            fields.Add(new(property.Name, fieldPath + segment, children, type));
        }
        return fields;
    }

    private static bool Resolve(JsonElement root, ref JsonElement schema)
    {
        var count = 0;
        while (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("$ref", out var reference))
        {
            if (++count > 8 || reference.ValueKind != JsonValueKind.String || reference.GetString() is not { } link
                || !link.StartsWith('#')) return false;
            var pointer = Uri.UnescapeDataString(link[1..]);
            schema = root;
            if (pointer.Length == 0) continue;
            if (!pointer.StartsWith('/')) return false;
            foreach (var segment in pointer[1..].Split('/'))
            {
                var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty(name, out schema)) return false;
            }
        }
        return schema.ValueKind == JsonValueKind.Object;
    }

    private static bool HasType(JsonElement schema, string type) =>
        schema.TryGetProperty("type", out var value) && (value.ValueKind == JsonValueKind.String && value.GetString() == type
            || value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == type));

    private static string Escape(string value) =>
        value.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
