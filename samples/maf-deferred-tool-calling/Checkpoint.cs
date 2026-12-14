using System.Text.Json;

namespace Agentstration.DeferredToolCalling.Poc;

internal sealed record ModelSettings(string? OllamaModel, bool Streaming, bool MixedBatch = false, bool DeferredPair = false);

internal sealed record ToolOutcome(string Status, string Value);

internal sealed record PendingCall(string Id, string Name, JsonElement Arguments, JsonElement? Result = null);

internal sealed record Checkpoint(
    int Version,
    ModelSettings Model,
    JsonElement Session,
    PendingCall[] Pending,
    int ImmediateInvocations,
    string? FinalText)
{
    public const int CurrentVersion = 1;
    public bool IsComplete => FinalText is not null;
}

internal sealed class CheckpointFile(string path)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public bool Exists => File.Exists(path);

    public FileStream Lock() => new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public async Task<Checkpoint> ReadAsync(CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var checkpoint = await JsonSerializer.DeserializeAsync<Checkpoint>(stream, JsonOptions, cancellationToken);
        return checkpoint is { Version: Checkpoint.CurrentVersion }
            ? checkpoint
            : throw new InvalidDataException("Unsupported checkpoint format.");
    }

    public async Task WriteAsync(Checkpoint checkpoint, CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, checkpoint, JsonOptions, cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    public static JsonElement ToJson<T>(T value) => JsonSerializer.SerializeToElement(value, JsonOptions);
}
