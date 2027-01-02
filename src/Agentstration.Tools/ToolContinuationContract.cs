using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Tools;

public static class ToolContinuationContract
{
    public const int MaximumLifetimeSeconds = 1200;

    public static void Validate(RuntimeToolContinuation? continuation, JsonElement input, JsonElement? output)
    {
        if (continuation is null) return;
        if (continuation is not { Version: 1, InputPath.Length: > 0, ResultPath.Length: > 0 }
            || (continuation.ExpiryPath is null) == (continuation.LifetimeSeconds is null)
            || continuation.LifetimeSeconds is < 1 or > MaximumLifetimeSeconds
            || output is null)
            throw Invalid();

        try
        {
            ValidateString(input, continuation.InputPath, acceptsHandle: true);
            ValidateString(output.Value, continuation.ResultPath, acceptsHandle: true);
            if (continuation.ExpiryPath is { } expiry)
            {
                if (expiry == continuation.ResultPath) throw Invalid();
                ValidateString(output.Value, expiry, acceptsHandle: false);
            }
        }
        catch (ToolDefinitionValidationException exception) when (exception.Code != "tool_continuation_contract_invalid")
        {
            throw Invalid();
        }
    }

    private static void ValidateString(JsonElement schema, string path, bool acceptsHandle)
    {
        var property = ToolRelayArguments.PropertySchema(schema, path);
        if (!property.TryGetProperty("type", out var type)
            || (type.ValueKind != JsonValueKind.String || type.GetString() != "string")
                && (type.ValueKind != JsonValueKind.Array
                    || !type.EnumerateArray().Any(IsStringType)
                    || type.EnumerateArray().Any(value => !IsStringType(value)
                        && (value.ValueKind != JsonValueKind.String || value.GetString() != "null"))))
            throw Invalid();

        if (acceptsHandle)
        {
            string[] restrictions = ["pattern", "const", "enum", "$ref", "allOf", "anyOf", "oneOf", "not", "if"];
            if (restrictions.Any(name => property.TryGetProperty(name, out _))) throw Invalid();
            // The bounded handle uses arbitrary URL-safe characters.
            try { ToolInputSchemaValidator.Validate(property, JsonSerializer.SerializeToElement("p_Ab3D5efG7hiJ9klM2noPff")); }
            catch (ToolInputValidationException) { throw Invalid(); }
        }
    }

    private static bool IsStringType(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() == "string";

    private static ToolDefinitionValidationException Invalid() =>
        new("tool_continuation_contract_invalid", "The Tool continuation must declare compatible cursor fields and one expiry policy.");
}
