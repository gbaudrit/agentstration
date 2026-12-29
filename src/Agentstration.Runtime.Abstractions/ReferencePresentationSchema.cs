using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Abstractions;

/// <summary>Only declared string leaves participate. Paths are JSON Pointers with * at array positions.</summary>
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

    public static bool AcceptsReference(JsonElement? schema, bool includePresentation = false) =>
        schema is { ValueKind: JsonValueKind.Object } leaf && StringPresentation.Eligible(leaf)
        && (includePresentation && StringPresentation.Read(leaf) == "reference"
            || leaf.TryGetProperty(StringPresentation.AcceptReference, out var flag) && flag.ValueKind == JsonValueKind.True);

    public static bool HasReferenceFields(JsonElement? schema, bool includePresentation = false)
    {
        if (schema is not { ValueKind: JsonValueKind.Object } node) return false;
        if (AcceptsReference(node, includePresentation)) return true;
        if (node.TryGetProperty("items", out var item) && HasReferenceFields(item, includePresentation)) return true;
        return node.TryGetProperty("properties", out var fields) && fields.ValueKind == JsonValueKind.Object
            && fields.EnumerateObject().Any(field => HasReferenceFields(field.Value, includePresentation));
    }

    /// <summary>Produce a client-only copy for an explicitly accepting destination.
    /// Always validate the resolved value against the unmodified business schema.</summary>
    public static JsonElement Intermediate(JsonElement schema, bool includePresentation = false)
    {
        if (schema.ValueKind != JsonValueKind.Object) return schema;
        var copy = JsonNode.Parse(schema.GetRawText())!.AsObject();
        Relax(copy, includePresentation);
        return JsonSerializer.SerializeToElement(copy);
    }

    private static void Relax(JsonObject schema, bool includePresentation)
    {
        if (AcceptsReference(JsonSerializer.SerializeToElement(schema), includePresentation))
        {
            foreach (var keyword in new[] { "format", "pattern", "minLength", "maxLength", "enum" }) schema.Remove(keyword);
            return;
        }
        if (schema["properties"] is JsonObject properties)
            foreach (var field in properties)
                if (field.Value is JsonObject child) Relax(child, includePresentation);
        if (schema["items"] is JsonObject items) Relax(items, includePresentation);
    }
}
