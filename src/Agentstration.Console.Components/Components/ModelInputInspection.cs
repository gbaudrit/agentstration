using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Web.Components;

public sealed record ModelInputField(string Path, string? Before, string? Sent, IReadOnlyList<string> References)
{
    public int? LengthChange => Before is not null && Sent is not null
        ? Sent.EnumerateRunes().Count() - Before.EnumerateRunes().Count() : null;
}

public sealed record CapturedReference(string? Path, string Alias);

internal static partial class ModelInputInspection
{
    internal static readonly JsonSerializerOptions FormattedJson = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static IReadOnlyList<ModelInputField> ChangedFields(ModelInputComparisonPart part)
    {
        using var before = ReadJson(part.Before);
        using var sent = ReadJson(part.Sent);
        return part.Changes.GroupBy(change => change.Path, StringComparer.Ordinal).Select(group =>
        {
            var original = FieldText(part.Before, before, group.Key, part.ToolCallId is not null);
            var transmitted = FieldText(part.Sent, sent, group.Key, part.ToolCallId is not null);
            var observed = group.Select(change => change.Alias).Where(alias => IsPresent(transmitted, alias))
                .Distinct(StringComparer.Ordinal).ToArray();
            return new ModelInputField(group.Key, original, transmitted, observed);
        }).ToArray();
    }

    internal static IReadOnlyList<CapturedReference> ScanCapture(ToolResponseCapture capture, bool prompt)
    {
        using var json = capture.IsTruncated ? null : ReadJson(capture.Content);
        List<CapturedReference> result = [];
        if (json is null) AddMatches(capture.Content, null, result);
        else
        {
            if (prompt && json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("instructions", out var instructions) &&
                instructions.ValueKind == JsonValueKind.String)
            {
                AddMatches(instructions.GetString()!, "/instructions", result);
            }
            foreach (var part in CapturedParts(json.RootElement, prompt))
                ScanValue(part.Value, part.Path, result);
        }
        return result;
    }

    internal static IReadOnlyList<ModelInputField> CapturedFields(
        ToolResponseCapture capture, ModelInputComparison comparison, bool prompt)
    {
        // Only pair complete source parts. A marker alone does not identify an original value.
        if (capture.IsTruncated) return [];
        using var json = ReadJson(capture.Content);
        if (json is null) return [];
        var parts = CapturedParts(json.RootElement, prompt);
        return comparison.Parts.Where(part => part.Changes.Count != 0 && (part.ToolCallId is null) == prompt)
            .Select(part => (Part: part, Path: FindCapturePath(part, parts)))
            .Where(item => item.Path is not null).GroupBy(item => item.Path, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .SelectMany(group => ChangedFields(group.Single().Part)
                .Where(field => field.References.Count != 0)
                .Select(field => field with { Path = group.Key + field.Path })).ToArray();
    }

    internal static string? FormatCapture(ToolResponseCapture capture)
    {
        if (capture.IsTruncated || capture.Content.Length > 65_536) return null;
        using var json = ReadJson(capture.Content, allowDuplicateProperties: true);
        return json?.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? JsonSerializer.Serialize(json.RootElement, FormattedJson) : null;
    }

    internal static string FormatPart(string text, bool structured)
    {
        if (!structured) return text;
        using var json = ReadJson(text);
        return json is null ? text : JsonSerializer.Serialize(json.RootElement, FormattedJson);
    }

    private static string? FindCapturePath(ModelInputComparisonPart part, IReadOnlyList<CapturedPart> captured)
    {
        using var sent = part.ToolCallId is null ? null : ReadJson(part.Sent);
        string? path = null;
        foreach (var item in captured)
        {
            var matches = part.ToolCallId is null
                ? string.Equals(item.Key, part.Role, StringComparison.OrdinalIgnoreCase) && item.Value.GetString() == part.Sent
                : sent is not null && item.Key == part.ToolCallId && JsonElement.DeepEquals(item.Value, sent.RootElement);
            if (!matches) continue;
            if (path is not null) return null;
            path = item.Path;
        }
        return path;
    }

    private static IReadOnlyList<CapturedPart> CapturedParts(JsonElement root, bool prompt) =>
        prompt ? PromptParts(root) : ToolParts(root);

    private static IReadOnlyList<CapturedPart> PromptParts(JsonElement root)
    {
        List<CapturedPart> parts = [];
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("messages", out var messages) ||
            messages.ValueKind != JsonValueKind.Array) return parts;
        var messageIndex = -1;
        foreach (var message in messages.EnumerateArray())
        {
            messageIndex++;
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("role", out var role) ||
                role.ValueKind != JsonValueKind.String || !message.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array) continue;
            var contentIndex = -1;
            foreach (var value in content.EnumerateArray())
            {
                contentIndex++;
                if (value.ValueKind == JsonValueKind.String)
                    parts.Add(new(role.GetString()!, FormattableString.Invariant($"/messages/{messageIndex}/content/{contentIndex}"), value));
            }
        }
        return parts;
    }

    private static IReadOnlyList<CapturedPart> ToolParts(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) return [];
        List<CapturedPart> parts = [];
        var index = -1;
        foreach (var item in root.EnumerateArray())
        {
            index++;
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("callId", out var id) &&
                id.ValueKind == JsonValueKind.String && item.TryGetProperty("result", out var result))
                parts.Add(new(id.GetString()!, FormattableString.Invariant($"/{index}/result"), result));
        }
        return parts;
    }

    private readonly record struct CapturedPart(string Key, string Path, JsonElement Value);

    private static string? FieldText(string text, JsonDocument? json, string pointer, bool toolResult)
    {
        if (pointer.Length == 0 && !toolResult) return text;
        if (json is null || pointer.Length > 0 && pointer[0] != '/') return null;

        var value = json.RootElement;
        foreach (var token in pointer.Split('/').Skip(1))
        {
            var key = token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property)) value = property;
            else if (value.ValueKind == JsonValueKind.Array &&
                int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < value.GetArrayLength())
                value = value[index];
            else return null;
        }
        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
    }

    private static void ScanValue(JsonElement value, string pointer, List<CapturedReference> result)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                    ScanValue(property.Value, pointer + "/" + property.Name.Replace("~", "~0", StringComparison.Ordinal)
                        .Replace("/", "~1", StringComparison.Ordinal), result);
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in value.EnumerateArray())
                    ScanValue(item, pointer + "/" + (index++).ToString(CultureInfo.InvariantCulture), result);
                break;
            case JsonValueKind.String:
                AddMatches(value.GetString()!, pointer, result);
                break;
        }
    }

    private static void AddMatches(string value, string? pointer, List<CapturedReference> result)
    {
        foreach (Match match in ReferenceMarker().Matches(value))
            if (match.Index == 0 || value[match.Index - 1] != '\\')
                result.Add(new(pointer, match.Value));
    }

    private static bool IsPresent(string? text, string alias)
    {
        if (text is null || alias.Length == 0) return false;
        for (var start = 0; start < text.Length;)
        {
            var index = text.IndexOf(alias, start, StringComparison.Ordinal);
            if (index == -1) return false;
            if (index == 0 || text[index - 1] != '\\') return true;
            start = index + alias.Length;
        }
        return false;
    }

    private static JsonDocument? ReadJson(string text, bool allowDuplicateProperties = false)
    {
        try { return JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = allowDuplicateProperties }); }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex(@"\[\[(?:v:[a-f0-9]{32}|d:[a-f0-9]{32}/[a-zA-Z0-9_-]{1,63})\]\]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ReferenceMarker();
}
