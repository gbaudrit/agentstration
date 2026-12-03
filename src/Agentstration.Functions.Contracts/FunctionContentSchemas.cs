using System.Text.Json;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Functions.Contracts;

/// <summary>Shared content-carrier structure and exact declaration identity, independent of function algorithms.</summary>
public static class FunctionContentSchemas
{
    public static JsonElement ArtifactManifest { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new { artifacts = JsonSerializer.Deserialize<JsonElement>("""{"type":"array","items":{"type":"object","properties":{"artifactId":{"type":"string"}},"required":["artifactId"]}}""") },
        required = new[] { "artifacts" },
        additionalProperties = false
    });
    public static SchemaBindingSnapshot Inline(JsonElement schema, string origin) => new(origin, SchemaFormatIds.JsonSchema,
        BuiltinJsonSchemaFormatHandler.Draft202012, schema.Clone(), JsonSchemaSelection.DefinitionHash(SchemaFormatIds.JsonSchema, BuiltinJsonSchemaFormatHandler.Draft202012, schema));
    public static string InputIdentityHash(SchemaBindingSnapshot input) => input.ArtifactContent is { } artifactContent
        ? FunctionDigests.Compute(artifactContent.Content) : FunctionDigests.Compute(new
        {
            input.DefinitionHash,
            input.Source,
            input.SchemaUid,
            input.SchemaGeneration,
            input.ParentDefinitionHash,
            derivation = Identity(input.Derivation),
            content = input.ArtifactContent is { } content ? InputIdentityHash(content) : null
        });
    private static object? Identity(SchemaDerivationEvidence? evidence) => evidence is null ? null
        : new { evidence.Operation, evidence.InputDefinitionHash, evidence.Paths, evidence.InputSchema, evidence.Configuration, previous = Identity(evidence.Previous) };
    public static bool IsCollection(SchemaBindingSnapshot input) => FunctionContentContractView.Schema(input) is { ValueKind: JsonValueKind.Object } schema
        && schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "array";
    public static JsonProjectionCandidates DiscoverProperties(SchemaBindingSnapshot input)
    {
        var found = new List<JsonProjectionProperty>();
        if (FunctionContentContractView.Content(input)?.Format != SchemaFormatIds.JsonSchema) return new([], "schema_format_incompatible");
        try
        {
            var content = FunctionContentContractView.Content(input)!;
            input = content with { Content = JsonSchemaSelection.Select(content.Content) };
        }
        catch (SchemaSelectionException error) { return new([], error.Code); }
        catch (DataContractException error) { return new([], error.Code); }
        var schema = FunctionContentContractView.Schema(input);
        if (schema is not { ValueKind: JsonValueKind.Object } root) return new([], "schema_projection_undetermined");
        if (IsCollection(input))
        {
            if (!root.TryGetProperty("items", out root) || root.ValueKind != JsonValueKind.Object) return new([], "schema_projection_undetermined");
        }
        try { Walk(root, "", 0); return new(found); }
        catch (SchemaSelectionException error) { return new([], error.Code); }
        void Walk(JsonElement value, string path, int depth)
        {
            if (depth > 12 || found.Count > 128) throw new SchemaSelectionException("schema_projection_limit");
            if (!IsObject(value) || !value.TryGetProperty("properties", out var properties)) throw new SchemaSelectionException("schema_projection_undetermined");
            var required = Required(value);
            foreach (var property in properties.EnumerateObject())
            {
                if (found.Count >= 128) throw new SchemaSelectionException("schema_projection_limit");
                var childPath = path + "/" + property.Name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
                var type = property.Value.TryGetProperty("type", out var declared) && declared.ValueKind == JsonValueKind.String ? declared.GetString()! : "unknown";
                found.Add(new(childPath, property.Name, type, depth, required.Contains(property.Name), type == "object"));
                if (type == "object" && property.Value.TryGetProperty("properties", out _)) Walk(property.Value, childPath, depth + 1);
            }
        }
    }
    public static bool IsRecords(JsonElement schema) => IsObject(schema) && schema.TryGetProperty("properties", out var properties)
        && properties.TryGetProperty("$agentstration", out var marker) && marker.TryGetProperty("enum", out var constant)
        && constant.ValueKind == JsonValueKind.Array && constant.GetArrayLength() == 1 && constant[0].ValueKind == JsonValueKind.String && constant[0].GetString() == JsonRecordProjection.Format && Required(schema).Contains("$agentstration");

    public static JsonElement Records(JsonElement item) => JsonSerializer.SerializeToElement(new Dictionary<string, object>
    {
        ["type"] = "object",
        ["properties"] = new Dictionary<string, object>
        {
            ["$agentstration"] = new { type = "string", @enum = new[] { JsonRecordProjection.Format } },
            ["value"] = new { type = "array", minItems = 1, maxItems = JsonRecordProjection.MaximumRecords, items = item },
            ["recordContract"] = new { type = "object" },
            ["selectionPath"] = new { type = "string" }
        },
        ["required"] = new[] { "$agentstration", "value", "recordContract", "selectionPath" }
    });

    private static bool IsObject(JsonElement schema) => schema.ValueKind == JsonValueKind.Object
        && schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "object";
    private static HashSet<string> Required(JsonElement schema) => schema.TryGetProperty("required", out var required)
        ? required.EnumerateArray().Select(value => value.GetString()!).ToHashSet(StringComparer.Ordinal) : [];
}
