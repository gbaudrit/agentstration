using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Functions.Abstractions;

namespace Agentstration.Functions.Builtins;

public sealed class JsonSelectFunction : INativeTransformationFunction
{
    public NativeFunctionDescriptor Descriptor { get; } = FunctionSchemas.Descriptor("json.select", """{"value":{},"path":{"type":"string","maxLength":1024}}""", ["value", "path"]);
    public ValueTask<JsonElement> ExecuteAsync(JsonElement input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(FunctionJsonPointer.Select(input.GetProperty("value"), input.GetProperty("path").GetString()!).Clone());
    }
}

public sealed class JsonProjectFunction : INativeTransformationFunction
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

public sealed class CollectionFilterFunction : INativeTransformationFunction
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

public sealed class CollectionDistinctFunction : INativeTransformationFunction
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
