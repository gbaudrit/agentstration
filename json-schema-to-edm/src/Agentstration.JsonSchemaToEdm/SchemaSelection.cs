using System.Text.Json;

namespace Agentstration.JsonSchemaToEdm;

public static partial class JsonSchemaConverter
{
    private sealed partial class Conversion
    {
        private readonly record struct SchemaNode(JsonElement Value, string Pointer)
        {
            internal SchemaNode Child(string name, JsonElement value) => new(value, Pointer + "/" + Escape(name));
        }

        private readonly record struct SchemaShape(string Type, bool Nullable);

        private SchemaNode? ResolveSelection(string pointer)
        {
            if (!TryPointer(pointer, out var segments))
            {
                Error("invalid_selection_pointer", "", "Use an RFC 6901 instance pointer.");
                return null;
            }

            var node = new SchemaNode(source, "");
            foreach (var segment in segments)
            {
                var resolved = Dereference(node);
                if (resolved is null)
                    return null;
                if (Shape(resolved.Value) is not { Type: "object" } || Property(resolved.Value, segment) is not { } property)
                {
                    Error("unknown_selection", resolved.Value.Pointer, $"The selected path has no declared property '{segment}'.");
                    return null;
                }
                node = property;
            }

            return Dereference(node);
        }

        private SchemaNode? Dereference(SchemaNode initial)
        {
            var node = initial;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (node.Value.ValueKind == JsonValueKind.Object)
            {
                if (node.Pointer.Length > 0 && node.Value.TryGetProperty("$id", out _))
                {
                    Error("unsupported_reference_scope", node.Pointer, "Nested schema identifiers are not supported.");
                    return null;
                }

                if (!node.Value.TryGetProperty("$ref", out var reference))
                    return node;
                if (!visited.Add(node.Pointer) || visited.Count > MaximumDepth)
                {
                    Error("cyclic_reference", node.Pointer, "A local reference is cyclic or exceeds the reference depth limit.");
                    return null;
                }
                if (node.Value.EnumerateObject().Any(p => p.Name is not ("$ref" or "title" or "description" or "$comment" or "$schema" or "$id" or "$defs" or "definitions")))
                {
                    Error("unsupported_reference_siblings", node.Pointer, "Reference siblings cannot contribute constraints in this conversion profile.");
                    return null;
                }

                var link = reference.ValueKind == JsonValueKind.String ? reference.GetString() : null;
                if (link is null || !link.StartsWith('#') || !TryPointer(Uri.UnescapeDataString(link[1..]), out var segments)
                    || !TryResolvePointer(segments, out node))
                {
                    Error("unsupported_reference", initial.Pointer, "Only resolvable local JSON Pointer references are supported.");
                    return null;
                }
            }

            Error("unsupported_schema_node", node.Pointer, "The selected definition requires an explicit object schema.");
            return null;
        }

        private bool TryResolvePointer(string[] segments, out SchemaNode node)
        {
            node = new(source, "");
            foreach (var segment in segments)
            {
                if (node.Value.ValueKind != JsonValueKind.Object || !node.Value.TryGetProperty(segment, out var child))
                    return false;
                node = node.Child(segment, child);
            }
            return true;
        }

        private static bool TryPointer(string? pointer, out string[] segments)
        {
            segments = [];
            if (pointer == "")
                return true;
            if (pointer is null || !pointer.StartsWith('/'))
                return false;

            var encoded = pointer[1..].Split('/');
            if (encoded.Length > MaximumDepth)
                return false;
            for (var index = 0; index < encoded.Length; index++)
            {
                var segment = encoded[index];
                for (var rune = 0; rune < segment.Length; rune++)
                {
                    if (segment[rune] != '~')
                        continue;
                    if (++rune == segment.Length || segment[rune] is not ('0' or '1'))
                        return false;
                }
                encoded[index] = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            }

            segments = encoded;
            return true;
        }

        private static string Escape(string segment) =>
            segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

        private SchemaShape? Shape(SchemaNode node)
        {
            var value = node.Value;
            foreach (var keyword in new[] { "allOf", "anyOf", "oneOf", "not", "if", "then", "else", "prefixItems", "patternProperties", "dependentSchemas", "dependencies", "$dynamicRef", "$recursiveRef" })
            {
                if (!value.TryGetProperty(keyword, out _))
                    continue;
                Error("unsupported_schema_construct", node.Child(keyword, default).Pointer, $"'{keyword}' has no supported structural conversion.");
                return null;
            }

            if (value.TryGetProperty("type", out var type))
            {
                if (type.ValueKind == JsonValueKind.String && type.GetString() is { } single && single != "null")
                    return new(single, false);
                if (type.ValueKind == JsonValueKind.Array && type.GetArrayLength() == 2)
                {
                    var items = type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()).ToArray();
                    if (items.Length == 2 && items.Contains("null", StringComparer.Ordinal) && items.SingleOrDefault(t => t != "null") is { } nonNull)
                        return new(nonNull, true);
                }
            }

            Error("unsupported_type", node.Pointer, "Supply one explicit type with optional nullability.");
            return null;
        }

        private static SchemaNode? Property(SchemaNode node, string name) =>
            node.Value.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
                && properties.TryGetProperty(name, out var value)
                ? node.Child("properties", properties).Child(name, value)
                : null;

        private static bool IsRequired(SchemaNode node, string name) =>
            node.Value.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
                && required.EnumerateArray().Any(n => n.ValueKind == JsonValueKind.String && n.GetString() == name);

        private SchemaNode? Item(SchemaNode node)
        {
            if (node.Value.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
                return node.Child("items", items);

            Error("unsupported_items", node.Pointer, "Only homogeneous collections with an explicit item schema are supported.");
            return null;
        }
    }
}
