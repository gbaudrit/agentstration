using System.Net;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Extensions.Ollama;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Agentstration.ModelProviders.Tests;

[TestClass]
public sealed class ToolDiagnosticsTests
{
    private readonly string directory = Directory.CreateTempSubdirectory("ollama-tools-").FullName;
    private string Log => Path.Combine(directory, "trace.log");

    [TestCleanup]
    public void Cleanup() => Directory.Delete(directory, recursive: true);

    [TestMethod]
    public async Task DisabledByDefaultEvenWithDetailOptions()
    {
        await using var extension = new Factory(Log, enabled: false, prompt: true, schemas: true, messages: true, arguments: true);
        _ = await extension.Provider.ChatAsync(Request("news"), default);
        Assert.IsFalse(File.Exists(Log));
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(true, true, true)]
    [DataRow(false, true, true)]
    [DataRow(false, false, true)]
    [DataRow(true, true, false)]
    public async Task ComparesNativeAndMappedCallsWithoutLoggingPayloads(bool streaming, bool prompt, bool schemas)
    {
        var output = await RunAsync("news", streaming, prompt, schemas);
        var call = output.Single(c => c.ToolCall is not null).ToolCall!;
        Assert.AreEqual("news", call.Name);
        Assert.AreEqual("private-input", call.Arguments.GetProperty("q").GetString());
        var line = (await File.ReadAllLinesAsync(Log)).Single();
        foreach (var secret in new[] { "private-input", "private-user", "private-result", "private-answer", "private-thinking" })
            Assert.IsFalse(line.Contains(secret, StringComparison.Ordinal));
        var entry = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.IsFalse(entry.GetProperty("incomplete").GetBoolean());
        Assert.AreEqual("completed", entry.GetProperty("status").GetString());
        var native = entry.GetProperty("nativeRequest");
        Assert.AreEqual(streaming, native.GetProperty("stream").GetBoolean());
        Assert.AreEqual(0.2f, native.GetProperty("temperature").GetSingle());
        Assert.AreEqual(512, native.GetProperty("num_predict").GetInt32());
        Assert.AreEqual(JsonValueKind.Null, native.GetProperty("num_ctx").ValueKind);
        Assert.IsFalse(native.GetProperty("think").GetBoolean());
        Assert.AreEqual("news", native.GetProperty("tools")[0].GetProperty("name").GetString());
        Assert.AreEqual(prompt, line.Contains("private-system", StringComparison.Ordinal));
        Assert.AreEqual(schemas, line.Contains("private-description", StringComparison.Ordinal));
        Assert.AreEqual(schemas, line.Contains("private-schema", StringComparison.Ordinal));
        Assert.AreEqual("previous-id", entry.GetProperty("aepRequest").GetProperty("toolResultIds")[0].GetString());
        foreach (var stage in new[] { "nativeResponse", "ollamaSharp", "aepResponse" })
            Assert.AreEqual(1, entry.GetProperty(stage).GetProperty("toolCalls").GetInt32());
        Assert.AreEqual("stop", entry.GetProperty("nativeResponse").GetProperty("doneReason").GetString());
        Assert.IsTrue(entry.GetProperty("nativeResponse").GetProperty("hasThinking").GetBoolean());
        Assert.AreEqual(call.Id, entry.GetProperty("aepResponse").GetProperty("callIds")[0].GetString());
    }

    [TestMethod]
    public async Task CorrelatesRepeatedNativeCallsAndResultsWithoutLoggingTheirContent()
    {
        var request = Request("news");
        var messages = request.Messages.Take(2).ToList();
        var arguments = new[]
        {
            """{"q":"private-input","limit":1}""",
            """{"limit":1,"q":"private-input"}""",
            """{"q":"private-input","limit":2}"""
        };
        for (var index = 0; index < arguments.Length; index++)
        {
            var id = $"query-{index}";
            messages.Add(new(AepRole.Assistant, [new AepContent { Kind = AepContentKind.ToolCall,
                ToolCall = new(id, "news", JsonSerializer.Deserialize<JsonElement>(arguments[index])) }]));
            messages.Add(new(AepRole.Tool, [new AepContent { Kind = AepContentKind.ToolResult,
                ToolResult = new(id, JsonSerializer.SerializeToElement(index < 2 ? "private-result" : "private-other-result")) }]));
        }
        await using (var extension = new Factory(Log))
            _ = await extension.Provider.ChatAsync(request with { Messages = messages }, default);

        var line = await File.ReadAllTextAsync(Log);
        foreach (var secret in new[] { "private-input", "private-result", "private-other-result" })
            Assert.IsFalse(line.Contains(secret, StringComparison.Ordinal));
        var native = JsonSerializer.Deserialize<JsonElement>(line).GetProperty("nativeRequest");
        var calls = native.GetProperty("toolCalls").EnumerateArray().ToArray();
        var results = native.GetProperty("toolResults").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(new[] { 1, 1, 2 }, calls.Select(call => call.GetProperty("argumentSet").GetInt32()).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 1, 2 }, results.Select(result => result.GetProperty("resultSet").GetInt32()).ToArray());
        for (var index = 0; index < arguments.Length; index++)
        {
            Assert.AreEqual($"query-{index}", calls[index].GetProperty("callId").GetString());
            Assert.AreEqual($"query-{index}", results[index].GetProperty("callId").GetString());
            Assert.AreEqual("news", calls[index].GetProperty("name").GetString());
            Assert.AreEqual("news", results[index].GetProperty("name").GetString());
            Assert.AreEqual(2 + 2 * index, calls[index].GetProperty("messageIndex").GetInt32());
            Assert.AreEqual(3 + 2 * index, results[index].GetProperty("messageIndex").GetInt32());
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UndeclaredNamesAreRedactedOnlyInDiagnostics(bool streaming)
    {
        var output = await RunAsync("unknown", streaming, prompt: true, schemas: true);
        Assert.AreEqual("private-generated-name", output.Single(c => c.ToolCall is not null).ToolCall!.Name);
        var line = (await File.ReadAllLinesAsync(Log)).Single();
        Assert.IsFalse(line.Contains("private-generated-name", StringComparison.Ordinal));
        var entry = JsonSerializer.Deserialize<JsonElement>(line);
        foreach (var stage in new[] { "nativeResponse", "ollamaSharp" })
        {
            Assert.AreEqual(1, entry.GetProperty(stage).GetProperty("toolCalls").GetInt32());
            Assert.AreEqual("<unknown>", entry.GetProperty(stage).GetProperty("names")[0].GetString());
        }
    }

    [TestMethod]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    [DataRow(true, true, true)]
    public async Task OptInCapturesNativeMessagesAndToolArgumentsIndependently(bool streaming, bool messages, bool arguments)
    {
        var request = Request("news");
        var history = request.Messages.ToArray();
        history[2] = new(AepRole.Assistant,
        [
            AepContent.FromText("private-previous-answer"),
            AepContent.FromReasoning("private-previous-thinking", null),
            new AepContent { Kind = AepContentKind.ToolCall,
                ToolCall = new("previous-id", "news", JsonSerializer.SerializeToElement(new { q = "private-previous-argument" })) }
        ]);
        request = request with
        {
            Messages = history,
            Options = request.Options! with { ResponseFormat = JsonSerializer.SerializeToElement(new { type = "json_object" }) }
        };
        await using (var extension = new Factory(Log, messages: messages, arguments: arguments))
        {
            if (streaming)
            {
                await foreach (var _ in extension.Provider.ChatStreamingAsync(request, default)) { }
            }
            else _ = await extension.Provider.ChatAsync(request, default);
        }

        var line = await File.ReadAllTextAsync(Log);
        Assert.IsFalse(line.Contains("private-previous-thinking", StringComparison.Ordinal));
        Assert.IsFalse(line.Contains("private-thinking", StringComparison.Ordinal));
        foreach (var value in new[] { "private-user", "private-system", "private-result", "private-previous-answer" })
            Assert.AreEqual(messages, line.Contains(value, StringComparison.Ordinal));
        foreach (var value in new[] { "private-previous-argument", "private-input" })
            Assert.AreEqual(arguments, line.Contains(value, StringComparison.Ordinal));
        var entry = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.IsFalse(entry.GetProperty("incomplete").GetBoolean());
        var native = entry.GetProperty("nativeRequest");
        if (messages)
        {
            Assert.AreEqual("private-user", native.GetProperty("messages")[1].GetProperty("content").GetString());
            Assert.AreEqual("previous-id", native.GetProperty("messages")[3].GetProperty("tool_call_id").GetString());
            Assert.AreEqual("json", native.GetProperty("format").GetString());
            Assert.AreEqual(0.2f, native.GetProperty("options").GetProperty("temperature").GetSingle());
        }
        if (arguments)
        {
            var call = native.GetProperty("toolCalls")[0];
            Assert.AreEqual("previous-id", call.GetProperty("callId").GetString());
            Assert.AreEqual("private-previous-argument", call.GetProperty("arguments").GetProperty("q").GetString());
            var reply = entry.GetProperty("nativeResponse").GetProperty("toolCallDetails")[0];
            Assert.AreEqual("news", reply.GetProperty("name").GetString());
            Assert.AreEqual("private-input", reply.GetProperty("arguments").GetProperty("q").GetString());
        }
    }

    private async Task<List<AepContent>> RunAsync(string name, bool streaming, bool prompt = false, bool schemas = false)
    {
        // Host shutdown drains queued entries before tests inspect the log.
        await using var extension = new Factory(Log, prompt: prompt, schemas: schemas);
        var request = Request(name);
        var output = new List<AepContent>();
        if (streaming)
        {
            await foreach (var update in extension.Provider.ChatStreamingAsync(request, default))
                output.AddRange(update.Contents);
        }
        else
        {
            var response = await extension.Provider.ChatAsync(request, default);
            output.AddRange(response.Messages.Single().Contents);
        }
        return output;
    }

    [TestMethod]
    public async Task SplitTextTagDoesNotCountAsACall()
    {
        var output = await RunAsync("text", streaming: true);
        Assert.IsFalse(output.Any(c => c.ToolCall is not null));
        var entry = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(Log));
        Assert.IsTrue(entry.GetProperty("nativeResponse").GetProperty("textToolTag").GetBoolean());
        Assert.AreEqual(0, entry.GetProperty("nativeResponse").GetProperty("toolCalls").GetInt32());
        Assert.AreEqual(0, entry.GetProperty("aepResponse").GetProperty("toolCalls").GetInt32());
    }

    [TestMethod]
    public async Task ConcurrentCallsKeepTheirOwnToolAndOneCompleteLinePerInference()
    {
        await using (var extension = new Factory(Log))
        {
            var provider = extension.Provider;
            await Task.WhenAll(Enumerable.Range(0, 8).Select(i => provider.ChatAsync(Request($"tool{i}"), default)));
        }
        Assert.AreEqual((byte)'\n', (await File.ReadAllBytesAsync(Log))[^1]);
        var lines = await File.ReadAllLinesAsync(Log);
        Assert.HasCount(8, lines);
        var ids = new HashSet<Guid>();
        foreach (var line in lines)
        {
            var entry = JsonSerializer.Deserialize<JsonElement>(line);
            Assert.IsTrue(ids.Add(entry.GetProperty("inferenceId").GetGuid()));
            var expected = entry.GetProperty("aepRequest").GetProperty("tools")[0].GetString();
            Assert.AreEqual(expected, entry.GetProperty("nativeRequest").GetProperty("tools")[0].GetProperty("name").GetString());
            Assert.AreEqual(expected, entry.GetProperty("nativeResponse").GetProperty("names")[0].GetString());
        }
    }

    [TestMethod]
    public async Task FileFailureDoesNotChangeInference()
    {
        Directory.CreateDirectory(Log);
        await using var extension = new Factory(Log);
        var response = await extension.Provider.ChatAsync(Request("news"), default);
        Assert.IsTrue(response.Messages.Single().Contents.Any(c => c.ToolCall?.Name == "news"));
    }

    [TestMethod]
    public async Task MalformedArgumentsExposeNativeCallWithoutRepeatingItsContent()
    {
        await Assert.ThrowsAsync<AepServerException>(() => RunAsync("invalid", streaming: false));
        var line = await File.ReadAllTextAsync(Log);
        Assert.IsFalse(line.Contains("private-input", StringComparison.Ordinal));
        var entry = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.AreEqual("request_failed", entry.GetProperty("status").GetString());
        Assert.AreEqual(1, entry.GetProperty("nativeResponse").GetProperty("toolCalls").GetInt32());
        Assert.AreEqual(0, entry.GetProperty("ollamaSharp").GetProperty("toolCalls").GetInt32());
    }

    [TestMethod]
    public async Task RotatesBeforeAppendingAndKeepsOnePreviousLog()
    {
        await using (var stream = File.Create(Log)) stream.SetLength(10 * 1024 * 1024);
        _ = await RunAsync("news", streaming: false);
        Assert.IsTrue(File.Exists(Path.ChangeExtension(Log, "previous.log")));
        Assert.HasCount(1, await File.ReadAllLinesAsync(Log));
    }

    [TestMethod]
    public async Task DiagnosticsDoNotBufferTheStreamOrMaskTimeouts()
    {
        var error = await ReadUntilTimeoutAsync();
        Assert.AreEqual("provider_timeout", error.Code);
        var entry = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(Log));
        Assert.AreEqual(error.Code, entry.GetProperty("status").GetString());
        Assert.IsTrue(entry.GetProperty("incomplete").GetBoolean());
    }

    private async Task<AepServerException> ReadUntilTimeoutAsync()
    {
        await using var fixture = new OllamaFactory("00:00:04", TimeSpan.FromSeconds(30), delayBody: true);
        await using var extension = fixture.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ollama:ToolDiagnostics:Enabled", "true");
            builder.UseSetting("Ollama:ToolDiagnostics:FilePath", Log);
        });
        var provider = extension.Services.GetRequiredService<IEnumerable<IAepModelProvider>>().Single();
        await using var updates = provider.ChatStreamingAsync(Request("news"), default).GetAsyncEnumerator();
        Assert.IsTrue(await updates.MoveNextAsync());
        Assert.IsTrue(updates.Current.Contents.Any(c => c.Text == "partial"));
        return await Assert.ThrowsAsync<AepServerException>(() => updates.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [TestMethod]
    public async Task BlockedWriterAndFullQueueDoNotDelayInference()
    {
        Directory.CreateDirectory(Log);
        using var sink = new BlockedWarningSink();
        await using var factory = new Factory(Log);
        await using var extension = factory.WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(sink)));
        var provider = extension.Services.GetRequiredService<IEnumerable<IAepModelProvider>>().Single();
        try
        {
            var first = provider.ChatAsync(Request("news"), default);
            await sink.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var requests = Enumerable.Range(0, 20).Select(_ => provider.ChatAsync(Request("news"), default));
            var responses = await Task.WhenAll(requests.Prepend(first)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(responses.All(r => r.Messages.Single().Contents.Any(c => c.ToolCall?.Name == "news")));
        }
        finally
        {
            sink.Release.Set();
        }
        await sink.Dropped.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class BlockedWarningSink : ILoggerProvider, ILogger
    {
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Dropped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public ILogger CreateLogger(string categoryName) => categoryName.EndsWith(".OllamaToolLog", StringComparison.Ordinal)
            ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 3) Dropped.TrySetResult();
            if (eventId.Id != 2 || !Blocked.TrySetResult()) return;
            Release.Wait(TimeSpan.FromSeconds(20));
        }

        public void Dispose() => Release.Dispose();
    }

    private static AepChatRequest Request(string name) => new("fixture",
        [
            new(AepRole.System, [AepContent.FromText("private-system")]),
            new(AepRole.User, [AepContent.FromText("private-user")]),
            new(AepRole.Assistant, [new AepContent { Kind = AepContentKind.ToolCall,
                ToolCall = new("previous-id", name, JsonSerializer.SerializeToElement(new { })) }]),
            new(AepRole.Tool, [new AepContent { Kind = AepContentKind.ToolResult,
                ToolResult = new("previous-id", JsonSerializer.SerializeToElement("private-result")) }])
        ],
        new AepModelOptions
        {
            Temperature = 0.2f,
            MaxOutputTokens = 512,
            AdditionalOptions = new Dictionary<string, JsonElement> { ["reasoning_enabled"] = JsonSerializer.SerializeToElement(false) }
        },
        [new(name, "private-description", JsonSerializer.Deserialize<JsonElement>(
            """{"type":"object","properties":{"q":{"type":"string","description":"private-schema"}}}"""))]);

    private sealed class Factory(string path, bool enabled = true, bool prompt = false, bool schemas = false,
        bool messages = false, bool arguments = false)
        : WebApplicationFactory<OllamaAepModelProvider>
    {
        internal IAepModelProvider Provider => Services.GetRequiredService<IEnumerable<IAepModelProvider>>().Single();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            if (enabled) builder.UseSetting("Ollama:ToolDiagnostics:Enabled", "true");
            builder.UseSetting("Ollama:ToolDiagnostics:FilePath", path);
            if (prompt) builder.UseSetting("Ollama:ToolDiagnostics:IncludeSystemPrompt", "true");
            if (schemas) builder.UseSetting("Ollama:ToolDiagnostics:IncludeToolSchemas", "true");
            if (messages) builder.UseSetting("Ollama:ToolDiagnostics:IncludeMessages", "true");
            if (arguments) builder.UseSetting("Ollama:ToolDiagnostics:IncludeToolArguments", "true");
            builder.ConfigureServices(services => services.AddHttpClient(OllamaInferenceOptions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new Handler()));
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken));
            var name = body.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString();
            await Task.Yield();
            if (name == "unknown") name = "private-generated-name";
            object arguments = name == "invalid" ? "private-input" : new { q = "private-input" };
            var stream = body.GetProperty("stream").GetBoolean();
            const string stop = """{"model":"fixture","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}""";
            var payload = name == "text"
                ? """
                  {"model":"fixture","message":{"role":"assistant","content":"<tool_"},"done":false}
                  {"model":"fixture","message":{"role":"assistant","content":"call>"},"done":false}
                  """ + "\n" + stop
                : JsonSerializer.Serialize(new
                {
                    model = "fixture",
                    message = new
                    {
                        role = "assistant",
                        thinking = "private-thinking",
                        content = "private-answer",
                        tool_calls = new[] { new { function = new { name, arguments } } }
                    },
                    done = !stream,
                    done_reason = stream ? null : "stop"
                }) + (stream ? "\n" + stop : "");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/x-ndjson")
            };
        }
    }
}
