using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSpaces;

namespace Agentstration.Infrastructure.Storage;

internal static class StructuredIngestionInput
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async Task<byte[]> ReadAsync(Stream data, int chunkBytes, int maximumBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var block = new byte[chunkBytes];
        while (true)
        {
            var read = await data.ReadAsync(block.AsMemory(), ct);
            if (read == 0) break;
            if (buffer.Length + read > maximumBytes)
                throw InputLimit(maximumBytes);
            await buffer.WriteAsync(block.AsMemory(0, read), ct);
        }

        return buffer.ToArray();
    }

    internal static async Task<JsonElement> ToLogicalAsync(string mediaType, byte[] original,
        AscStructuredIngestionLimits limits, Func<JsonElement, CancellationToken, Task<JsonElement>>? adapt, CancellationToken ct)
    {
        var normalized = mediaType.Split(';', 2)[0].Trim().ToLowerInvariant();
        JsonElement logical;
        try
        {
            if (normalized.EndsWith("+xml", StringComparison.Ordinal) || normalized is "application/xml" or "text/xml")
            {
                if (adapt is null)
                    throw Error("adaptation_required", "The native input needs an accepted adaptation.");
                var offset = original.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
                logical = await adapt(JsonSerializer.SerializeToElement(StrictUtf8.GetString(original.AsSpan(offset))), ct);
            }
            else if ((normalized.EndsWith("+json", StringComparison.Ordinal) || normalized == "application/json") && adapt is null)
            {
                using var document = JsonDocument.Parse(original, new JsonDocumentOptions { MaxDepth = limits.MaximumJsonDepth });
                logical = document.RootElement.Clone();
            }
            else throw Error("media_type_unsupported", "The input media type and accepted adaptation do not match.");
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        { throw Error("input_invalid", "The native content is invalid for its media type."); }

        if (JsonSerializer.SerializeToUtf8Bytes(logical, AscContract.JsonOptions).Length > limits.MaximumLogicalBytes)
            throw Error("logical_limit", FormattableString.Invariant($"The logical input exceeds the structured ingestion limit of {limits.MaximumLogicalBytes} bytes."));

        return logical;
    }

    internal static DataSpaceException InputLimit(int maximumBytes) =>
        Error("input_limit", FormattableString.Invariant($"The original input exceeds the structured ingestion limit of {maximumBytes} bytes."));

    private static DataSpaceException Error(string code, string message) => new("structured_ingestion_" + code, message);
}
