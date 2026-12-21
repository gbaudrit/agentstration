using System.Text.Json;

namespace Agentstration.Web.Components.JsonSchema;

public static class JsonSchemaInputSchema
{
    public static JsonSchemaInputValidationState ValidateValue(JsonElement? schema, JsonElement value)
    {
        var analysis = JsonSchemaInputModel.Analyze(schema, allowAnyRoot: true);
        IReadOnlyList<JsonSchemaInputIssue> issues = analysis.Root is not null ? JsonSchemaInputModel.Validate(value, analysis.Root)
            : System.Text.Encoding.UTF8.GetByteCount(value.GetRawText()) > JsonSchemaInputModel.MaximumValueBytes
                ? [new("$", "ValueTooLarge")] : [];
        return new(issues.Count == 0, value.Clone(), issues, !analysis.CanRender, analysis.FallbackReason);
    }

    public static JsonElement? ObjectProperty(JsonElement? schema, string propertyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        if (schema is not { ValueKind: JsonValueKind.Object }
            || !schema.Value.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object
            || !properties.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.Object)
            return null;
        return property.Clone();
    }
}
