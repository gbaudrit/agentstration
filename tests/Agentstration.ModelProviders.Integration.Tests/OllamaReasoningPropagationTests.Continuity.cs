using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Aep.Client;
using Agentstration.Models;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OllamaSharp;

namespace Agentstration.ModelProviders.Tests;

public sealed partial class OllamaReasoningPropagationTests
{
    private const string Lookup = "lookup_record";
    private const string UserInput = "Return the synthetic record values as JSON.";

    private static readonly JsonElement LookupSchema = JsonSerializer.Deserialize<JsonElement>(
        """{"type":"object","properties":{"key":{"type":"integer"}},"required":["key"]}""");

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OllamaStreamingToolTurnRequiresContinuationBeforeCompletion(bool includeContinuation)
    {
        const string call = """
            {"model":"qwen3.5:4b","message":{"role":"assistant","content":"","tool_calls":[{"id":"lookup-1","function":{"index":0,"name":"lookup_record","arguments":{"key":1}}}]},"done":false}
            """;
        const string continuation = """
            {"model":"qwen3.5:4b","message":{"role":"assistant","content":"","thinking":"synthetic continuation"},"done":false}
            """;
        const string stop = """
            {"model":"qwen3.5:4b","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}
            """;
        var frames = includeContinuation ? new[] { call, continuation, stop } : [call, stop];
        using var capture = new NativeRequestHandler(reply: string.Join("\n", frames) + "\n");
        await using var extension = new OllamaExtensionFactory(capture);
        var provider = extension.Services.GetRequiredService<IEnumerable<IAepModelProvider>>().Single();
        var request = new AepChatRequest("qwen3.5:4b", [new(AepRole.User, [AepContent.FromText(UserInput)])],
            new AepModelOptions { AdditionalOptions = new Dictionary<string, JsonElement> { ["reasoning_enabled"] = JsonSerializer.SerializeToElement(true) } },
            [new(Lookup, "Read a synthetic record.", LookupSchema)]);
        var updates = new List<AepChatUpdate>();
        async Task ReadUpdatesAsync()
        {
            await foreach (var update in provider.ChatStreamingAsync(request, TestContext.CancellationToken))
                updates.Add(update);
        }

        if (includeContinuation)
        {
            await ReadUpdatesAsync();
            Assert.HasCount(1, updates.SelectMany(update => update.Contents).Where(content => content.Kind == AepContentKind.ToolCall));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<AepServerException>(ReadUpdatesAsync);
            Assert.AreEqual(AepProtocol.ModelContinuationMissing, failure.Code);
        }
        Assert.AreEqual(includeContinuation, updates.Any(update => update.FinishReason is not null));
        Assert.IsTrue(capture.LastRequest.GetProperty("think").GetBoolean());
    }

    [TestMethod]
    [DataRow("none", false, ReasoningMode.Disabled)]
    [DataRow("single", false, ReasoningMode.Enabled)]
    [DataRow("sequential", false, ReasoningMode.Automatic)]
    [DataRow("sequential", true, ReasoningMode.Enabled)]
    [DataRow("parallel", true, ReasoningMode.Disabled)]
    [DataRow("repair", false, ReasoningMode.Enabled)]
    public async Task ContinuityOnNativeWire(string scenario, bool streaming, ReasoningMode reasoning)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 17, 14, 33, 19, TimeSpan.Zero));
        using var capture = new NativeRequestHandler(script: round => FixtureReply(scenario, round, reasoning, streaming));
        await using var extension = new OllamaExtensionFactory(capture);
        using var http = extension.CreateClient();
        using var gateway = CreateGateway(CreateResolver(http, new ModelReasoningOptions { Mode = reasoning }), clock);
        var dynamicReference = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_3075_DYNAMIC_REFERENCE") == "1";
        var request = WorkerRequest() with
        {
            ReferenceTimeUtc = dynamicReference ? null : clock.GetUtcNow(),
            Messages = [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText(UserInput)])],
            Tools = scenario == "none" ? [] : [new(Lookup, "Read a synthetic record.", LookupSchema)]
        };
        var history = request.Messages.ToList();
        var effects = new List<int>();
        var issued = new HashSet<string>(StringComparer.Ordinal);
        var counts = new List<object>();
        var repairing = false;
        string? text = null;
        for (var round = 0; round < 4; round++)
        {
            var next = request with { Messages = history.ToArray(), Tools = repairing ? [] : request.Tools };
            var contents = new List<RuntimeGovernedModelContent>();
            if (streaming)
            {
                await foreach (var update in gateway.StreamModelAsync(next, TestContext.CancellationToken))
                {
                    contents.AddRange(update.Contents);
                    if (update.InputTokens is not null)
                    {
                        CheckFixtureMetrics(round, update.InferenceMetrics);
                        counts.Add(new { round, update.InputTokens, update.OutputTokens, update.TotalTokens, update.InferenceMetrics });
                    }
                }
            }
            else
            {
                var response = await gateway.InvokeModelAsync(next, TestContext.CancellationToken);
                contents.AddRange(response.Contents);
                CheckFixtureMetrics(round, response.InferenceMetrics);
                counts.Add(new { round, response.InputTokens, response.OutputTokens, response.TotalTokens, response.InferenceMetrics });
            }
            history.Add(new(RuntimeMessageRole.Assistant, contents));
            var calls = contents.OfType<RuntimeGovernedModelToolCall>().ToArray();
            foreach (var call in calls)
            {
                Assert.AreEqual(Lookup, call.Name);
                Assert.IsTrue(issued.Add(call.CallId));
                if (reasoning == ReasoningMode.Disabled)
                    Assert.IsFalse(contents.OfType<RuntimeGovernedModelReasoning>().Any());
                else
                    Assert.AreEqual("synthetic continuation",
                        string.Concat(contents.OfType<RuntimeGovernedModelReasoning>().Select(item => item.Text)));
                var key = call.Arguments.GetProperty("key").GetInt32();
                effects.Add(key);
                history.Add(new(RuntimeMessageRole.Tool,
                    [new RuntimeGovernedModelToolResult(call.CallId, JsonSerializer.SerializeToElement(new { key, value = key * 10 }))]));
            }

            clock.Advance(TimeSpan.FromSeconds(1));
            if (calls.Length != 0) continue;
            text = string.Concat(contents.OfType<RuntimeGovernedModelText>().Select(content => content.Text));
            if (scenario == "repair" && !repairing)
            {
                Assert.AreEqual("invalid", text);
                history.Add(new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("Repair the output as a JSON object.")]));
                repairing = true;
                continue;
            }
            break;
        }

        Assert.AreEqual("""{"ok":true}""", text);
        var expectedEffects = scenario switch
        {
            "none" => [],
            "single" or "repair" => new[] { 1 },
            _ => new[] { 1, 2 }
        };
        CollectionAssert.AreEqual(expectedEffects, effects);
        Assert.AreEqual(scenario is "sequential" or "repair" ? 3 : scenario == "none" ? 1 : 2, capture.RequestCount);
        var firstMessages = capture.Requests[0].GetProperty("messages");
        foreach (var native in capture.Requests)
        {
            var messages = native.GetProperty("messages");
            Assert.AreEqual(1, messages.EnumerateArray().Count(message => Role(message) == "system"));
            Assert.AreEqual("system", Role(messages[0]));
            Assert.AreEqual(!dynamicReference || JsonElement.DeepEquals(native, capture.Requests[0]),
                JsonElement.DeepEquals(firstMessages[0], messages[0]));
            Assert.AreEqual("user", Role(messages[1]));
            Assert.AreEqual(UserInput, messages[1].GetProperty("content").GetString());
            var callsById = messages.EnumerateArray().Where(message => Role(message) == "assistant")
                .Where(message => message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                .SelectMany(message => message.GetProperty("tool_calls").EnumerateArray())
                .ToDictionary(call => call.GetProperty("id").GetString()!);
            foreach (var result in messages.EnumerateArray().Where(message => Role(message) == "tool"))
            {
                Assert.AreEqual(Lookup, result.GetProperty("tool_name").GetString());
                var call = callsById[result.GetProperty("tool_call_id").GetString()!];
                var key = call.GetProperty("function").GetProperty("arguments").GetProperty("key").GetInt32();
                using var body = JsonDocument.Parse(result.GetProperty("content").GetString()!);
                Assert.AreEqual(key, body.RootElement.GetProperty("key").GetInt32());
                Assert.AreEqual(key * 10, body.RootElement.GetProperty("value").GetInt32());
            }
            Assert.AreEqual(1, messages.EnumerateArray().Count(message =>
                Role(message) == "user" && message.GetProperty("content").GetString() == UserInput));
        }
        var rounds = capture.Requests.Select((native, index) => DescribeRequest(native, firstMessages[0], index));
        TestContext.WriteLine(JsonSerializer.Serialize(new { scenario, streaming, reasoning, effects, rounds, counts }));
    }

    [TestMethod]
    public async Task ContinuityInOllamaSharpWithoutAgentstrationMappings()
    {
        using var capture = new NativeRequestHandler(script: round => FixtureReply("parallel", round, ReasoningMode.Enabled, false));
        using var http = new HttpClient(capture) { BaseAddress = new Uri("http://ollama.test") };
        using IChatClient client = new OllamaApiClient(http);
        var history = new List<ChatMessage> { new(ChatRole.System, "Synthetic fixture."), new(ChatRole.User, UserInput) };
        var options = new ChatOptions { ModelId = "qwen3.5:4b", Tools = [AIFunctionFactory.CreateDeclaration(Lookup, null, LookupSchema)] };
        var response = await client.GetResponseAsync(history, options, TestContext.CancellationToken);
        history.AddRange(response.Messages);
        var calls = response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().ToArray();
        Assert.HasCount(2, calls);
        foreach (var call in calls)
            history.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId, new { value = 10 })]));
        await client.GetResponseAsync(history, options, TestContext.CancellationToken);

        var firstSystem = capture.Requests[0].GetProperty("messages")[0];
        var rounds = capture.Requests.Select((native, index) => DescribeRequest(native, firstSystem, index));
        var sdkIdsMatch = calls.Select((call, index) => call.CallId == $"fixture-{index + 1}").ToArray();
        var sdkReasoning = response.Messages.SelectMany(message => message.Contents).OfType<TextReasoningContent>().Count();
        TestContext.WriteLine(JsonSerializer.Serialize(new
        {
            scenario = "sdk",
            sdkIdsMatch,
            sdkReasoning,
            cachedInputTokens = response.Usage?.CachedInputTokenCount,
            rounds
        }));
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("duplicate")]
    public async Task ContinuityRejectsUncorrelatedToolResults(string identity)
    {
        using var capture = new NativeRequestHandler();
        await using var extension = new OllamaExtensionFactory(capture);
        using var http = extension.CreateClient();
        var provider = new AepClient(http).CreateModelProvider("ollama");
        var call = new AepContent
        {
            Kind = AepContentKind.ToolCall,
            ToolCall = new("fixture-1", Lookup, JsonSerializer.SerializeToElement(new { key = 1 }))
        };
        var result = new AepContent
        {
            Kind = AepContentKind.ToolResult,
            ToolResult = new(identity == "missing" ? "mismatch" : "fixture-1", JsonSerializer.SerializeToElement(new { value = 10 }))
        };
        var request = new AepChatRequest("qwen3.5:4b",
        [
            new(AepRole.User, [AepContent.FromText(UserInput)]),
            new(AepRole.Assistant, identity == "duplicate" ? [call, call] : [call]),
            new(AepRole.Tool, [result])
        ]);

        var rejected = await Assert.ThrowsExactlyAsync<AepProtocolException>(
            () => provider.ChatAsync(request, TestContext.CancellationToken));
        Assert.AreEqual("tool_correlation_invalid", rejected.Code);
        Assert.AreEqual(0, capture.RequestCount);
    }

    [TestMethod]
    public async Task ContinuityKeepsReferenceWhilePreparedContextChanges()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 17, 14, 33, 19, TimeSpan.Zero));
        using var capture = new NativeRequestHandler();
        await using var extension = new OllamaExtensionFactory(capture);
        using var http = extension.CreateClient();
        using var gateway = CreateGateway(CreateResolver(http, new ModelReasoningOptions { Mode = ReasoningMode.Disabled }), clock);
        var request = WorkerRequest() with
        {
            ReferenceTimeUtc = clock.GetUtcNow(),
            PreparedContext = ["synthetic context revision 1"]
        };
        await gateway.InvokeModelAsync(request, TestContext.CancellationToken);
        clock.Advance(TimeSpan.FromMinutes(1));
        await gateway.InvokeModelAsync(request with { PreparedContext = ["synthetic context revision 2"] },
            TestContext.CancellationToken);
        var earlier = capture.Requests[0].GetProperty("messages");
        var later = capture.Requests[1].GetProperty("messages");
        Assert.IsTrue(JsonElement.DeepEquals(earlier[0], later[0]));
        Assert.AreEqual("synthetic context revision 1", earlier[1].GetProperty("content").GetString());
        Assert.AreEqual("synthetic context revision 2", later[1].GetProperty("content").GetString());
        Assert.IsTrue(JsonElement.DeepEquals(earlier[2], later[2]));
    }

    private static void CheckFixtureMetrics(int round, RuntimeInferenceMetrics? metrics)
    {
        Assert.IsNotNull(metrics);
        Assert.AreEqual(round == 0 ? 0L : 24L, metrics.CachedInputTokens);
        Assert.AreEqual(round == 0 ? 32L : 32 + 16L * round - 24, metrics.EvaluatedInputTokens);
        Assert.AreEqual(1200000L, metrics.InputEvaluationNanoseconds);
        Assert.AreEqual(2500000L, metrics.GenerationNanoseconds);
        Assert.AreEqual(3500000L, metrics.ModelLoadNanoseconds);
        Assert.AreEqual(7800000L, metrics.TotalNanoseconds);
        Assert.IsTrue(metrics.FirstUsefulContentNanoseconds >= 0);
    }

    private static object DescribeRequest(JsonElement native, JsonElement firstSystem, int round) => new
    {
        round,
        nativeStream = native.TryGetProperty("stream", out var stream) ? stream : (JsonElement?)null,
        think = native.TryGetProperty("think", out var think) ? think : (JsonElement?)null,
        options = native.TryGetProperty("options", out var options) ? options : (JsonElement?)null,
        tools = native.TryGetProperty("tools", out var tools) ? tools : (JsonElement?)null,
        format = native.TryGetProperty("format", out var format) ? format : (JsonElement?)null,
        messages = native.GetProperty("messages").EnumerateArray().Select(message => new
        {
            role = Role(message),
            sameInitialSystem = Role(message) == "system" ? JsonElement.DeepEquals(firstSystem, message) : (bool?)null,
            initialUser = Role(message) == "user" && message.GetProperty("content").GetString() == UserInput,
            thinking = message.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.String,
            calls = message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array
                ? calls.EnumerateArray().Select(call => new
                {
                    id = FixtureId(call, "id"),
                    name = call.GetProperty("function").GetProperty("name").GetString(),
                    arguments = call.GetProperty("function").GetProperty("arguments")
                }).ToArray() : null,
            toolName = message.TryGetProperty("tool_name", out var name) ? name.GetString() : null,
            toolCallId = FixtureId(message, "tool_call_id"),
            result = Role(message) == "tool" ? DescribeToolResult(message.GetProperty("content").GetString()) : null
        })
    };

    private static string? Role(JsonElement message) => message.GetProperty("role").GetString();

    private static string? FixtureId(JsonElement value, string property) =>
        value.TryGetProperty(property, out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString() is "fixture-1" or "fixture-2" ? id.GetString() : "<generated>"
            : null;

    private static object DescribeToolResult(string? content)
    {
        if (content is null) return new { shape = "missing" };
        using var result = JsonDocument.Parse(content);
        if (result.RootElement.ValueKind != JsonValueKind.Object)
            return new { shape = result.RootElement.ValueKind.ToString() };
        return new
        {
            shape = result.RootElement.EnumerateObject().Select(property => property.Name).ToArray(),
            callId = FixtureId(result.RootElement, "callId") ?? FixtureId(result.RootElement, "CallId"),
            key = result.RootElement.TryGetProperty("key", out var key) ? key.GetInt32() : (int?)null,
            value = result.RootElement.TryGetProperty("value", out var value) ? value.GetInt32() : (int?)null
        };
    }

    private static string FixtureReply(string scenario, int round, ReasoningMode mode, bool streaming)
    {
        var keys = (scenario, round) switch
        {
            ("parallel", 0) => [1, 2],
            ("single" or "sequential" or "repair", 0) => [1],
            ("sequential", 1) => new[] { 2 },
            _ => []
        };
        var toolCalls = keys.Length == 0 ? null : keys.Select((key, index) => new
        {
            id = $"fixture-{key}",
            function = new { index, name = Lookup, arguments = new { key } }
        }).ToArray();
        var thinking = keys.Length != 0 && mode != ReasoningMode.Disabled ? "synthetic continuation" : null;
        var content = keys.Length > 0 ? "Checking." : scenario == "repair" && round == 1 ? "invalid" : """{"ok":true}""";
        var delta = streaming && thinking is not null ? JsonSerializer.Serialize(new
        {
            model = "qwen3.5:4b",
            message = new { role = "assistant", content = "", thinking = thinking[..9] },
            done = false
        }) + "\n" : "";
        var response = JsonSerializer.Serialize(new
        {
            model = "qwen3.5:4b",
            message = new { role = "assistant", content, thinking = delta.Length > 0 ? thinking![9..] : thinking, tool_calls = toolCalls },
            done = true,
            done_reason = "stop",
            prompt_eval_count = 32 + 16 * round,
            prompt_eval_cached_count = round == 0 ? 0 : 24,
            eval_count = 8,
            prompt_eval_duration = 1200000,
            eval_duration = 2500000,
            load_duration = 3500000,
            total_duration = 7800000
        });
        return delta + response + "\n";
    }
}
