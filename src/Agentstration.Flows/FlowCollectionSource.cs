using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.Flows;

[JsonConverter(typeof(JsonStringEnumConverter<FlowCollectionReadMode>))]
public enum FlowCollectionReadMode
{
    [JsonStringEnumMemberName("single")] SingleRead,
    [JsonStringEnumMemberName("paged")] Paged
}

/// <summary>Connects a ForEach to a resource output that can be read as a collection.</summary>
public sealed record FlowCollectionSource
{
    public const int MaximumArgumentBytes = 32 * 1024;
    public const int MaximumPageBytes = 256 * 1024;
    public const int MaximumTraversalBytes = 1024 * 1024;
    public const int MaximumPositionLength = 16 * 1024;
    public const int MaximumPageCount = 128;

    public required string Kind { get; init; }
    public required ResourceReference Resource { get; init; }
    public required string Output { get; init; }
    public string? Operation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputRevision { get; init; }
    public JsonElement? Arguments { get; init; }
    public IReadOnlyList<string> ArrayPath { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? PageContext { get; init; }
    public FlowCollectionReadMode Mode { get; init; }
    public int MaximumPages { get; init; } = 32;

    public bool IsValid() =>
        IsIdentifier(Kind, 64) && Resource is not null && IsIdentifier(Resource.Name, 128)
        && IsIdentifier(Output, 128) && (Operation is null || IsIdentifier(Operation, 128))
        && (OutputRevision is null || IsIdentifier(OutputRevision, 128))
        && Enum.IsDefined(Mode) && MaximumPages is >= 1 and <= MaximumPageCount
        && ValidPath(ArrayPath)
        && (PageContext is null || PageContext.Count <= 16
            && PageContext.All(field => IsIdentifier(field.Key, 128) && ValidPath(field.Value)))
        && (Arguments is null || Encoding.UTF8.GetByteCount(Arguments.Value.GetRawText()) <= MaximumArgumentBytes);

    public JsonElement? FindArray(JsonElement value) =>
        Select(value, ArrayPath) is { ValueKind: JsonValueKind.Array } array ? array : null;

    public static JsonElement? Select(JsonElement value, IReadOnlyList<string> path)
    {
        foreach (var segment in path)
        {
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(segment, out var property))
                value = property;
            else if (value.ValueKind == JsonValueKind.Array
                && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < value.GetArrayLength())
                value = value[index];
            else return null;
        }
        return value;
    }

    private static bool ValidPath(IReadOnlyList<string>? path) =>
        path is { Count: <= 16 } && path.All(segment => IsIdentifier(segment, 128));

    private static bool IsIdentifier(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl);
}

public static class FlowCollectionSources
{
    public static bool HasCollectionSources(this FlowGraphDefinition? graph) =>
        graph?.Steps.OfType<ForeachFlowStepDefinition>().Any(step => step.Source is not null) == true;
}
