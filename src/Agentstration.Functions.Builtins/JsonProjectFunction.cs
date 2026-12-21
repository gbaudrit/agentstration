using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Contracts;

namespace Agentstration.Functions.Builtins;

public sealed partial class JsonProjectFunction : INativeTransformationFunction
{
    public NativeFunctionDescriptor Descriptor { get; } = CreateDescriptor();
    private static NativeFunctionDescriptor CreateDescriptor()
    {
        var descriptor = FunctionSchemas.Descriptor("json.project", """{"value":{},"target":{"type":"string","enum":["value","contents"]},"inputSchema":{"type":"object","x-agentstration-schema-binding":true},"paths":{"type":"array","minItems":1,"maxItems":64,"items":{"type":"string","minLength":1,"maxLength":1024}},"properties":{"type":"array","minItems":1,"maxItems":64,"items":{"type":"object","properties":{"name":{"type":"string","minLength":1,"maxLength":128},"path":{"type":"string","maxLength":1024}},"required":["name","path"],"additionalProperties":false}}}""", ["value"]);
        var schema = JsonNode.Parse(descriptor.InputSchema.GetRawText())!.AsObject();
        schema["oneOf"] = JsonNode.Parse("""[{"required":["paths"]},{"required":["properties"]}]""");
        return descriptor with { InputSchema = JsonSerializer.SerializeToElement(schema) };
    }
    public ValueTask<JsonElement> ExecuteAsync(JsonElement input, CancellationToken cancellationToken)
    {
        if (input.TryGetProperty("target", out var target) && target.GetString() != "value")
            throw new TransformationFunctionException("function_projection_target_unsupported", "Artifact content projection requires the governed platform content adapter.");
        var keep = input.TryGetProperty("paths", out var paths);
        if (keep == input.TryGetProperty("properties", out var properties))
            throw new TransformationFunctionException("function_projection_mode_required", "Select either property paths or explicit output mappings.");
        var value = input.GetProperty("value");
        if (keep) return ValueTask.FromResult(JsonPropertyProjection.Keep(value, paths.EnumerateArray().Select(path => path.GetString()!), cancellationToken));
        return ValueTask.FromResult(Project(value));
        JsonElement Project(JsonElement item)
        {
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in properties.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!values.TryAdd(property.GetProperty("name").GetString()!, FunctionJsonPointer.Select(item, property.GetProperty("path").GetString()!).Clone()))
                    throw new TransformationFunctionException("function_projection_duplicate", "Projected property names must be unique.");
            }
            return JsonSerializer.SerializeToElement(values);
        }
    }
}
