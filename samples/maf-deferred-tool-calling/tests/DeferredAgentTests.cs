using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Agentstration.DeferredToolCalling.Poc.Tests;

[TestClass]
public sealed class DeferredAgentTests
{
    [TestMethod]
    public async Task ImmediateToolRunsInsideTheNativeLoop()
    {
        using var model = new ScriptedModel(
            _ => Reply(Call("i", DeferredAgent.ImmediateName)),
            messages =>
            {
                AssertTranscript(messages, "call:i", "result:i");
                Assert.AreEqual(DeferredAgent.Context, ((JsonElement)FindResult(messages, "i").Result!).GetString());
                return Reply(new TextContent(DeferredAgent.Context));
            });
        var checkpoint = await new DeferredAgent(model).StartAsync(new(null, false), TestContext.CancellationToken);

        Assert.AreEqual(DeferredAgent.Context, checkpoint.FinalText);
        Assert.AreEqual(1, checkpoint.ImmediateInvocations);
        Assert.HasCount(0, checkpoint.Pending);
        Assert.AreEqual(2, model.Requests);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RestoreCallAndContextWithFreshAgent(bool includeImmediate, bool streaming)
    {
        var settings = new ModelSettings(null, streaming);
        using var first = includeImmediate
            ? new ScriptedModel(_ => Reply(Call("i", DeferredAgent.ImmediateName)),
                messages =>
                {
                    AssertTranscript(messages, "call:i", "result:i");
                    return Reply(Deferred("d"));
                })
            : new ScriptedModel(_ => Reply(Deferred("d")));
        var waiting = await new DeferredAgent(first).StartAsync(settings, TestContext.CancellationToken);
        Assert.HasCount(1, waiting.Pending);
        Assert.AreEqual(DeferredAgent.Job, waiting.Pending[0].Arguments.GetProperty("job").GetString());
        Assert.AreEqual("d", waiting.Pending[0].Id);
        Assert.IsNull(waiting.Pending[0].Result);
        Assert.AreEqual(includeImmediate ? 2 : 1, first.Requests);

        using var second = new ScriptedModel(messages =>
        {
            Assert.AreEqual(DeferredAgent.Prompt, messages.Single(message => message.Role == ChatRole.User).Text);
            AssertTranscript(messages, includeImmediate ? ["call:i", "result:i", "call:d", "result:d"] : ["call:d", "result:d"]);
            Assert.AreEqual(DeferredAgent.Completed, Value(messages, "d"));
            return Reply(new TextContent("continued"));
        });
        var complete = await new DeferredAgent(second).ResumeAsync(RoundTrip(Resolve(waiting, "d")), TestContext.CancellationToken);
        Assert.AreEqual("continued", complete.FinalText);
        Assert.AreEqual(includeImmediate ? 1 : 0, complete.ImmediateInvocations);
        Assert.AreEqual(1, second.Requests);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeLoopLeavesEntireMixedBatchForTheCaller(bool streaming)
    {
        using var first = new ScriptedModel(messages =>
        {
            Assert.AreEqual(DeferredAgent.MixedPrompt, messages.Single(message => message.Role == ChatRole.User).Text);
            return Reply(Deferred("d"), Call("i", DeferredAgent.ImmediateName));
        });
        var waiting = await new DeferredAgent(first).StartAsync(new(null, streaming, MixedBatch: true), TestContext.CancellationToken);
        Assert.AreEqual(1, first.Requests);
        Assert.AreEqual(1, waiting.ImmediateInvocations);
        CollectionAssert.AreEqual(new[] { "d", "i" }, waiting.Pending.Select(call => call.Id).ToArray());
        Assert.IsNull(waiting.Pending[0].Result);
        Assert.AreEqual(DeferredAgent.Context, waiting.Pending[1].Result?.GetString());

        using var second = new ScriptedModel(messages =>
        {
            AssertTranscript(messages, "call:d", "call:i", "result:d", "result:i");
            return Reply(new TextContent("continued"));
        });
        var complete = await new DeferredAgent(second).ResumeAsync(RoundTrip(Resolve(waiting, "d")), TestContext.CancellationToken);
        Assert.IsTrue(complete.IsComplete);
        Assert.AreEqual(1, complete.ImmediateInvocations);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RequireCompleteBatchAndAllowFurtherSuspension(bool streaming)
    {
        using var first = new ScriptedModel(messages =>
        {
            Assert.AreEqual(DeferredAgent.DeferredPairPrompt, messages.Single(message => message.Role == ChatRole.User).Text);
            return Reply(Deferred("d1"), Deferred("d2", DeferredAgent.SecondJob));
        });
        var waiting = await new DeferredAgent(first).StartAsync(new(null, streaming, DeferredPair: true), TestContext.CancellationToken);
        CollectionAssert.AreEqual(new[] { "d1", "d2" }, waiting.Pending.Select(call => call.Id).ToArray());
        Assert.AreEqual(DeferredAgent.SecondJob, waiting.Pending[1].Arguments.GetProperty("job").GetString());
        using var second = new ScriptedModel(messages =>
        {
            AssertTranscript(messages, "call:d1", "call:d2", "result:d1", "result:d2");
            Assert.AreEqual(DeferredAgent.Completed, Value(messages, "d1"));
            Assert.AreEqual(DeferredAgent.SecondCompleted, Value(messages, "d2"));
            return Reply(Deferred("d3"));
        });
        var partial = RoundTrip(Resolve(waiting, "d2", new ToolOutcome("succeeded", DeferredAgent.SecondCompleted)));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await new DeferredAgent(second).ResumeAsync(partial, TestContext.CancellationToken));
        Assert.AreEqual(0, second.Requests);
        var again = await new DeferredAgent(second).ResumeAsync(RoundTrip(Resolve(partial, "d1")), TestContext.CancellationToken);
        Assert.AreEqual("d3", again.Pending.Single().Id);

        using var third = new ScriptedModel(messages =>
        {
            AssertTranscript(messages, "call:d1", "call:d2", "result:d1", "result:d2", "call:d3", "result:d3");
            return Reply(new TextContent("continued"));
        });
        var complete = await new DeferredAgent(third).ResumeAsync(RoundTrip(Resolve(again, "d3")), TestContext.CancellationToken);
        Assert.IsTrue(complete.IsComplete);
    }

    [TestMethod]
    [DataRow("error")]
    [DataRow("cancelled")]
    [DataRow("timed_out")]
    public async Task ResultReportsFailureAndAllowsAdaptation(string status)
    {
        using var first = new ScriptedModel(_ => Reply(Deferred("d")));
        var waiting = await new DeferredAgent(first).StartAsync(new(null, false), TestContext.CancellationToken);
        var call = waiting.Pending.Single();
        using var executorCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var execution = status switch
        {
            "error" => SimulatedTool.ExecuteAsync(call with { Arguments = CheckpointFile.ToJson(new { job = "unknown" }) },
                TimeSpan.Zero, Timeout.InfiniteTimeSpan, TimeProvider.System, executorCancellation.Token),
            "timed_out" => SimulatedTool.ExecuteAsync(call, Timeout.InfiniteTimeSpan,
                TimeSpan.Zero, TimeProvider.System, executorCancellation.Token),
            _ => SimulatedTool.ExecuteAsync(call, Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan, TimeProvider.System, executorCancellation.Token)
        };
        if (status == "cancelled")
        {
            Assert.IsFalse(execution.IsCompleted);
            await executorCancellation.CancelAsync();
        }

        var failure = await execution.WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(status, failure.Status);
        using var second = new ScriptedModel(messages =>
        {
            AssertTranscript(messages, "call:d", "result:d");
            var result = (JsonElement)FindResult(messages, "d").Result!;
            var outcome = result.GetProperty("status").GetString();
            Assert.AreEqual(status, outcome);
            Assert.AreEqual(failure.Value, result.GetProperty("value").GetString());
            return Reply(new TextContent($"alternative due to {outcome}"));
        });
        var failed = Resolve(waiting, "d", failure);
        var complete = await new DeferredAgent(second).ResumeAsync(RoundTrip(failed), TestContext.CancellationToken);
        Assert.AreEqual($"alternative due to {status}", complete.FinalText);
    }

    [TestMethod]
    public async Task NativeApprovalThenDeclarationCanBothSurviveSessionRoundTrip()
    {
        const string approvalName = "get_approved_context";
        var approvalInvocations = 0;
        var approvalTool = new ApprovalRequiredAIFunction(AIFunctionFactory.Create(() =>
        {
            approvalInvocations++;
            return DeferredAgent.Context;
        }, approvalName));

        ChatClientAgent MakeAgent(IChatClient model) => new(model, new ChatClientAgentOptions
        {
            ChatOptions = new ChatOptions { Tools = [approvalTool, DeferredAgent.DeclareDeferredTool()] }
        });

        using var first = new ScriptedModel(_ => Reply(Call("approval", approvalName)));
        var initial = MakeAgent(first);
        var session = await initial.CreateSessionAsync(TestContext.CancellationToken);
        var requesting = await initial.RunAsync("Get approval and then defer.", session, cancellationToken: TestContext.CancellationToken);
        var request = requesting.Messages.SelectMany(message => message.Contents).OfType<ToolApprovalRequestContent>().Single();
        Assert.AreEqual(0, approvalInvocations);
        var savedRequest = JsonSerializer.Serialize<AIContent>(request, AIJsonUtilities.DefaultOptions);
        var serialized = await initial.SerializeSessionAsync(session, cancellationToken: TestContext.CancellationToken);

        using var second = new ScriptedModel(messages =>
        {
            AssertTranscript(messages, "call:approval", "result:approval");
            return Reply(Deferred("d"));
        });
        var resumed = MakeAgent(second);
        var restored = await resumed.DeserializeSessionAsync(serialized, cancellationToken: TestContext.CancellationToken);
        var restoredRequest = (ToolApprovalRequestContent)JsonSerializer.Deserialize<AIContent>(savedRequest, AIJsonUtilities.DefaultOptions)!;
        var response = await resumed.RunAsync(new ChatMessage(ChatRole.User, [restoredRequest.CreateResponse(true)]), restored,
            cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(1, approvalInvocations);
        AssertTranscript(response.Messages.ToArray(), "call:approval", "result:approval", "call:d");

        using var third = new ScriptedModel(messages =>
        {
            AssertTranscript(messages, "call:approval", "result:approval", "call:d", "result:d");
            return Reply(new TextContent("continued after approval"));
        });
        var continuation = MakeAgent(third);
        var secondSnapshot = await resumed.SerializeSessionAsync(restored, cancellationToken: TestContext.CancellationToken);
        var secondRestore = await continuation.DeserializeSessionAsync(secondSnapshot, cancellationToken: TestContext.CancellationToken);
        var complete = await continuation.RunAsync(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("d", "done")]),
            secondRestore, cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual("continued after approval", complete.Text);
        Assert.AreEqual(1, approvalInvocations);
    }

    public TestContext TestContext { get; set; }

    private static Checkpoint RoundTrip(Checkpoint checkpoint) => JsonSerializer.Deserialize<Checkpoint>(JsonSerializer.Serialize(checkpoint))!;

    private static Checkpoint Resolve(Checkpoint checkpoint, string id, ToolOutcome? outcome = null) =>
        checkpoint with
        {
            Pending = checkpoint.Pending.Select(call => call.Id == id
                ? call with { Result = CheckpointFile.ToJson(outcome ?? new ToolOutcome("succeeded", DeferredAgent.Completed)) }
                : call).ToArray()
        };

    private static FunctionCallContent Call(string id, string name) => new(id, name);

    private static FunctionCallContent Deferred(string id, string job = DeferredAgent.Job) =>
        new(id, DeferredAgent.DeferredName, new Dictionary<string, object?> { ["job"] = job });

    private static ChatResponse Reply(params AIContent[] contents) => new(new ChatMessage(ChatRole.Assistant, contents))
    {
        ResponseId = Guid.NewGuid().ToString()
    };

    private static FunctionResultContent FindResult(ChatMessage[] messages, string id) =>
        messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single(result => result.CallId == id);

    private static string? Value(ChatMessage[] messages, string id) =>
        ((JsonElement)FindResult(messages, id).Result!).GetProperty("value").GetString();

    private static void AssertTranscript(ChatMessage[] messages, params string[] expected)
    {
        List<string> actual = [];
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call)
                {
                    Assert.AreEqual(ChatRole.Assistant, message.Role);
                    actual.Add($"call:{call.CallId}");
                }
                else if (content is FunctionResultContent result)
                {
                    Assert.AreEqual(ChatRole.Tool, message.Role);
                    actual.Add($"result:{result.CallId}");
                }
            }
        }

        CollectionAssert.AreEqual(expected, actual);
    }

    private sealed class ScriptedModel(params Func<ChatMessage[], ChatResponse>[] steps) : IChatClient
    {
        public int Requests { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.IsLessThan(steps.Length, Requests, "Unexpected model request.");
            return Task.FromResult(steps[Requests++](messages.ToArray()));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose()
        {
        }
    }
}
