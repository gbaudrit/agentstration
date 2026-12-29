using System.Text.Json;

namespace Agentstration.Schemas;

/// <summary>Presentation metadata never changes the validation of a concrete business value.</summary>
public static class StringPresentation
{
    public const string Keyword = "x-agentstration.presentation";
    public const string AcceptReference = "x-agentstration.acceptReference";

    public static bool IsChoice(string? value) => value is "auto" or "reference" or "value";

    public static bool Eligible(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type)) return false;
        if (type.ValueKind == JsonValueKind.String) return type.ValueEquals("string");
        if (type.ValueKind != JsonValueKind.Array) return false;
        var found = false;
        foreach (var item in type.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return false;
            if (item.ValueEquals("string")) found = true;
            else if (!item.ValueEquals("null")) return false;
        }
        return found;
    }

    public static string Read(JsonElement schema) =>
        Eligible(schema) && schema.TryGetProperty(Keyword, out var value) && value.ValueKind == JsonValueKind.String
            && IsChoice(value.GetString()) ? value.GetString()! : "auto";
}
