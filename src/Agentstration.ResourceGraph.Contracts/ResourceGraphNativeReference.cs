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
        var address = value.TryGetProperty("address", out var exact) ? exact
            : value.TryGetProperty("type", out var type) ? type : value;
        if (!address.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) return null;
        var reference = address.Deserialize<ResourceReference>(Json) ?? throw new JsonException();
        if (reference.ScopeRef is null && Text(value, "scopeRef") is { } owner)
            reference = reference with { ScopeRef = ResourceScopeRef.Parse(owner) };
        var version = Text(value, "version");
        var output = Text(value, "output");
        Guid? uid = Text(value, "resourceUid") is { } resourceUid ? Guid.Parse(resourceUid)
            : Text(value, "uid") is { } nativeUid ? Guid.Parse(nativeUid)
            : Text(value, "typeUid") is { } typeUid ? Guid.Parse(typeUid) : null;
        long? generation = value.TryGetProperty("generation", out var number) ? number.GetInt64() : null;
        return new(reference, version, output, output is null ? null : Text(value, "kind") ?? producerKind, uid, generation);
    }

    public static ResourceGraphRequirement Requirement(string name, string description, string kind, string field,
        JsonElement value, int minimum = 1, bool ordersApplication = true, string? producerKind = null) =>
        new(name, description, kind, field)
        {
            Minimum = minimum,
            OrdersApplication = ordersApplication,
            References = Read(value, producerKind) is { } reference ? [reference] : []
        };

    public static ResourceGraphRequirement TypeRequirement(string description, string kind, JsonElement value)
    {
        if (HasPortableTypePin(value))
            return new("type", description, kind, "definition.type")
            { References = ReadPortableType(value, kind) is { } portable ? [portable] : [] };
        var requirement = Requirement("type", description, kind, "definition.type", value);
        if (Field(value, "extensionContribution") is { ValueKind: JsonValueKind.Object })
            return requirement with { References = [], ExternalSelector = value.Clone() };
        if (requirement.References is not [var reference]) return requirement;
        if (reference.Uid is null) return requirement with { References = [] };
        var selected = value.TryGetProperty("resourceRef", out var wrapped) ? wrapped : value;
        return requirement with
        {
            References = [reference with { TypePin = new(Text(selected, "schemaDigest"), Text(selected, "contractDigest")) }]
        };
    }

    public static bool HasPortableSelector(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("resourceRef", out _);

    public static bool HasPortableTypePin(JsonElement value) =>
        Field(value, "resourceRef") is { ValueKind: JsonValueKind.Object } selector
        && (selector.TryGetProperty("schemaDigest", out _) || selector.TryGetProperty("contractDigest", out _));

    public static ResourceGraphReference? ReadPortableType(JsonElement value, string kind)
    {
        var selector = Field(value, "resourceRef");
        var version = Text(selector, "version");
        var schema = Text(selector, "schemaDigest");
        var contract = Text(selector, "contractDigest");
        if (version is not { Length: >= 1 and <= 64 }
            || version.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-'))
            || !Digest(schema) || !Digest(contract)) return null;
        return ReadPortable(value, kind, version) is { } reference
            ? reference with { TypePin = new(schema, contract) } : null;
    }

    public static ResourceGraphReference? ReadPortableResource(JsonElement value, string kind) => ReadPortable(value, kind, null);

    private static ResourceGraphReference? ReadPortable(JsonElement value, string kind, string? version)
    {
        var selector = Field(value, "resourceRef");
        if (selector.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 1
            || selector.EnumerateObject().Any(property => property.Name is not ("name" or "namespace" or "scopeRef" or "kind")
                && !(version is not null && property.Name is ("version" or "schemaDigest" or "contractDigest")))
            || Text(selector, "name") is not { Length: >= 1 and <= 128 } name || !char.IsAsciiLetterOrDigit(name[0])
            || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '_'))
            || selector.TryGetProperty("kind", out _) && Text(selector, "kind") != kind)
            return null;

        ResourceNamespace? @namespace = null;
        if (selector.TryGetProperty("namespace", out var namespaceField) && namespaceField.ValueKind != JsonValueKind.Null)
        {
            if (Text(selector, "namespace") is not { Length: >= 1 and <= 128 } ns || !char.IsAsciiLetterOrDigit(ns[0])
                || ns.Any(character => character is not (>= 'a' and <= 'z') && !char.IsAsciiDigit(character) && character is not ('.' or '-')))
                return null;
            @namespace = new ResourceNamespace(ns);
        }

        ResourceScopeRef? scope = null;
        if (selector.TryGetProperty("scopeRef", out var scopeField) && scopeField.ValueKind != JsonValueKind.Null)
        {
            if (Text(selector, "scopeRef") is not { } text || !ResourceScopeRef.TryParse(text, out var owner)
                || owner.ToString() != text) return null;
            scope = owner;
        }

        return new(new(name, scope, @namespace), version) { InConsumerScope = true };
    }

    private static bool Digest(string? value) => value is { Length: 71 } && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.Skip(7).All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');

    public static ResourceGraphRequirement Many(string name, string description, string kind, string field,
        JsonElement values, string? member = null)
    {
        var references = new List<ResourceGraphReference>();
        if (values.ValueKind == JsonValueKind.Array)
            foreach (var value in values.EnumerateArray())
                if (Read(member is null ? value : Field(value, member)) is { } reference) references.Add(reference);
        return new(name, description, kind, field) { Minimum = 0, Maximum = null, References = references.AsReadOnly() };
    }

    public static JsonElement Write(JsonElement definition, ResourceGraphReference target, params string[] path) =>
        WriteCore(definition, target, false, path);

    public static JsonElement WriteSelector(JsonElement definition, ResourceGraphReference target, params string[] path) =>
        WriteCore(definition, target, true, path);

    private static JsonElement WriteCore(JsonElement definition, ResourceGraphReference target, bool selector, string[] path)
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
        if (target.Output is not null && target.ProducerKind is { } producer) value["kind"] = producer;
        if (target.Uid is { } uid) value["resourceUid"] = uid;
        if (target.Generation is { } generation) value["generation"] = generation;
        if (target.TypePin?.SchemaDigest is { } schemaDigest) value["schemaDigest"] = schemaDigest;
        if (target.TypePin?.ContractDigest is { } contractDigest) value["contractDigest"] = contractDigest;
        parent[path[^1]] = selector ? new JsonObject { ["resourceRef"] = value } : value;
        return JsonSerializer.SerializeToElement(root, Json);
    }

    public static JsonElement WriteMany(JsonElement definition, ResourceGraphReference target, string field,
        string? member = null, bool versioned = false, bool named = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (versioned && string.IsNullOrWhiteSpace(target.Version)) throw new ArgumentException("publication_version_required", nameof(target));
        var root = JsonNode.Parse(definition.GetRawText())!.AsObject();
        if (root[field] is null) root[field] = new JsonArray();
        var values = root[field]!.AsArray();
        JsonNode value = JsonSerializer.SerializeToNode(target.Resource, Json)!;
        if (member is not null)
        {
            value = new JsonObject { [member] = value };
            if (versioned) value["version"] = target.Version;
            if (named) value["name"] = target.Resource.Name;
        }
        if (!values.Any(existing => JsonNode.DeepEquals(existing, value))) values.Add(value);
        return JsonSerializer.SerializeToElement(root, Json);
    }

    public static string? Text(JsonElement definition, string field) =>
        Field(definition, field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
