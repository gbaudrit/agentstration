using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Knowledge.Contracts;

namespace Agentstration.Infrastructure.Knowledge;

internal sealed class KnowledgeDocumentPublicationLimit(int maximum)
{
    private int received;

    public KnowledgePublicationLimitWarning? GetWarning(int published) => received > published
        ? new(received, published, maximum)
        : null;

    public ReadOnlyMemory<byte>? Select(ReadOnlyMemory<byte> content, string pointer, int published)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(content.Span); }
        catch (JsonException) { return content; } // The admitted ingestion reports the format failure.
        var selected = root;
        foreach (var segment in pointer.Split('/').Skip(1))
        {
            var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            selected = selected switch
            {
                JsonObject item when item.TryGetPropertyValue(name, out var value) => value,
                JsonArray array when int.TryParse(name, out var index) && index >= 0 && index < array.Count => array[index],
                _ => null
            };
        }
        var remaining = maximum - published;
        if (selected is JsonObject)
        {
            received = checked(received + 1);
            if (remaining == 0) return null;
            return content;
        }
        if (selected is not JsonArray records) return content;
        var count = records.Count;
        received = checked(received + count);
        if (count <= remaining) return content;
        if (remaining == 0) return null;
        while (records.Count > remaining) records.RemoveAt(records.Count - 1);
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }
}
