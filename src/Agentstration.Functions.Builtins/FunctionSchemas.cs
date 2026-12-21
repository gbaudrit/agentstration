using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Contracts;

namespace Agentstration.Functions.Builtins;

public static class FunctionSchemas
{
    public static NativeFunctionDescriptor Descriptor(string id, string properties, string[] required, string output = "{}") =>
        new(id, "1.0.0", JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = JsonSerializer.Deserialize<JsonElement>(properties),
            required,
            additionalProperties = false
        }), JsonSerializer.Deserialize<JsonElement>(output));
}
