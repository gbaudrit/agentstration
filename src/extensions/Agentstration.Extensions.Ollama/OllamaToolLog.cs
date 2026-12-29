using System.Text.Json;

namespace Agentstration.Extensions.Ollama;

internal sealed class OllamaToolLogOptions
{
    internal const string Section = "Ollama:ToolDiagnostics";
    public bool Enabled { get; init; }
    public string FilePath { get; init; } = "logs/ollama-tools.log";
    public bool IncludeSystemPrompt { get; init; }
    public bool IncludeToolSchemas { get; init; }
}

// The extension owns the file. No diagnostic payload is forwarded to the application logger.
internal sealed partial class OllamaToolLog : IDisposable
{
    private const int FileLimit = 10 * 1024 * 1024;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string path;
    private readonly ILogger<OllamaToolLog> logger;
    internal OllamaToolLogOptions Options { get; }
    internal AsyncLocal<OllamaToolTrace?> Current { get; } = new();

    public OllamaToolLog(OllamaToolLogOptions options, IHostEnvironment environment, ILogger<OllamaToolLog> logger)
    {
        Options = options;
        this.logger = logger;
        if (string.IsNullOrWhiteSpace(options.FilePath) || !options.FilePath.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{OllamaToolLogOptions.Section}:FilePath must name a .log file.");
        path = Path.GetFullPath(options.FilePath, environment.ContentRootPath);
        LogEnabled(logger, path);
    }

    internal async ValueTask WriteAsync(object entry)
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, JsonSerializerOptions.Web);
            // A cancelled inference still needs a diagnostic. Give the local write its own short budget.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await gate.WaitAsync(timeout.Token);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var file = new FileInfo(path);
                if (file.Exists && file.Length + bytes.Length + 1 > FileLimit)
                    File.Move(path, Path.ChangeExtension(path, "previous.log"), overwrite: true);
                var options = new FileStreamOptions
                {
                    Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read, Options = FileOptions.Asynchronous
                };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using var stream = new FileStream(path, options);
                await stream.WriteAsync(bytes, timeout.Token);
                await stream.WriteAsync("\n"u8.ToArray(), timeout.Token);
            }
            finally { gate.Release(); }
        }
        catch (Exception exception)
        {
            LogFailed(logger, exception.GetType().Name);
        }
    }

    [LoggerMessage(1, LogLevel.Information, "Local Ollama tool diagnostics enabled at {Path}")]
    private static partial void LogEnabled(ILogger logger, string path);

    [LoggerMessage(2, LogLevel.Warning, "Could not write local Ollama tool diagnostics ({ErrorType})")]
    private static partial void LogFailed(ILogger logger, string errorType);

    public void Dispose() => gate.Dispose();
}
