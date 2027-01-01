using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

/// <summary>
/// A trusted server extension requiring FullResponse. It receives the complete symbolic
/// candidate before reference resolution. Only string values can change. Implementations
/// must be deterministic and use a new ID when their behavior changes.
/// </summary>
public interface IRuntimeFullResponseProcessor
{
    string Id { get; }
    int Order { get; }
    bool AppliesTo(RuntimeAssignmentTargetKind target);
    ValueTask<JsonElement> ProcessAsync(JsonElement candidate, CancellationToken cancellationToken);
}

public sealed class RuntimeOutputPipeline
{
    internal const int MaximumOutputLength = 2 * 1024 * 1024;
    private readonly Dictionary<string, IRuntimeFullResponseProcessor> processors = new(StringComparer.Ordinal);

    public RuntimeOutputPipeline(IEnumerable<IRuntimeFullResponseProcessor> processors)
    {
        foreach (var processor in processors)
        {
            if (string.IsNullOrWhiteSpace(processor.Id) || !this.processors.TryAdd(processor.Id, processor))
                throw new InvalidOperationException("Output processors require unique non-empty identifiers.");
        }
    }

    // Pin the chain before any public delta. Later registrations cannot change a resumed Run.
    public IReadOnlyList<string>? Plan(RuntimeAssignmentTargetKind target)
    {
        var ids = processors.Values.Where(processor => processor.AppliesTo(target))
            .OrderBy(processor => processor.Order).ThenBy(processor => processor.Id, StringComparer.Ordinal)
            .Select(processor => processor.Id).ToArray();
        return ids.Length == 0 ? null : ids;
    }

    internal async ValueTask<JsonElement> ProcessAsync(JsonElement candidate, IReadOnlyList<string> ids,
        CancellationToken cancellationToken)
    {
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!processors.TryGetValue(id, out var processor))
                throw new RuntimeGovernedOperationException("output_processor_unavailable", "A required output processor is unavailable.");

            try
            {
                var result = await processor.ProcessAsync(candidate, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (result.GetRawText().Length > MaximumOutputLength || !PreservesStructure(candidate, result))
                    throw new InvalidOperationException("The processor returned an invalid result.");
                candidate = result.Clone();
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Processor exceptions may contain private candidates or reference markers.
                throw new RuntimeGovernedOperationException("output_processor_failed", "The response could not be processed.");
            }
        }
        return candidate;
    }

    private static bool PreservesStructure(JsonElement before, JsonElement after, int depth = 0)
    {
        if (depth > 32 || before.ValueKind != after.ValueKind) return false;
        switch (before.ValueKind)
        {
            case JsonValueKind.String:
                return true;
            case JsonValueKind.Object:
                var properties = after.EnumerateObject();
                foreach (var property in before.EnumerateObject())
                    if (!properties.MoveNext() || !properties.Current.NameEquals(property.Name)
                        || !PreservesStructure(property.Value, properties.Current.Value, depth + 1)) return false;
                return !properties.MoveNext();
            case JsonValueKind.Array:
                var items = after.EnumerateArray();
                foreach (var item in before.EnumerateArray())
                    if (!items.MoveNext() || !PreservesStructure(item, items.Current, depth + 1)) return false;
                return !items.MoveNext();
            default:
                return JsonElement.DeepEquals(before, after);
        }
    }
}
