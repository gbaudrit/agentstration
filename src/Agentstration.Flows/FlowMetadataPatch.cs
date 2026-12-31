using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.Flows;

/// <summary>A missing map preserves existing values. A supplied map replaces only editable entries.</summary>
[JsonConverter(typeof(FlowMetadataPatchConverter))]
public sealed record FlowMetadataPatch(
    IReadOnlyDictionary<string, string>? Tags = null,
    IReadOnlyDictionary<string, string>? Annotations = null)
{
    public bool IsEmpty => Tags is null && Annotations is null;

    public static bool IsProtected(string key) =>
        key.StartsWith("agentstration.io/", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("flow.", StringComparison.OrdinalIgnoreCase)
        || key is "systemManaged" or "systemKind" or "knowledge.capabilities" or "sourceAgentResourceId" or "sourceAgentGeneration";

    public ResourceMetadata Apply(ResourceMetadata current) => current with
    {
        Tags = Replace(current.Tags, Tags),
        Annotations = Replace(current.Annotations, Annotations)
    };

    private static IReadOnlyDictionary<string, string> Replace(
        IReadOnlyDictionary<string, string> current, IReadOnlyDictionary<string, string>? incoming)
    {
        if (incoming is null) return current;
        var result = current.Where(pair => IsProtected(pair.Key)).ToDictionary(StringComparer.Ordinal);
        foreach (var (key, value) in incoming)
        {
            if (string.IsNullOrWhiteSpace(key) || value is null)
                throw Invalid("Metadata keys must be nonempty and values must be strings.");
            if (IsProtected(key) && (!current.TryGetValue(key, out var saved) || saved != value))
                throw Invalid("A protected Flow key cannot be set as descriptive metadata.");
            result[key] = value;
        }
        return result;
    }

    public static FlowMetadataPatch FromEnvelope(JsonElement metadata)
    {
        if (metadata.ValueKind != JsonValueKind.Object) throw Invalid("Expected a metadata object.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in metadata.EnumerateObject())
        {
            if (!names.Add(property.Name))
                throw Invalid("Duplicate Flow metadata property.");
            if ((property.Name.Equals("tags", StringComparison.OrdinalIgnoreCase) && property.Name != "tags")
                || (property.Name.Equals("annotations", StringComparison.OrdinalIgnoreCase) && property.Name != "annotations"))
                throw Invalid("Use the canonical tags and annotations property names.");
        }
        return new(ReadMap(metadata, "tags"), ReadMap(metadata, "annotations"));
    }

    private static IReadOnlyDictionary<string, string>? ReadMap(JsonElement metadata, string name)
    {
        if (!metadata.TryGetProperty(name, out var map)) return null;
        if (map.ValueKind != JsonValueKind.Object) throw Invalid($"metadata.{name} must be an object.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in map.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(entry.Name)
                || !values.TryAdd(entry.Name, entry.Value.GetString()!))
                throw Invalid($"metadata.{name} requires distinct, nonempty keys and string values.");
        }
        return values;
    }

    private static FlowValidationException Invalid(string message) => new("invalid_flow_metadata", message);
}

public sealed class FlowMetadataPatchConverter : JsonConverter<FlowMetadataPatch>
{
    public override FlowMetadataPatch Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(p => p.Name is not ("tags" or "annotations")))
            throw new JsonException("Only tags and annotations can be updated here.");
        try { return FlowMetadataPatch.FromEnvelope(root); }
        catch (FlowValidationException exception) { throw new JsonException(exception.Message, exception); }
    }

    public override void Write(Utf8JsonWriter writer, FlowMetadataPatch value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        WriteMap(writer, "tags", value.Tags);
        WriteMap(writer, "annotations", value.Annotations);
        writer.WriteEndObject();
    }

    private static void WriteMap(Utf8JsonWriter writer, string name, IReadOnlyDictionary<string, string>? values)
    {
        if (values is null) return;
        writer.WriteStartObject(name);
        foreach (var (key, value) in values) writer.WriteString(key, value);
        writer.WriteEndObject();
    }
}
