using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.MicrosoftAgentFramework;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.ToolCalls.Tests;

[TestClass]
public sealed class DeferredToolBatchTests
{
    [TestMethod]
    public void ExpiredAttemptIsOnlyEligibleForOneReplayWithinTheDeadline()
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var work = new RuntimeDeferredToolWork(Guid.NewGuid(), "checkpoint", "read", Guid.NewGuid(), 1, "call",
            Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", now.AddMinutes(-1), Guid.NewGuid(), now)
        {
            AttemptNumber = 1,
            DeadlineAt = now.AddSeconds(1)
        };
        Assert.IsFalse(work.IsEligibleForAttempt(now));
        var safe = work with { ReplaySafe = true };
        Assert.IsTrue(safe.IsEligibleForAttempt(now));
        Assert.IsFalse(safe.IsEligibleForAttempt(now.AddSeconds(1)));
        Assert.IsFalse((safe with { AttemptNumber = 2 }).IsEligibleForAttempt(now));
    }

    [TestMethod]
    public void OnlyContextPreparationStopsOnTheFirstFailedContribution()
    {
        var failed = new RuntimeDeferredToolWork(Guid.NewGuid(), "checkpoint", "read", Guid.NewGuid(), 1, "first",
            Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", DateTimeOffset.UnixEpoch)
        { OutcomeCode = "deferred_tool_failed", ProtectedResult = "protected-error" };
        var next = failed with { Id = Guid.NewGuid(), CallId = "second", OutcomeCode = null, ProtectedResult = null };
        var batch = new RuntimeDeferredToolBatch(Guid.NewGuid(), "checkpoint", [failed, next]);

        Assert.AreEqual(next, batch.Next);
        Assert.IsNull((batch with { PreparationKey = "context" }).Next);
        var succeeded = batch.Replace(failed with { OutcomeCode = null, ProtectedResult = "protected-result" });
        Assert.AreEqual(next, (succeeded with { PreparationKey = "context" }).Next);
    }

    [TestMethod]
    public void ApprovalWaitUsesASeparateDeadlineFromTheToolAttempt()
    {
        var now = DateTimeOffset.UnixEpoch;
        var approvedAt = now.AddSeconds(25);
        var runDeadline = now.AddMinutes(2);
        var approval = new RuntimeDeferredToolApproval(now.AddMinutes(1));
        var call = new RuntimeDeferredToolWork(Guid.NewGuid(), "checkpoint", "read", Guid.NewGuid(), 1, "call",
            Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", now)
        {
            Approval = approval,
            ApprovalRunDeadlineAt = runDeadline,
            TotalTimeout = TimeSpan.FromSeconds(45)
        };
        Assert.IsFalse(call.IsEligibleForAttempt(approvedAt));
        Assert.IsNull(call.GetApprovalFailure(approvedAt));
        Assert.AreEqual("deferred_tool_approval_expired", call.GetApprovalFailure(approval.ExpiresAt));
        var actor = Guid.NewGuid();
        var denied = call with { Approval = approval with { Decision = new(false, actor, approvedAt) } };
        Assert.AreEqual("deferred_tool_approval_denied", denied.GetApprovalFailure(approvedAt));
        Assert.IsFalse(denied.IsEligibleForAttempt(approvedAt));
        var granted = call with { Approval = approval with { Decision = new(true, actor, approvedAt) } };
        Assert.IsTrue(granted.IsEligibleForAttempt(approvedAt));
        Assert.AreEqual(approvedAt.AddSeconds(45), granted.GetAttemptDeadline(approvedAt));
        Assert.AreEqual(runDeadline, granted.GetAttemptDeadline(runDeadline.AddSeconds(-1)));
        Assert.IsFalse(granted.IsEligibleForAttempt(runDeadline));
    }

    [TestMethod]
    public void RuntimeUsageCountsEachCompletedTurnOnceAcrossAssignmentAttempts()
    {
        var firstTurn = Guid.NewGuid();
        var now = DateTimeOffset.UnixEpoch;
        RuntimeAssignmentExecutionEvent Diagnostic(Guid turn, int input, int output) => new()
        {
            EventId = Guid.NewGuid(),
            AttemptEventSequence = 1,
            OccurredAt = now,
            Kind = "Diagnostic",
            RunId = "run",
            TurnId = turn,
            Payload = JsonSerializer.SerializeToElement(new { inputTokens = input, outputTokens = output })
        };
        var duplicate = Diagnostic(firstTurn, 10, 4);
        var assignment = new RuntimeWorkerAssignment
        {
            Id = new(Guid.NewGuid()),
            WorkspaceId = new(Guid.NewGuid()),
            TargetRunId = "run",
            RuntimeCapability = "runtime",
            RuntimeCapabilityVersion = "1",
            ExecutionMaterialVersion = "1",
            ExecutionMaterialId = "material",
            ExecutionMaterialDigest = "digest",
            CreatedAt = now,
            UpdatedAt = now,
            ExecutionEvents = [duplicate, duplicate, Diagnostic(Guid.NewGuid(), 15, 5)]
        };
        Assert.AreEqual(new AgentExecutionUsage(25, 9, null), assignment.GetRuntimeRunUsage());
    }

    [TestMethod]
    public void SequentialCheckpointMatchesTheExactParticipantOrderAndRevision()
    {
        SequentialWorkflowRevision[] revisions = [new("draft", "v1"), new("review", "v2")];
        var state = new SequentialDeferredWorkflowState(revisions, 1, JsonSerializer.SerializeToElement("previous output"),
            JsonSerializer.SerializeToElement(new { lastCall = "review-call" }));
        var restored = JsonSerializer.SerializeToElement(state).Deserialize<SequentialDeferredWorkflowState>();
        Assert.IsNotNull(restored);
        Assert.IsTrue(restored.CanResumeOn(revisions));
        Assert.IsFalse(restored.CanResumeOn(revisions.Reverse().ToArray()));
        Assert.IsFalse(restored.CanResumeOn([revisions[0], revisions[1] with { RevisionId = "v3" }]));
        Assert.IsFalse((restored with { Position = 2 }).CanResumeOn(revisions));
        Assert.AreEqual("previous output", restored.Input.GetString());
    }

    [TestMethod]
    [DataRow(RuntimeStreamingMode.Disabled)]
    [DataRow(RuntimeStreamingMode.Enabled)]
    public async Task MixedBatchResumesInOrderAndSuspendsAgain(RuntimeStreamingMode streaming)
    {
        using var chat = new ScriptedModel();
        var pipeline = new RecordingPipeline();
        var runtime = await CreateRuntimeAsync(chat, pipeline);
        var deferred = new AgentDeferredToolSession(["deferred"]);
        var request = new AgentExecutionRequest("Run", "session", Execution: new AgentExecutionOptions { Streaming = streaming })
        {
            DeferredTool = deferred
        };

        var first = await runtime.ExecuteAsync(request, default);
        Assert.IsEmpty(pipeline.Invocations);
        Assert.IsNotNull(first.Suspension);
        foreach (var call in first.Suspension.Calls)
            Assert.AreEqual(call.CallId, call.Arguments.GetProperty("id").GetString());
        CollectionAssert.AreEqual(new[] { "immediate", "deferred", "deferred" }, first.Suspension.Calls.Select(call => call.ToolId).ToArray());
        var result = JsonSerializer.SerializeToElement("result");
        var firstResults = first.Suspension.Calls.Select(call => new RuntimeDeferredToolResult(call.CallId, result)).ToArray();
        var saved = deferred with { Session = first.Suspension.Session, Results = firstResults };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.ExecuteAsync(
            request with { DeferredTool = saved with { Results = firstResults.Reverse().ToArray() } }, default));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.ExecuteAsync(
            request with { DeferredTool = saved with { Results = firstResults[..^1] } }, default));

        var second = await runtime.ExecuteAsync(request with { DeferredTool = saved }, default);
        Assert.IsNotNull(second.Suspension);
        var next = second.Suspension.Calls.Single();
        Assert.AreEqual("d3", next.CallId);
        var final = await runtime.ExecuteAsync(request with
        {
            DeferredTool = deferred with { Session = second.Suspension.Session, Results = [new(next.CallId, result)] }
        }, default);
        Assert.IsNull(final.Suspension);
        Assert.AreEqual("complete", final.Output);
        Assert.IsEmpty(pipeline.Invocations);
    }

    [TestMethod]
    [DataRow(RuntimeStreamingMode.Disabled)]
    [DataRow(RuntimeStreamingMode.Enabled)]
    public async Task ImmediateOnlyResponseInADeferredCapableRunStaysInTheGovernedLoop(RuntimeStreamingMode streaming)
    {
        using var chat = new ScriptedModel { ImmediateOnly = true };
        var pipeline = new RecordingPipeline();
        var runtime = await CreateRuntimeAsync(chat, pipeline);
        var request = new AgentExecutionRequest("Run", "session", Execution: new AgentExecutionOptions { Streaming = streaming })
        {
            DeferredTool = new(["deferred"])
        };

        var completed = await runtime.ExecuteAsync(request, default);

        Assert.IsNull(completed.Suspension);
        Assert.AreEqual("complete", completed.Output);
        Assert.AreEqual("immediate", pipeline.Invocations.Single().ToolId);
    }

    [TestMethod]
    public async Task IncompleteStreamedArgumentsRejectTheBatchBeforeAnyImmediateEffect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var chat = new ScriptedModel { IncompleteArguments = true };
        var pipeline = new RecordingPipeline();
        var runtime = await CreateRuntimeAsync(chat, pipeline);
        var request = new AgentExecutionRequest("Run", "session", Execution: new AgentExecutionOptions { Streaming = RuntimeStreamingMode.Enabled })
        {
            DeferredTool = new(["deferred"])
        };

        var execution = runtime.ExecuteAsync(request, timeout.Token);
        await chat.StreamStarted.Task.WaitAsync(timeout.Token);
        Assert.IsFalse(execution.IsCompleted);
        Assert.IsEmpty(pipeline.Invocations);
        chat.FinishStream.TrySetResult();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => execution);
        Assert.IsEmpty(pipeline.Invocations);
    }

    private static Task<IAgentRuntime> CreateRuntimeAsync(IChatClient chat, IToolExecutionPipeline pipeline)
    {
        var factory = new AgentFrameworkRuntimeFactory(new ScriptedResolver(chat), NullLoggerFactory.Instance, new GenAiObservabilityOptions());
        return factory.CreateAsync(new ExecutableAgentDefinition
        {
            AgentId = Guid.NewGuid(),
            AgentKey = "agent",
            DisplayName = "Agent",
            Description = "",
            AgentVersion = 1,
            EffectiveInstructions = "Use the supplied Tools.",
            ModelProfileName = "deterministic",
            RuntimeProfileName = "maf",
            EffectiveToolNames = ["immediate", "deferred"],
            MiddlewareIds = [],
            ContextProviderIds = [],
            Capabilities = [],
            Handler = "prompt-agent",
            DefinitionHash = "deterministic"
        }, "revision", new AgentRuntimeContext(new Catalog(), pipeline), default);
    }

    private sealed class RecordingPipeline : IToolExecutionPipeline
    {
        public List<ToolExecutionContext> Invocations { get; } = [];

        public ValueTask<JsonElement?> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Invocations.Add(context);
            return ValueTask.FromResult<JsonElement?>(JsonSerializer.SerializeToElement("result"));
        }
    }

    private sealed class ScriptedModel : IChatClient
    {
        public bool ImmediateOnly { get; init; }
        public bool IncompleteArguments { get; init; }
        public TaskCompletionSource StreamStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishStream { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var results = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
                .Select(result => result.CallId).ToArray();
            if (ImmediateOnly)
            {
                if (results.Length == 0) return Task.FromResult(ToolResponse(Call("i", "immediate")));
                Assert.AreEqual("i", results.Single());
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "complete")) { FinishReason = ChatFinishReason.Stop });
            }
            if (results.Length == 0)
                return Task.FromResult(ToolResponse(Call("i", "immediate"), Call("d1", "deferred"), Call("d2", "deferred")));
            if (results.Length == 3)
            {
                CollectionAssert.AreEqual(new[] { "i", "d1", "d2" }, results);
                return Task.FromResult(ToolResponse(Call("d3", "deferred")));
            }
            CollectionAssert.AreEqual(new[] { "i", "d1", "d2", "d3" }, results);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "complete")) { FinishReason = ChatFinishReason.Stop });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (IncompleteArguments)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [Call("i", "immediate")]);
                StreamStarted.TrySetResult();
                await FinishStream.Task.WaitAsync(cancellationToken);
                var malformed = FunctionCallContent.CreateFromParsedArguments("{", "d1", "deferred",
                    text => JsonSerializer.Deserialize<Dictionary<string, object?>>(text)!);
                yield return new ChatResponseUpdate(ChatRole.Assistant, [malformed]) { FinishReason = ChatFinishReason.ToolCalls };
                yield break;
            }
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates())
                yield return update;
        }

        private static FunctionCallContent Call(string id, string name) =>
            new(id, name, new Dictionary<string, object?> { ["id"] = id });

        private static ChatResponse ToolResponse(params AIContent[] calls) =>
            new(new ChatMessage(ChatRole.Assistant, calls)) { FinishReason = ChatFinishReason.ToolCalls };

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    private sealed class ScriptedResolver(IChatClient chat) : IChatClientResolver
    {
        public ValueTask<IChatClient> ResolveAsync(string? modelProfileId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(chat);
    }

    private sealed class Catalog : IToolCatalog
    {
        public ValueTask<IReadOnlyCollection<IAgentTool>> ResolveAsync(IEnumerable<string> toolIds, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyCollection<IAgentTool>>(toolIds.Select(id => new Tool(id)).ToArray());
    }

    private sealed record Tool(string Id) : IAgentTool
    {
        public string Name => Id;
        public string? Description => null;
        public string? ProviderId => null;
        public string? ExternalId => null;
        public JsonElement InputSchema { get; } = JsonSerializer.SerializeToElement(new { type = "object" });
        public JsonElement? OutputSchema => null;
        public bool RequiresApproval => false;
    }
}
