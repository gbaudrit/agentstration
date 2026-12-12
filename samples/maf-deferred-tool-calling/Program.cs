using System.Text.Json;
using Microsoft.Extensions.AI;
using OllamaSharp;

namespace Agentstration.DeferredToolCalling.Poc;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("""
                start <checkpoint.json> [ollama-model] [--stream] [--mixed-batch | --deferred-pair] [--hold-after-save]
                execute <checkpoint.json> [call-id]
                record <checkpoint.json> <call-id> <error|cancelled|timed_out> <detail>
                resume <checkpoint.json>
                """);
            return 2;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        ConsoleCancelEventHandler cancel = (_, evt) =>
        {
            evt.Cancel = true;
            limit.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            return await RunAsync(args, limit.Token);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or
            InvalidOperationException or ArgumentException or OperationCanceledException or JsonException)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var file = new CheckpointFile(Path.GetFullPath(args[1]));
        using var lease = file.Lock();
        Console.WriteLine($"{args[0]} pid={Environment.ProcessId}");
        if (args[0] == "start")
        {
            if (file.Exists)
            {
                throw new InvalidOperationException("Checkpoint already exists. Choose a new path.");
            }

            var options = args.Skip(2).ToArray();
            var settings = new ModelSettings(options.SingleOrDefault(value => !value.StartsWith("--", StringComparison.Ordinal)),
                options.Contains("--stream", StringComparer.Ordinal), options.Contains("--mixed-batch", StringComparer.Ordinal),
                options.Contains("--deferred-pair", StringComparer.Ordinal));
            if (settings is { MixedBatch: true, DeferredPair: true })
            {
                throw new ArgumentException("Choose only one tool-call scenario.");
            }
            using (var client = CreateModel(settings))
            {
                var checkpoint = await new DeferredAgent(client).StartAsync(settings, cancellationToken);
                await SaveAsync(file, checkpoint, cancellationToken);
            }

            if (options.Contains("--hold-after-save", StringComparer.Ordinal))
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return 0;
        }

        var current = await file.ReadAsync(cancellationToken);
        var updated = args[0] switch
        {
            "execute" when args.Length is 2 or 3 => await ResolveAsync(current, args.ElementAtOrDefault(2), failure: null,
                cancellationToken),
            "record" when args is [_, _, _, "error" or "cancelled" or "timed_out", _]
                => await ResolveAsync(current, args[2], new ToolOutcome(args[3], args[4]), cancellationToken),
            "resume" when args.Length == 2 => await ResumeAsync(current, cancellationToken),
            _ => throw new ArgumentException("Unknown command or invalid arguments.")
        };

        if (ReferenceEquals(updated, current))
        {
            PrintStatus(current);
        }
        else
        {
            // An executor cancellation is itself a result worth persisting.
            using var commit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await SaveAsync(file, updated, commit.Token);
        }

        return 0;
    }

    private static async Task<Checkpoint> ResolveAsync(Checkpoint checkpoint, string? callId, ToolOutcome? failure,
        CancellationToken cancellationToken)
    {
        if (checkpoint.IsComplete && callId is null)
        {
            return checkpoint;
        }

        var pending = (PendingCall[])checkpoint.Pending.Clone();
        if (callId is not null && !pending.Any(call => call.Id == callId && call.Name == DeferredAgent.DeferredName))
        {
            throw new InvalidOperationException("No matching deferred call is pending.");
        }

        var changed = false;
        for (var index = 0; index < pending.Length; index++)
        {
            var call = pending[index];
            if (call.Name != DeferredAgent.DeferredName || (callId is not null && call.Id != callId))
            {
                continue;
            }

            if (call.Result is not null)
            {
                if (failure is not null && call.Result.Value.GetRawText() != CheckpointFile.ToJson(failure).GetRawText())
                {
                    throw new InvalidOperationException("A different outcome has already been recorded.");
                }

                continue;
            }

            var result = failure ?? await SimulatedTool.ExecuteAsync(call, TimeSpan.FromMilliseconds(50),
                TimeSpan.FromSeconds(10), TimeProvider.System, cancellationToken);
            pending[index] = call with { Result = CheckpointFile.ToJson(result) };
            Console.WriteLine($"tool.outcome {call.Id} {result.Status}");
            changed = true;
        }

        return changed ? checkpoint with { Pending = pending } : checkpoint;
    }

    private static async Task<Checkpoint> ResumeAsync(Checkpoint current, CancellationToken cancellationToken)
    {
        if (current.IsComplete)
        {
            return current;
        }

        using var client = CreateModel(current.Model);
        return await new DeferredAgent(client).ResumeAsync(current, cancellationToken);
    }

    private static IChatClient CreateModel(ModelSettings settings) =>
        new TraceChatClient(settings.OllamaModel is { } model
            ? new OllamaApiClient(new Uri("http://127.0.0.1:11434"), model)
            : new DemoModel(), Console.Out);

    private static async Task SaveAsync(CheckpointFile file, Checkpoint checkpoint, CancellationToken cancellationToken)
    {
        await file.WriteAsync(checkpoint, cancellationToken);
        PrintStatus(checkpoint);
    }

    private static void PrintStatus(Checkpoint checkpoint)
    {
        var status = checkpoint.IsComplete ? "complete" : "waiting";
        var batch = string.Join(", ", checkpoint.Pending.Select(call =>
            $"{call.Name}/{call.Id}={(call.Result is null ? "pending" : "ready")}"));
        Console.WriteLine($"checkpoint {status} immediate={checkpoint.ImmediateInvocations} {batch}");
        if (checkpoint.FinalText is { } text)
        {
            Console.WriteLine($"final {text}");
        }
    }
}
