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
    public FlowCollectionReadMode Mode { get; init; }
    public int MaximumPages { get; init; } = 32;

    public bool IsValid() =>
        IsIdentifier(Kind, 64) && Resource is not null && IsIdentifier(Resource.Name, 128)
        && IsIdentifier(Output, 128) && (Operation is null || IsIdentifier(Operation, 128))
        && (OutputRevision is null || IsIdentifier(OutputRevision, 128))
        && Enum.IsDefined(Mode) && MaximumPages is >= 1 and <= MaximumPageCount
        && ArrayPath is { Count: <= 16 } && ArrayPath.All(segment => IsIdentifier(segment, 128))
        && (Arguments is null || Encoding.UTF8.GetByteCount(Arguments.Value.GetRawText()) <= MaximumArgumentBytes);

    public JsonElement? FindArray(JsonElement value)
    {
        foreach (var segment in ArrayPath)
        {
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(segment, out var property))
                value = property;
            else if (value.ValueKind == JsonValueKind.Array
                && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < value.GetArrayLength())
                value = value[index];
            else return null;
        }
        return value.ValueKind == JsonValueKind.Array ? value : null;
    }

    private static bool IsIdentifier(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl);
}

public static class FlowCollectionSources
{
    public static bool HasCollectionSources(this FlowGraphDefinition? graph) =>
        graph?.Steps.OfType<ForeachFlowStepDefinition>().Any(step => step.Source is not null) == true;
}
