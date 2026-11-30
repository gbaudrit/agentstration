using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Contracts;

namespace Agentstration.Functions.Builtins;

public sealed partial class CollectionFilterFunction : INativeTransformationFunction
{
    public NativeFunctionDescriptor Descriptor { get; } = FunctionSchemas.Descriptor("collection.filter", """{"value":{"type":"array","maxItems":4096},"path":{"type":"string","maxLength":1024},"equals":{}}""", ["value", "path", "equals"], """{"type":"array"}""");
    public ValueTask<JsonElement> ExecuteAsync(JsonElement input, CancellationToken cancellationToken)
    {
        var values = new List<JsonElement>();
        foreach (var item in input.GetProperty("value").EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (JsonElement.DeepEquals(FunctionJsonPointer.Select(item, input.GetProperty("path").GetString()!), input.GetProperty("equals"))) values.Add(item);
        }
        return ValueTask.FromResult(JsonSerializer.SerializeToElement(values));
    }
}
