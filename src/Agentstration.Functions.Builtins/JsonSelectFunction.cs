using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Contracts;

namespace Agentstration.Functions.Builtins;

public sealed partial class JsonSelectFunction : INativeTransformationFunction
{
    public NativeFunctionDescriptor Descriptor { get; } = FunctionSchemas.Descriptor("json.select", """{"value":{},"path":{"type":"string","maxLength":1024}}""", ["value", "path"]);
    public ValueTask<JsonElement> ExecuteAsync(JsonElement input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(FunctionJsonPointer.Select(input.GetProperty("value"), input.GetProperty("path").GetString()!).Clone());
    }
}
