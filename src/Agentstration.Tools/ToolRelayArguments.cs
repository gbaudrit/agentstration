using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Runtime.Abstractions;
using Agentstration.Secrets.Abstractions;

namespace Agentstration.Tools;

/// <summary>Bounded, ordinal JSON Pointer bindings over declared object properties.</summary>
public static class ToolRelayArguments
{
    public const int MaximumBindings = 64;
    public const int MaximumPayloadLength = 65_536;

    public static JsonElement PublicSchema(JsonElement source, IReadOnlyList<ToolArgumentBinding> bindings, string? inputEnvelope = null)
    {
        ValidatePaths(bindings);
        if (source.GetRawText().Length > MaximumPayloadLength) throw Invalid("The source schema exceeds the relay size limit.");
        RejectUnsupportedConstraints(source, 0);
        var root = JsonNode.Parse(source.GetRawText()) as JsonObject
            ?? throw Invalid("The source input schema must be an object schema.");
        foreach (var binding in bindings)
        {
            var schema = PropertySchema(source, binding.Path);
            if (binding is OmittedToolArgumentBinding && RequiredProperty(source, binding.Path))
                throw Invalid("Only optional source inputs can be omitted. Bind a value for required inputs instead.");
            if (binding is LiteralToolArgumentBinding literal)
            {
                try { ToolInputSchemaValidator.Validate(schema, literal.Value); }
                catch (ToolInputValidationException) { throw Invalid("A fixed literal does not satisfy its source property schema."); }
            }
            if ((binding is SecretToolArgumentBinding || binding is SelectableToolArgumentBinding selection
                && selection.Choices.Any(choice => choice.Secret is not null))
                && (!schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "string"))
                throw Invalid("A Secret binding requires an explicitly string-typed source property.");
            if (binding is SelectableToolArgumentBinding choices)
                DeclareSelection(root, schema, choices);
        }
        Prune(root, bindings.Where(value => value is not SelectableToolArgumentBinding)
            .Select(value => (Segments(value.Path), value is not OmittedToolArgumentBinding)).ToArray());
        if (inputEnvelope is not null)
        {
            ValidateEnvelope(inputEnvelope);
            if (root["properties"] is not JsonObject properties || properties.Count != 1
                || properties[inputEnvelope] is not JsonObject envelope || envelope["type"]?.GetValueKind() != JsonValueKind.String
                || envelope["type"]!.GetValue<string>() != "object")
                throw Invalid("An input envelope must be the only remaining caller property and have an object schema.");
            return JsonSerializer.SerializeToElement(envelope);
        }
        return JsonSerializer.SerializeToElement(root);
    }

    public static JsonElement PropertySchema(JsonElement source, string path)
    {
        var current = source;
        foreach (var segment in Segments(path))
        {
            if (current.ValueKind != JsonValueKind.Object
                || current.TryGetProperty("type", out var type) && (type.ValueKind != JsonValueKind.String || type.GetString() != "object")
                || !current.TryGetProperty("properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty(segment, out current))
                throw Invalid("A fixed path must address declared object properties in the source schema.");
        }
        return current.Clone();
    }

    public static void ValidateCaller(JsonElement caller, IReadOnlyList<ToolArgumentBinding> bindings, string? inputEnvelope = null)
    {
        if (caller.ValueKind != JsonValueKind.Object || caller.GetRawText().Length > MaximumPayloadLength)
            throw Invalid("Relay input must be a bounded JSON object.");
        RejectDuplicateProperties(caller, 0);
        var selectedPaths = bindings.OfType<SelectableToolArgumentBinding>()
            .Where(binding => Select(binding, caller, inputEnvelope) is not null)
            .Select(binding => binding.Path).ToHashSet(StringComparer.Ordinal);
        if (inputEnvelope is not null) caller = Wrap(caller, inputEnvelope);
        RejectUnboundSymbols(caller, "", selectedPaths);
        foreach (var binding in bindings)
        {
            if (binding is SelectableToolArgumentBinding) continue;
            var current = caller;
            var segments = Segments(binding.Path);
            for (var index = 0; index < segments.Length; index++)
            {
                if (current.ValueKind != JsonValueKind.Object)
                    throw Invalid("A caller cannot replace an object containing a fixed input.");
                if (!current.TryGetProperty(segments[index], out current)) break;
                if (index == segments.Length - 1)
                    throw new ToolDefinitionValidationException("tool_definition_fixed_argument_override", "A fixed input cannot be supplied by the caller.");
            }
        }
    }

    public static JsonElement Reconstruct(JsonElement caller, IReadOnlyList<ToolArgumentBinding> bindings,
        IReadOnlyDictionary<string, JsonElement> values, JsonElement sourceSchema,
        IReadOnlyList<SecretInputReference>? secretInputs = null, string? inputEnvelope = null)
    {
        ValidatePaths(bindings);
        ValidateCaller(caller, bindings, inputEnvelope);
        try { ToolInputSchemaValidator.Validate(PublicSchema(sourceSchema, bindings, inputEnvelope), caller, secretInputs); }
        catch (ToolInputValidationException) { throw Invalid("Caller input does not satisfy the effective relay contract."); }
        var root = JsonNode.Parse((inputEnvelope is null ? caller : Wrap(caller, inputEnvelope)).GetRawText())!.AsObject();
        foreach (var binding in bindings)
        {
            if (binding is OmittedToolArgumentBinding) continue;
            if (!values.TryGetValue(binding.Path, out var value))
            {
                if (binding is SelectableToolArgumentBinding selection && Select(selection, caller, inputEnvelope) is null)
                    continue;
                throw Invalid("A binding has no resolved value.");
            }
            var current = root;
            var segments = Segments(binding.Path);
            for (var index = 0; index < segments.Length - 1; index++)
            {
                if (current[segments[index]] is not JsonObject child)
                {
                    child = new JsonObject();
                    current[segments[index]] = child;
                }
                current = child;
            }
            current[segments[^1]] = JsonNode.Parse(value.GetRawText());
        }
        var result = JsonSerializer.SerializeToElement(root);
        if (result.GetRawText().Length > MaximumPayloadLength) throw Invalid("Reconstructed Tool input exceeds its payload limit.");
        try { ToolInputSchemaValidator.Validate(sourceSchema, result, secretInputs); }
        catch (ToolInputValidationException) { throw Invalid("Reconstructed Tool input does not satisfy its pinned source contract."); }
        return result;
    }

    public static IEnumerable<(ToolArgumentBinding Binding, string? Alias)> ConfiguredBindings(IEnumerable<ToolArgumentBinding> bindings)
    {
        foreach (var binding in bindings)
        {
            if (binding is SelectableToolArgumentBinding selection)
            {
                foreach (var choice in selection.Choices)
                    yield return (ToBinding(selection.Path, choice), choice.Alias);
            }
            else yield return (binding, null);
        }
    }

    public static ToolArgumentSelection? Select(SelectableToolArgumentBinding selection, JsonElement caller, string? inputEnvelope)
    {
        var value = inputEnvelope is null ? caller : Wrap(caller, inputEnvelope);
        foreach (var segment in Segments(selection.Path))
        {
            if (value.ValueKind != JsonValueKind.Object)
                throw Invalid("The input containing a binding selection must be an object.");
            if (!value.TryGetProperty(segment, out value)) return null;
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            var selected = selection.Choices.SingleOrDefault(choice => Marker(choice) == value.GetString());
            if (selected is not null) return selected;
        }
        throw Invalid("The caller must select an allowed Parameter or Secret alias for this field.");
    }

    public static ToolArgumentBinding ToBinding(string path, ToolArgumentSelection choice) =>
        choice.Secret is { } secret ? new SecretToolArgumentBinding { Path = path, Secret = secret }
            : new ParameterToolArgumentBinding { Path = path, Parameter = choice.Parameter! };

    private static string Marker(ToolArgumentSelection choice) =>
        RuntimeSymbolicToolBinding.Marker(choice.Alias, choice.Secret is not null);

    private static void DeclareSelection(JsonObject root, JsonElement schema, SelectableToolArgumentBinding selection)
    {
        if (schema.TryGetProperty(RuntimeSymbolicToolBinding.SchemaKeyword, out _))
            throw Invalid("A binding cannot replace an existing alias selection.");
        var segments = Segments(selection.Path);
        var parent = root;
        foreach (var segment in segments[..^1])
            parent = (JsonObject)parent["properties"]![segment]!;
        ((JsonObject)parent["properties"]!)[segments[^1]] = new JsonObject
        {
            ["type"] = "string",
            ["enum"] = JsonSerializer.SerializeToNode(selection.Choices.Select(Marker).ToArray()),
            [RuntimeSymbolicToolBinding.SchemaKeyword] = JsonSerializer.SerializeToNode(selection.Choices.Select(Marker).ToArray())
        };
    }

    private static JsonElement Wrap(JsonElement caller, string inputEnvelope)
    {
        ValidateEnvelope(inputEnvelope);
        return JsonSerializer.SerializeToElement(new JsonObject { [inputEnvelope] = JsonNode.Parse(caller.GetRawText()) });
    }

    private static void ValidateEnvelope(string inputEnvelope)
    {
        if (string.IsNullOrWhiteSpace(inputEnvelope) || inputEnvelope.Length > 128)
            throw Invalid("An input envelope must name one bounded source object property.");
    }

    public static string[] Segments(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Length > 1_024)
            throw Invalid("Use a non-root JSON Pointer for each fixed input.");
        var parts = path[1..].Split('/');
        if (parts.Length > 12) throw Invalid("Fixed input paths cannot exceed twelve object properties.");
        return parts.Select(part =>
        {
            for (var index = 0; index < part.Length; index++)
                if (part[index] == '~' && (++index >= part.Length || part[index] is not ('0' or '1')))
                    throw Invalid("A JSON Pointer contains an invalid escape.");
            return part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        }).ToArray();
    }

    private static void ValidatePaths(IReadOnlyList<ToolArgumentBinding> bindings)
    {
        if (bindings.Any(binding => binding is null || binding.Path is null
            || binding is ParameterToolArgumentBinding { Parameter: null } or SecretToolArgumentBinding { Secret: null }))
            throw Invalid("Each fixed input requires a path and a configured value source.");
        if (bindings.Count > MaximumBindings) throw Invalid("Too many fixed inputs.");
        var selections = bindings.OfType<SelectableToolArgumentBinding>().ToArray();
        if (selections.Any(selection => selection.Choices is not { Count: > 0 and <= MaximumBindings }
            || selection.Choices.Any(choice => choice is null || !RuntimeSymbolicToolBinding.IsAlias(choice.Alias)
                || (choice.Parameter is null) == (choice.Secret is null))
            || selection.Choices.Select(choice => choice.Alias).Distinct(StringComparer.Ordinal).Count() != selection.Choices.Count)
            || selections.Sum(selection => selection.Choices.Count) > MaximumBindings)
            throw Invalid("A binding selection requires bounded, unique aliases, each with one authorized Parameter or Secret.");
        if (bindings.Sum(binding => (long)binding.Path.Length + (binding is LiteralToolArgumentBinding literal ? literal.Value.GetRawText().Length : 0)) > MaximumPayloadLength)
            throw Invalid("Fixed inputs exceed the relay configuration size limit.");
        var paths = bindings.Select(value => Segments(value.Path)).ToArray();
        for (var left = 0; left < paths.Length; left++)
            for (var right = 0; right < left; right++)
                if (paths[left].Take(Math.Min(paths[left].Length, paths[right].Length))
                    .SequenceEqual(paths[right].Take(Math.Min(paths[left].Length, paths[right].Length)), StringComparer.Ordinal))
                    throw Invalid("Fixed inputs cannot duplicate or overlap parent and child paths.");
    }

    private static bool RequiredProperty(JsonElement source, string path)
    {
        var segments = Segments(path);
        var parent = source;
        foreach (var segment in segments[..^1]) parent = parent.GetProperty("properties").GetProperty(segment);
        return parent.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
            && required.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == segments[^1]);
    }

    private static void Prune(JsonObject node, IReadOnlyList<(string[] Segments, bool SuppliesValue)> paths)
    {
        if (paths.Count == 0) return;
        // These constraints cannot be projected by simply removing object properties.
        string[] unsupported = ["$ref", "allOf", "anyOf", "oneOf", "not", "if", "then", "else", "dependentRequired", "dependentSchemas", "patternProperties", "minProperties", "maxProperties", "enum", "const"];
        if (unsupported.Any(node.ContainsKey)) throw Invalid("The source schema uses object constraints not supported by fixed-input projection.");
        if (node["properties"] is not JsonObject properties) throw Invalid("Fixed paths require declared object properties.");
        var required = node["required"] as JsonArray ?? new JsonArray();
        foreach (var group in paths.GroupBy(path => path.Segments[0], StringComparer.Ordinal))
        {
            var descendants = group.Select(path => (Segments: path.Segments[1..], path.SuppliesValue)).ToArray();
            if (descendants.Any(path => path.Segments.Length == 0))
            {
                properties.Remove(group.Key);
                RemoveRequired(required, group.Key);
            }
            else
            {
                var child = properties[group.Key] as JsonObject ?? throw Invalid("A fixed parent must be an object property.");
                Prune(child, descendants);
                if (descendants.Any(path => path.SuppliesValue))
                {
                    RemoveRequired(required, group.Key);
                    // Only injected values create this object during reconstruction; omission preserves parent optionality.
                    if (child["required"] is JsonArray { Count: > 0 }) required.Add(group.Key);
                }
            }
        }
        node["required"] = required.DeepClone();
        // A fixed-input ancestor cannot accept undeclared aliases for hidden properties.
        node["additionalProperties"] = false;
    }

    private static void RejectUnsupportedConstraints(JsonElement schema, int depth)
    {
        if (depth > 12 || schema.ValueKind != JsonValueKind.Object) throw Invalid("Unsupported source schema shape or depth.");
        string[] unsupported = ["$ref", "allOf", "anyOf", "oneOf", "not", "if", "then", "else", "dependentRequired", "dependentSchemas", "patternProperties", "unevaluatedProperties", "contains", "prefixItems", "const", "propertyNames", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "uniqueItems", "minProperties", "maxProperties"];
        if (unsupported.Any(keyword => schema.TryGetProperty(keyword, out _)))
            throw Invalid("The source contract uses constraints outside the supported relay schema profile.");
        if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object)
            throw Invalid("Schema-valued additional properties are not supported by relay validation.");
        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            foreach (var property in properties.EnumerateObject()) RejectUnsupportedConstraints(property.Value, depth + 1);
        if (schema.TryGetProperty("items", out var items)) RejectUnsupportedConstraints(items, depth + 1);
    }

    private static void RemoveRequired(JsonArray required, string name)
    {
        for (var index = required.Count - 1; index >= 0; index--)
            if (required[index]?.GetValue<string>() == name) required.RemoveAt(index);
    }

    private static void RejectUnboundSymbols(JsonElement value, string path, IReadOnlySet<string> selectedPaths)
    {
        if (value.ValueKind == JsonValueKind.String && RuntimeSymbolicToolBinding.HasSyntax(value.GetString()!)
            && !selectedPaths.Contains(path))
            throw Invalid("A symbolic reference requires an authorized selection on the exact caller field.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                var escaped = property.Name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
                RejectUnboundSymbols(property.Value, path + "/" + escaped, selectedPaths);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
                RejectUnboundSymbols(item, path + "/" + index++, selectedPaths);
        }
    }

    private static void RejectDuplicateProperties(JsonElement value, int depth)
    {
        if (depth > 12) throw Invalid("Relay input exceeds the nesting limit.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw Invalid("Duplicate JSON property names are not permitted.");
                RejectDuplicateProperties(property.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicateProperties(item, depth + 1);
    }

    private static ToolDefinitionValidationException Invalid(string message) => new("tool_definition_binding_invalid", message);
}
