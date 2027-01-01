using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace Agentstration.Runtime.Core;

public static class RuntimeReferenceJson
{
    private const int MaximumDepth = 32;

    public static async Task<JsonElement> MapStringsAsync(JsonElement source, JsonElement? schema,
        Func<string, JsonElement?, string, CancellationToken, ValueTask<string>> convert,
        CancellationToken cancellationToken, Func<string, bool>? protectPropertyName = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        await WriteAsync(source, schema, "", 0);
        writer.Flush();
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();

        async Task WriteAsync(JsonElement value, JsonElement? contract, string pointer, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > MaximumDepth)
                throw new Agentstration.Runtime.Abstractions.RuntimeGovernedOperationException(
                    "reference_input_limit", "The JSON exceeds the reference processing depth limit.");

            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    // Renaming a protected key can collide with another key and change its meaning.
                    if (protectPropertyName is not null && value.EnumerateObject().Any(item => protectPropertyName(item.Name)))
                    {
                        writer.WriteStringValue(RuntimeReferenceDelivery.UnavailableValue);
                        break;
                    }
                    writer.WriteStartObject();
                    var properties = Property(contract, "properties");
                    foreach (var item in value.EnumerateObject())
                    {
                        writer.WritePropertyName(item.Name);
                        await WriteAsync(item.Value, Property(properties, item.Name), $"{pointer}/{Encode(item.Name)}", depth + 1);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    var items = Property(contract, "items");
                    var index = 0;
                    foreach (var item in value.EnumerateArray())
                        await WriteAsync(item, items, $"{pointer}/{(index++).ToString(CultureInfo.InvariantCulture)}", depth + 1);
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.String:
                    writer.WriteStringValue(await convert(value.GetString()!, contract, pointer, cancellationToken));
                    break;
                default:
                    value.WriteTo(writer);
                    break;
            }
        }
    }

    private static string Encode(string segment) => segment.Replace("~", "~0", StringComparison.Ordinal)
        .Replace("/", "~1", StringComparison.Ordinal);

    public static JsonElement? Property(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var value) ? value : null;

    public static string? ReadString(JsonElement? schema, string name) =>
        Property(schema, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
