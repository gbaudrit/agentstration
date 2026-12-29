using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Abstractions;

/// <summary>Only declared string leaves participate. Paths are JSON jsonPointers with * at array positions.</summary>
public static class ReferencePresentationSchema
{
    public static (string Field, string Binding) Resolve(RuntimeExecutionToolMaterial tool, string jsonPointer)
    {
        if (tool.OutputSchema is not { } schema || !TryLeaf(schema, jsonPointer, out var leaf, out var key))
            return ("auto", "auto");
        return (StringPresentation.Read(leaf), tool.ReferencePresentationPreference.TryGetValue(key, out var value)
            && StringPresentation.IsChoice(value) ? value : "auto");
    }

    public static bool TryLeaf(JsonElement schema, string jsonPointer, out JsonElement leaf, out string canonical)
    {
        leaf = default;
        canonical = string.Empty;
        if (jsonPointer.Length > 0)
        {
            if (jsonPointer[0] != '/') return false;
            var segments = jsonPointer[1..].Split('/');
            for (var index = 0; index < segments.Length; index++)
            {
                if (schema.ValueKind != JsonValueKind.Object) return false;
                var part = segments[index];
                if (schema.TryGetProperty("items", out var items))
                {
                    if (part != "*" && (part.Length == 0 || part.Any(c => !char.IsAsciiDigit(c)))) return false;
                    segments[index] = "*";
                    schema = items;
                }
                else
                {
                    var name = part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                    if (Escape(name) != part || !schema.TryGetProperty("properties", out var properties)
                        || properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty(name, out schema)) return false;
                }
            }
            canonical = "/" + string.Join('/', segments);
        }
        leaf = schema;
        return StringPresentation.Eligible(leaf);
    }

    public static string Escape(string name) =>
        name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    /// <summary>Produce a client-only copy for an explicitly accepting destination.
    /// Always validate the resolved value against the unmodified business schema.</summary>
    public static JsonElement Intermediate(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) return schema;
        var copy = JsonNode.Parse(schema.GetRawText())!.AsObject();
        Relax(copy);
        return JsonSerializer.SerializeToElement(copy);
    }

    private static void Relax(JsonObject schema)
    {
        if (schema[StringPresentation.AcceptReference] is JsonValue flag
            && flag.TryGetValue<bool>(out var accepted) && accepted && StringPresentation.Eligible(JsonSerializer.SerializeToElement(schema)))
        {
            foreach (var keyword in new[] { "format", "pattern", "minLength", "maxLength", "enum" }) schema.Remove(keyword);
            return;
        }
        if (schema["properties"] is JsonObject properties)
            foreach (var field in properties)
                if (field.Value is JsonObject child) Relax(child);
        if (schema["items"] is JsonObject items) Relax(items);
    }
}
