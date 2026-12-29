using System.Text.Json;

namespace Agentstration.Runtime.Abstractions;

public static class RuntimeSymbolicToolBinding
{
    public const string SchemaKeyword = "x-agentstration.toolBindingAliases";

    public static bool IsAlias(string? alias) => alias is { Length: > 0 and <= 63 }
        && char.IsAsciiLetterLower(alias[0])
        && alias.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character)
            || character is '-' or '_' or '.');

    public static string Marker(string alias, bool secret) => $"[[{(secret ? "s" : "p")}:{alias}]]";

    public static bool HasSyntax(string value) => value.Contains("[[p:", StringComparison.Ordinal)
        || value.Contains("[[s:", StringComparison.Ordinal);

    public static bool Accepts(JsonElement? schema, string marker) =>
        marker.Length is >= 7 and <= 69 && (marker.StartsWith("[[p:", StringComparison.Ordinal)
            || marker.StartsWith("[[s:", StringComparison.Ordinal)) && marker.EndsWith("]]", StringComparison.Ordinal)
        && IsAlias(marker[4..^2])
        && schema is { ValueKind: JsonValueKind.Object } property && property.TryGetProperty(SchemaKeyword, out var aliases)
        && aliases.ValueKind == JsonValueKind.Array
        && aliases.EnumerateArray().Any(alias => alias.ValueKind == JsonValueKind.String && alias.GetString() == marker);
}
