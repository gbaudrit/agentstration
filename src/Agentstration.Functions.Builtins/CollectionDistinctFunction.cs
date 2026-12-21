using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Contracts;

namespace Agentstration.Functions.Builtins;

public sealed partial class CollectionDistinctFunction : INativeTransformationFunction
{
    public NativeFunctionDescriptor Descriptor { get; } = FunctionSchemas.Descriptor("collection.distinct", """{"value":{"type":"array","maxItems":4096},"path":{"type":"string","maxLength":1024}}""", ["value", "path"], """{"type":"array"}""");
    public ValueTask<JsonElement> ExecuteAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var keys = new List<JsonElement>();
        var values = new List<JsonElement>();
        foreach (var item in input.GetProperty("value").EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = FunctionJsonPointer.Select(item, input.GetProperty("path").GetString()!);
            if (keys.Any(existing => JsonElement.DeepEquals(existing, key))) continue;
            keys.Add(key); values.Add(item);
        }
        return ValueTask.FromResult(JsonSerializer.SerializeToElement(values));
    }
}
