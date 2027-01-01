using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MockServer.Client.Llm;
using MockServer.Client.Models;
using static Agentstration.ModelProviders.MockServerTests.MockServerFixture;
using Request = MockServer.Client.Models.HttpRequest;

namespace Agentstration.ModelProviders.MockServerTests;

public sealed partial class ProtocolTests
{
    [TestMethod]
    public async Task SingleServerIsolatesConcurrentMafToolLoops()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        await using var extension = ExtensionHosts.LocalAiHost();
        using var http = extension.CreateClient();
        using var chat = ExtensionHosts.ChatClient(http, "localai");
        var effects = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        string Echo(string value)
        {
            effects.AddOrUpdate(value, 1, (_, count) => count + 1);
            return $"observed [{value}]";
        }
        var tool = AIFunctionFactory.Create(Echo, "echo");
        var sharedAgent = new ChatClientAgent(chat, name: "shared-agent", tools: [tool]);
        var planned = 0;

        async Task<TimeSpan> WaveAsync(int size, bool differentSpeeds)
        {
            var ids = Enumerable.Range(planned, size).Select(index => $"session-{index:D4}").ToArray();
            planned += size;
            var expectations = new List<Expectation>();
            foreach (var id in ids)
            {
                var arguments = JsonSerializer.Serialize(new { value = id });
                var first = Usage(3, 2).Stream().WithToolCall(ToolUse.Of("echo").WithId($"call_{id}").WithArguments(arguments));
                var last = Usage(5, 1).Stream().WithText($"completed [{id}]");
                if (differentSpeeds)
                    last.WithStreamingPhysics(StreamingPhysics.Create().WithTimeToFirstToken(id.EndsWith('0') ? 250 : 25)
                        .WithTokensPerSecond(40).WithSeed(21));
                expectations.AddRange(LlmConversationBuilder.Conversation().WithPath(OpenAiChat).WithProvider(Provider.OPENAI).WithModel(Model)
                    .Turn().WhenLatestMessageContains($"start [{id}]").RespondingWith(first)
                    .Turn().WhenLatestMessageContains($"observed [{id}]").RespondingWith(last)
                    .Build());
            }
            await Client.UpsertAsync([.. expectations]);
            var wave = Stopwatch.StartNew();
            await Task.WhenAll(ids.Select(async (id, index) =>
            {
                var agent = index % 2 == 0 ? sharedAgent : new ChatClientAgent(chat, name: id, tools: [tool]);
                var session = await agent.CreateSessionAsync(ct);
                var result = new List<string>();
                await foreach (var update in agent.RunStreamingAsync($"start [{id}]", session, cancellationToken: ct))
                    result.Add(update.Text);
                Assert.AreEqual($"completed [{id}]", string.Concat(result));
            }));
            return wave.Elapsed;
        }

        foreach (var size in new[] { 2, 10, 100 })
        {
            var elapsed = await WaveAsync(size, differentSpeeds: size == 2);
            TestContext.WriteLine($"MAF wave {size}: {elapsed.TotalMilliseconds:F0} ms");
        }
        var repetitions = Stopwatch.StartNew();
        var times = new List<double>(100);
        for (var index = 0; index < 100; index++)
            times.Add((await WaveAsync(2, differentSpeeds: false)).TotalMilliseconds);
        times.Sort();
        TestContext.WriteLine($"MAF repeat waves {times.Count}: {repetitions.Elapsed.TotalSeconds:F2}s, median {times[49]:F1}ms, p95 {times[94]:F1}ms");

        Assert.HasCount(planned, effects);
        Assert.IsTrue(effects.All(effect => effect.Value == 1));
        await Client.VerifyAsync(Match("POST", OpenAiChat), VerificationTimes.ExactlyTimes(planned * 2));
        var requests = await BodiesAsync(OpenAiChat);
        var sessions = requests.GroupBy(request => request.GetProperty("messages").EnumerateArray()
            .First(message => message.GetProperty("role").GetString() == "user").GetProperty("content").GetString());
        Assert.AreEqual(planned, sessions.Count());
        foreach (var session in sessions)
        {
            var turns = session.ToArray();
            Assert.HasCount(2, turns);
            var first = turns[0].GetProperty("messages").EnumerateArray().ToArray();
            Assert.IsFalse(first.Any(message => message.GetProperty("role").GetString() == "tool"));
            var second = turns[1].GetProperty("messages").EnumerateArray().ToArray();
            var sentCall = second.Single(message => message.TryGetProperty("tool_calls", out _)).GetProperty("tool_calls")[0];
            var toolResult = second.Single(message => message.GetProperty("role").GetString() == "tool");
            Assert.AreEqual(sentCall.GetProperty("id").GetString(), toolResult.GetProperty("tool_call_id").GetString());
            var id = session.Key!["start [".Length..^1];
            Assert.AreEqual($"call_{id}", sentCall.GetProperty("id").GetString());
            Assert.AreEqual("echo", sentCall.GetProperty("function").GetProperty("name").GetString());
            Assert.Contains($"observed [{id}]", toolResult.GetProperty("content").GetString()!);
        }
    }

    [TestMethod]
    public async Task HeaderIsolatesIdenticalConversationsAndConsumedState()
    {
        var ct = TestContext.CancellationToken;
        const string header = "X-Poc-Session";
        var conversation = LlmConversationBuilder.Conversation().WithPath(OpenAiChat).WithProvider(Provider.OPENAI)
            .IsolateBy(IsolationSource.Header(header))
            .Turn().WhenLatestMessageContains("same input").RespondingWith(Usage().WithText("same first turn"))
            .Turn().WhenLatestMessageContains("same input").RespondingWith(Usage().WithText("last turn for a"))
            .Build();
        var lastA = conversation[1];
        lastA.HttpRequest = Request.Request().WithMethod("POST").WithPath(OpenAiChat).WithHeader(header, "a").Build();
        var lastB = Llm(OpenAiChat, Provider.OPENAI, Usage().WithText("last turn for b"));
        lastB.HttpRequest = Request.Request().WithMethod("POST").WithPath(OpenAiChat).WithHeader(header, "b").Build();
        lastB.ScenarioName = lastA.ScenarioName;
        lastB.ScenarioState = lastA.ScenarioState;
        lastB.NewScenarioState = lastA.NewScenarioState;
        await Client.UpsertAsync([.. conversation, lastB]);
        async Task<string?> SendAsync(string session, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, OpenAiChat)
            {
                Content = JsonContent.Create(new { model = Model, messages = new[] { new { role = "user", content = "same input" } } })
            };
            request.Headers.Add(header, session);
            using var response = await MockServerFixture.Http.SendAsync(request, ct);
            Assert.AreEqual(expected, response.StatusCode);
            if (!response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return body.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
        }

        var elapsed = Stopwatch.StartNew();
        CollectionAssert.AreEqual(new[] { "same first turn", "same first turn" },
            await Task.WhenAll(SendAsync("a"), SendAsync("b")));
        Assert.AreEqual("last turn for a", await SendAsync("a"));
        await SendAsync("a", HttpStatusCode.NotFound);
        Assert.AreEqual("last turn for b", await SendAsync("b"));
        await SendAsync("b", HttpStatusCode.NotFound);
        TestContext.WriteLine($"Header isolation, four successful and two rejected calls in {elapsed.Elapsed.TotalMilliseconds:F0} ms");
        foreach (var id in new[] { "a", "b" })
            await Client.VerifyAsync(Request.Request().WithMethod("POST").WithPath(OpenAiChat).WithHeader(header, id).Build(),
                VerificationTimes.ExactlyTimes(3));
    }
}
