using System.Buffers;
using System.Text.Json;
using System.Threading.Channels;

namespace Agentstration.Extensions.Ollama;

internal sealed class OllamaToolLogOptions
{
    internal const string Section = "Ollama:ToolDiagnostics";
    public bool Enabled { get; init; }
    public string FilePath { get; init; } = "logs/ollama-tools.log";
    public bool IncludeSystemPrompt { get; init; }
    public bool IncludeToolSchemas { get; init; }
    public bool IncludeMessages { get; init; }
    public bool IncludeToolArguments { get; init; }
}

// The extension owns the file. No diagnostic payload is forwarded to the application logger.
internal sealed partial class OllamaToolLog : BackgroundService
{
    private const int FileLimit = 10 * 1024 * 1024;
    private readonly Channel<object> entries = Channel.CreateBounded<object>(new BoundedChannelOptions(16)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private int dropped;
    private readonly string path;
    private readonly ILogger<OllamaToolLog> logger;
    internal OllamaToolLogOptions Options { get; }

    public OllamaToolLog(OllamaToolLogOptions options, IHostEnvironment environment, ILogger<OllamaToolLog> logger)
    {
        Options = options;
        this.logger = logger;
        if (string.IsNullOrWhiteSpace(options.FilePath) || !options.FilePath.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{OllamaToolLogOptions.Section}:FilePath must name a .log file.");
        path = Path.GetFullPath(options.FilePath, environment.ContentRootPath);
        LogEnabled(logger, path);
    }

    internal void Enqueue(object entry)
    {
        // Never block inference on a slow volume, a full queue or a warning sink.
        if (!entries.Writer.TryWrite(entry)) Interlocked.Increment(ref dropped);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var entry in entries.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await AppendAsync(entry, stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(logger, exception.GetType().Name);
            }
            var count = Interlocked.Exchange(ref dropped, 0);
            if (count > 0) LogDropped(logger, count);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        entries.Writer.TryComplete();
        // Drain accepted entries within the host's shutdown budget before cancelling the reader.
        if (ExecuteTask is { } worker)
            await Task.WhenAny(worker, Task.Delay(Timeout.Infinite, cancellationToken));
        await base.StopAsync(cancellationToken);
    }

    private async Task AppendAsync(object entry, CancellationToken cancellationToken)
    {
        var line = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(line))
            JsonSerializer.Serialize(json, entry, JsonSerializerOptions.Web);
        line.Write("\n"u8);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var file = new FileInfo(path);
        if (file.Exists && file.Length + line.WrittenCount > FileLimit)
            File.Move(path, Path.ChangeExtension(path, "previous.log"), overwrite: true);
        var options = new FileStreamOptions
        {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var stream = new FileStream(path, options);
        await stream.WriteAsync(line.WrittenMemory, cancellationToken);
    }

    [LoggerMessage(1, LogLevel.Information, "Local Ollama tool diagnostics enabled at {Path}")]
    private static partial void LogEnabled(ILogger logger, string path);

    [LoggerMessage(2, LogLevel.Warning, "Could not write local Ollama tool diagnostics ({ErrorType})")]
    private static partial void LogFailed(ILogger logger, string errorType);

    [LoggerMessage(3, LogLevel.Warning, "Dropped {Count} Ollama tool diagnostics because the queue was full")]
    private static partial void LogDropped(ILogger logger, int count);
}
