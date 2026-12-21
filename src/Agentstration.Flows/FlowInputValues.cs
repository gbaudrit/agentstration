using System.Text.Json;

namespace Agentstration.Flows;

/// <summary>Value shape at a Flow boundary, separate from an optional object contract.</summary>
public static class FlowInputValues
{
    public static JsonElement ObjectSchema { get; } = JsonSerializer.SerializeToElement(new { type = "object" });
    public static JsonElement StringSchema { get; } = JsonSerializer.SerializeToElement(new { type = "string" });
    public static JsonElement EffectiveSchema(JsonElement? declared)
    {
        if (declared is null) return ObjectSchema;
        if (declared.Value.ValueKind != JsonValueKind.Object || declared.Value.TryGetProperty("type", out _)) return declared.Value.Clone();
        var properties = declared.Value.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
        properties["type"] = JsonSerializer.SerializeToElement("object");
        return JsonSerializer.SerializeToElement(properties);
    }
    public static bool IsString(JsonElement? schema) => schema is { ValueKind: JsonValueKind.Object } value
        && value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "string";
    public static bool IsObject(JsonElement? schema) => schema is { ValueKind: JsonValueKind.Object } value
        && value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "object";
    public static bool IsTypeOnly(JsonElement? schema) => schema is { ValueKind: JsonValueKind.Object } value
        && value.EnumerateObject().Count() == 1 && (IsString(value) || IsObject(value));
    public static JsonElement AdaptChildInput(JsonElement value, JsonElement? target, int maximumBytes = int.MaxValue)
    {
        var result = value.ValueKind == JsonValueKind.Object && IsString(target)
            ? JsonSerializer.SerializeToElement(JsonSerializer.Serialize(value)) : value.Clone();
        if (System.Text.Encoding.UTF8.GetByteCount(result.GetRawText()) > maximumBytes)
            throw new FlowValidationException("flow_input_limit", "The Flow input exceeds the configured byte limit.");
        return result;
    }
    public static bool SerializesObject(JsonElement? source, JsonElement? target) => IsObject(source) && IsString(target);
}
