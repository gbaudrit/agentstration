using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Resources;

namespace Agentstration.ResourceGraph.Contracts;

/// <summary>Helpers for explicitly selected native fields, never a recursive dependency scanner.</summary>
public static class ResourceGraphNativeReference
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static JsonElement Field(JsonElement definition, params string[] path)
    {
        foreach (var segment in path)
        {
            if (definition.ValueKind != JsonValueKind.Object || !definition.TryGetProperty(segment, out definition)) return default;
        }
        return definition;
    }

    public static ResourceGraphReference? Read(JsonElement value, string? producerKind = null)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        if (value.TryGetProperty("resourceRef", out var wrapped)) value = wrapped;
        if (!value.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) return null;
        var reference = value.Deserialize<ResourceReference>(Json) ?? throw new JsonException();
        var version = Text(value, "version");
        var output = Text(value, "output");
        Guid? uid = Text(value, "resourceUid") is { } resourceUid ? Guid.Parse(resourceUid)
            : Text(value, "uid") is { } nativeUid ? Guid.Parse(nativeUid) : null;
        long? generation = value.TryGetProperty("generation", out var number) ? number.GetInt64() : null;
        return new(reference, version, output, output is null ? null : producerKind, uid, generation);
    }

    public static ResourceGraphRequirement Requirement(string name, string description, string kind, string field,
        JsonElement value, int minimum = 1, bool ordersApplication = true, string? producerKind = null) =>
        new(name, description, kind, field)
        {
            Minimum = minimum,
            OrdersApplication = ordersApplication,
            References = Read(value, producerKind) is { } reference ? [reference] : []
        };

    public static JsonElement Write(JsonElement definition, ResourceGraphReference target, params string[] path)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0) throw new ArgumentException("native_binding_path_required", nameof(path));
        var root = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var parent = root;
        foreach (var segment in path[..^1])
        {
            if (parent[segment] is null) parent[segment] = new JsonObject();
            parent = parent[segment]!.AsObject();
        }
        var value = JsonSerializer.SerializeToNode(target.Resource, Json)!.AsObject();
        if (target.Version is { } version) value["version"] = version;
        if (target.Output is { } output) value["output"] = output;
        if (target.Uid is { } uid) value["resourceUid"] = uid;
        if (target.Generation is { } generation) value["generation"] = generation;
        parent[path[^1]] = value;
        return JsonSerializer.SerializeToElement(root, Json);
    }

    public static string? Text(JsonElement definition, string field) =>
        Field(definition, field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
