using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Functions.Abstractions;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Functions.Contracts;

public sealed record JsonProjectionProperty(string Path, string Name, string Type, int Depth, bool Required, bool Container);
public sealed record JsonProjectionCandidates(IReadOnlyList<JsonProjectionProperty> Properties, string? Diagnostic = null);

/// <summary>Property choices and guarantees come only from bounded declared schemas.</summary>
public static class JsonProjectionContracts
{
    public static SchemaBindingSnapshot? InputContract(SchemaBindingSnapshot? input, IReadOnlyDictionary<string, SchemaBindingSnapshot>? bindings, JsonElement parameters)
    {
        if (ContentTarget(parameters) && input?.ArtifactContent is null && input is not null && bindings?.TryGetValue("inputSchema", out var content) == true
            && input.Content.TryGetProperty("properties", out var properties) && properties.TryGetProperty("artifacts", out _))
            return input with { ArtifactContent = content };
        return ContentTarget(parameters) || input?.ArtifactContent is null ? input : input with { ArtifactContent = null };
    }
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
    public static bool ContentTarget(JsonElement parameters) => parameters.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.String && target.GetString() == "contents";
    public static bool IsCollection(SchemaBindingSnapshot input) { try { return Shape(input).Collection; } catch (SchemaSelectionException) { return false; } }
    public static JsonProjectionCandidates Discover(SchemaBindingSnapshot parent)
    {
        var found = new List<JsonProjectionProperty>();
        try
        {
            var (_, item, _) = Shape(parent);
            Walk(item, "", 0);
            return new(found);
        }
        catch (SchemaSelectionException error) { return new([], error.Code); }
        catch (DataContractException error) { return new([], error.Code); }
        void Walk(JsonElement schema, string path, int depth)
        {
            if (depth > 12 || found.Count > 128) throw Invalid("schema_projection_limit");
            if (!IsObject(schema) || !schema.TryGetProperty("properties", out var properties)) throw Invalid("schema_projection_undetermined");
            var required = Required(schema);
            foreach (var property in properties.EnumerateObject())
            {
                if (found.Count >= 128) throw Invalid("schema_projection_limit");
                var childPath = path + "/" + JsonPropertyProjection.Escape(property.Name);
                var type = property.Value.TryGetProperty("type", out var declared) && declared.ValueKind == JsonValueKind.String ? declared.GetString()! : "unknown";
                found.Add(new(childPath, property.Name, type, depth, required.Contains(property.Name), type == "object"));
                if (type == "object" && property.Value.TryGetProperty("properties", out _)) Walk(property.Value, childPath, depth + 1);
            }
        }
    }

    public static SchemaBindingSnapshot Project(SchemaBindingSnapshot parent, JsonElement parameters) => ProjectCore(parent, parameters, false);
    private static SchemaBindingSnapshot ProjectCore(SchemaBindingSnapshot parent, JsonElement parameters, bool mapItems)
    {
        if (ContentTarget(parameters) && parent.ArtifactContent is { } content)
        {
            var projectedContent = ProjectCore(content, parameters, true);
            return parent with
            {
                Path = "json.project/artifact-contents",
                Source = null,
                SchemaUid = null,
                SchemaGeneration = null,
                ArtifactContent = projectedContent,
                ParentDefinitionHash = parent.DefinitionHash,
                Derivation = projectedContent.Derivation
            };
        }
        var (root, item, collection) = Shape(parent with { ArtifactContent = null });
        var mappingWholeValue = parameters.TryGetProperty("properties", out _) && !IsRecords(root) && !mapItems;
        var schema = ProjectObject(mappingWholeValue ? root : item, parameters);
        var produced = IsRecords(root) ? Records(schema) : collection && !mappingWholeValue
            ? JsonSerializer.SerializeToElement(new { type = "array", items = schema }) : schema;
        var paths = parameters.TryGetProperty("paths", out var selected) ? JsonPropertyProjection.Normalize(selected.EnumerateArray().Select(p => p.GetString()!))
            : parameters.GetProperty("properties").EnumerateArray().Select(p => p.GetProperty("path").GetString()!).ToArray();
        SchemaContractEvidence? evidence = parent.Source is { ScopeRef: { } scope, Namespace: { } ns } source
            && parent.SchemaUid is { } uid && parent.SchemaGeneration is { } generation
                ? new(source.Name, source.Version, scope, ns, uid, generation, parent.ParentDefinitionHash ?? parent.DefinitionHash, source.SchemaPath, parent.DefinitionHash) : null;
        return new("json.project/derived", SchemaFormatIds.JsonSchema, parent.Dialect, produced,
            JsonSchemaSelection.DefinitionHash(SchemaFormatIds.JsonSchema, parent.Dialect, produced))
        {
            ParentDefinitionHash = parent.DefinitionHash,
            Derivation = new("json.project", parent.DefinitionHash, parent.Path, paths, evidence, parent.Derivation)
            { Configuration = JsonSerializer.SerializeToElement(parameters.EnumerateObject().Where(p => p.Name is "paths" or "properties" or "target").ToDictionary(p => p.Name, p => p.Value.Clone())) }
        };
    }

    public static JsonElement ProjectObject(JsonElement schema, JsonElement parameters)
    {
        if (parameters.TryGetProperty("paths", out var paths))
            return Keep(schema, JsonPropertyProjection.Normalize(paths.EnumerateArray().Select(p => p.GetString()!)).Select(JsonPropertyProjection.Segments).ToArray());
        if (!parameters.TryGetProperty("properties", out var mapping) || mapping.ValueKind != JsonValueKind.Array || mapping.GetArrayLength() is < 1 or > 64)
            throw Invalid("schema_projection_undetermined");
        var properties = new JsonObject(); var required = new JsonArray();
        foreach (var property in mapping.EnumerateArray())
        {
            var name = property.GetProperty("name").GetString()!;
            var path = property.GetProperty("path").GetString()!;
            if (properties.ContainsKey(name)) throw Invalid("schema_projection_duplicate");
            var child = schema; var guaranteed = true;
            foreach (var segment in path.Length == 0 ? [] : JsonPropertyProjection.Segments(path))
            {
                guaranteed &= Required(child).Contains(segment);
                child = Property(child, segment);
            }
            properties[name] = JsonNode.Parse(child.GetRawText());
            if (guaranteed) required.Add(name);
        }
        return JsonSerializer.SerializeToElement(new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false });
    }

    private static JsonElement Keep(JsonElement schema, IReadOnlyList<IReadOnlyList<string>> paths)
    {
        if (!IsObject(schema)) throw Invalid("schema_projection_undetermined");
        var properties = new JsonObject(); var required = new JsonArray(); var sourceRequired = Required(schema);
        foreach (var group in paths.GroupBy(path => path[0], StringComparer.Ordinal))
        {
            var child = Property(schema, group.Key);
            properties[group.Key] = JsonNode.Parse((group.Any(path => path.Count == 1) ? child
                : Keep(child, group.Select(path => (IReadOnlyList<string>)path.Skip(1).ToArray()).ToArray())).GetRawText());
            if (sourceRequired.Contains(group.Key)) required.Add(group.Key);
        }
        return JsonSerializer.SerializeToElement(new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false });
    }

    private static JsonElement Property(JsonElement schema, string name) => IsObject(schema) && schema.TryGetProperty("properties", out var properties)
        && properties.TryGetProperty(name, out var child) ? child : throw Invalid("schema_projection_path_unknown");
    private static HashSet<string> Required(JsonElement schema) => schema.TryGetProperty("required", out var required)
        ? required.EnumerateArray().Select(value => value.GetString()!).ToHashSet(StringComparer.Ordinal) : [];
    private static bool IsObject(JsonElement schema) => schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String && type.GetString() == "object";
    private static (JsonElement Root, JsonElement Item, bool Collection) Shape(SchemaBindingSnapshot parent)
    {
        if (parent.ArtifactContent is { } content) return Shape(content);
        if (parent.Format != SchemaFormatIds.JsonSchema) throw Invalid("schema_format_incompatible");
        var root = JsonSchemaSelection.Select(parent.Content);
        var value = root;
        if (IsRecords(root) && (!root.GetProperty("properties").TryGetProperty("value", out value) || value.ValueKind != JsonValueKind.Object))
            throw Invalid("schema_projection_undetermined");
        if (value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "array"
            && value.TryGetProperty("items", out var item) && IsObject(item)) return (root, item, true);
        if (IsObject(value)) return (root, value, false);
        throw Invalid("schema_projection_undetermined");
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

    private static SchemaSelectionException Invalid(string code) => new(code);
}
