using System.Text.Json;
using Agentstration.Functions.Abstractions;

namespace Agentstration.Functions.Builtins;

/// <summary>Bounded property selection shared by native execution and declared-contract projection.</summary>
public static class JsonPropertyProjection
{
    public const int MaximumPaths = 64;
    public const int MaximumItems = 4096;

    public static IReadOnlyList<string> Normalize(IEnumerable<string> paths)
    {
        var values = paths.ToArray();
        if (values.Length is < 1 or > MaximumPaths || values.Any(string.IsNullOrEmpty)
            || values.Distinct(StringComparer.Ordinal).Count() != values.Length) throw Invalid();
        foreach (var path in values) _ = Segments(path);
        return values.Where(path => !values.Any(parent => path != parent && path.StartsWith(parent + "/", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyList<string> Segments(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 1024 || path[0] != '/') throw Invalid();
        var segments = path[1..].Split('/');
        if (segments.Length > 12) throw Invalid();
        foreach (var encoded in segments)
            for (var index = 0; index < encoded.Length; index++)
                if (encoded[index] == '~' && (++index >= encoded.Length || encoded[index] is not ('0' or '1'))) throw Invalid();
        return segments.Select(segment => segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)).ToArray();
    }

    public static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    public static JsonElement Keep(JsonElement value, IEnumerable<string> paths, CancellationToken ct)
    {
        var selected = Normalize(paths).Select(Segments).ToArray();
        if (value.ValueKind != JsonValueKind.Array) return Object(value, selected, ct);
        if (value.GetArrayLength() > MaximumItems) throw Invalid();
        var output = new List<JsonElement>();
        foreach (var item in value.EnumerateArray()) output.Add(Object(item, selected, ct));
        return JsonSerializer.SerializeToElement(output);
    }

    private static JsonElement Object(JsonElement value, IReadOnlyList<IReadOnlyList<string>> paths, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (value.ValueKind != JsonValueKind.Object)
            throw new TransformationFunctionException("function_projection_object_required", "Property projection requires objects, or a collection of objects.");
        var output = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var group in paths.GroupBy(path => path[0], StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!value.TryGetProperty(group.Key, out var property)) continue; // Optional absent properties stay absent.
            output[group.Key] = group.Any(path => path.Count == 1) || property.ValueKind == JsonValueKind.Null ? property.Clone()
                : Object(property, group.Select(path => (IReadOnlyList<string>)path.Skip(1).ToArray()).ToArray(), ct);
        }
        return JsonSerializer.SerializeToElement(output);
    }

    private static TransformationFunctionException Invalid() => new("function_projection_paths_invalid", "Select between one and 64 distinct bounded property paths.");
}
