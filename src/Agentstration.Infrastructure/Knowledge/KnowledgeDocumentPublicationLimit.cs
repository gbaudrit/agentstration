using System.Text.Json;
using Agentstration.Knowledge.Contracts;

namespace Agentstration.Infrastructure.Knowledge;

internal sealed class KnowledgeDocumentPublicationLimit(int maximum)
{
    private int received;

    public KnowledgePublicationLimitWarning? GetWarning(int published) => received > maximum
        ? new(received, published, maximum)
        : null;

    public JsonElement? Select(JsonElement records, int published)
    {
        var count = records.GetArrayLength();
        received = checked(received + count);
        var take = Math.Min(count, maximum - published);
        if (take == count) return records;
        if (take == 0) return null;
        return JsonSerializer.SerializeToElement(records.EnumerateArray().Take(take));
    }
}
