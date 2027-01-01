using System.Text.Json;

namespace Agentstration.Models;

public static class LegacyModelProfileOutput
{
    public const string ErrorCode = "model_profile_output_migration_required";
    public const string Guidance = "Review the consumers of this Model Profile, publish their output contracts, and explicitly apply the output migration. For manifests, move the intent to the appropriate Agent contracts and remove definition.output.";

    public static bool RequiresMigration(JsonElement? output)
    {
        if (output is null || output.Value.ValueKind == JsonValueKind.Null) return false;
        if (output.Value.ValueKind != JsonValueKind.Object) return true;
        return output.Value.EnumerateObject().Any(property => property.Name.ToLowerInvariant() switch
        {
            "format" => !IsText(property.Value),
            "jsonschema" => property.Value.ValueKind != JsonValueKind.Null,
            "strict" => property.Value.ValueKind != JsonValueKind.False,
            _ => true
        });
    }

    public static void EnsureMigrated(ModelProfileProperties definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (RequiresMigration(definition.LegacyOutput))
            throw new ModelProfileValidationException(ErrorCode, Guidance);
    }

    private static bool IsText(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? string.Equals(value.GetString(), "text", StringComparison.OrdinalIgnoreCase)
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var index) && index == 0;
}
