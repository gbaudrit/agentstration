using System.Collections.Concurrent;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Schemas;
using Agentstration.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class FlowAgentConstraintLedgerTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Instance;
    private static readonly JsonElement EmptySession = JsonSerializer.SerializeToElement(new { });

    [TestMethod]
    public async Task MaximumReservesCapacityBeforeDispatchAndAReplayReturnsThePersistedResult()
    {
        var store = CreateStore();
        var authority = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rule = Rule(FlowToolCallOperator.AtMost, FlowToolCallCountMode.Successful, 1);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var active = authority.DispatchAsync(Scope, "run", "classify", [rule], "fixture", "first", "arguments",
            async ct =>
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(ct);
                return new(JsonSerializer.SerializeToElement(4), null);
            }, limit.Token);
        await started.Task.WaitAsync(limit.Token);
        var replacement = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var refused = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => replacement.DispatchAsync(
            Scope, "run", "classify", [rule], "fixture", "second", "arguments", UnexpectedDispatch, limit.Token));
        Assert.AreEqual("agent_constraint_tool_limit", refused.Code);
        finish.TrySetResult();
        await active;
        var replay = await replacement.DispatchAsync(Scope, "run", "classify", [rule], "fixture", "first",
            "arguments", UnexpectedDispatch, limit.Token);
        Assert.AreEqual(4, replay.Output!.Value.GetInt32());
    }

    [TestMethod]
    [DataRow(FlowToolCallCountMode.Dispatched, true)]
    [DataRow(FlowToolCallCountMode.Successful, false)]
    public async Task FailedDispatchUsesCountModeAndCorrectionIsLimitedToItsOccurrence(FlowToolCallCountMode mode, bool accepted)
    {
        var store = CreateStore();
        var authority = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var rule = Rule(FlowToolCallOperator.AtLeast, mode, 1);
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => authority.DispatchAsync(
            Scope, "run", "classify", [rule], "fixture", "first", "arguments",
            _ => ValueTask.FromException<ToolInvocationResult>(new RuntimeGovernedOperationException("fixture_error", "Failed.")), default));
        var command = Guid.NewGuid();
        var reviewed = await authority.ReviewAsync(Scope, "run", "classify", command, [rule], "candidate", EmptySession, default);
        Assert.AreEqual(accepted, reviewed.Accepted);
        if (!accepted)
        {
            var replacement = new FlowAgentConstraintLedger(store, TimeProvider.System);
            Assert.AreEqual("Correct this result.", (await replacement.ReadAsync(Scope, "run", "classify", default))?.Correction);
            Assert.AreEqual(reviewed.Correction, (await replacement.ReviewAsync(
                Scope, "run", "classify", command, [rule], "candidate", EmptySession, default)).Correction);
            var exhausted = await replacement.ReviewAsync(Scope, "run", "classify", Guid.NewGuid(), [rule], "candidate", EmptySession, default);
            Assert.AreEqual("agent_constraint_tool_count_unsatisfied", exhausted.ErrorCode);
            var independent = await replacement.ReviewAsync(Scope, "next-item", "classify", Guid.NewGuid(), [rule], "candidate", EmptySession, default);
            Assert.AreEqual("Correct this result.", independent.Correction);
        }
    }

    [TestMethod]
    [DataRow(FlowToolCallCountMode.Dispatched)]
    [DataRow(FlowToolCallCountMode.Successful)]
    public async Task DeniedCallsDoNotSatisfyTheMinimumOrConsumeCapacity(FlowToolCallCountMode mode)
    {
        var store = CreateStore();
        var authority = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var rule = Rule(FlowToolCallOperator.Exactly, mode, 1);
        await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => authority.DispatchAsync(
            Scope, "run", "classify", [rule], rule.Tool, "unauthorized", "arguments",
            _ => ValueTask.FromException<ToolInvocationResult>(new AuthorizationDeniedException("fixture.use")), default));
        await Assert.ThrowsExactlyAsync<ToolExecutionDeniedException>(() => authority.DispatchAsync(
            Scope, "run", "classify", [rule], rule.Tool, "denied", "arguments",
            _ => ValueTask.FromException<ToolInvocationResult>(new ToolExecutionDeniedException("fixture", "denied", "Denied.")), default));
        var replacement = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var retry = await replacement.ReviewAsync(Scope, "run", "classify", Guid.NewGuid(), [rule], "candidate", EmptySession, default);
        Assert.IsFalse(retry.Accepted);
        Assert.AreEqual(rule.Correction, retry.Correction);

        await replacement.DispatchAsync(Scope, "run", "classify", [rule], rule.Tool, "approved", "arguments",
            _ => ValueTask.FromResult(new ToolInvocationResult(JsonSerializer.SerializeToElement(4), null)), default);
        var accepted = await replacement.ReviewAsync(Scope, "run", "classify", Guid.NewGuid(), [rule], "candidate", EmptySession, default);
        Assert.IsTrue(accepted.Accepted);
    }

    [TestMethod]
    public async Task ReplacementPreservesIndependentBudgetsAndOutcomesForEachTool()
    {
        var store = CreateStore();
        var first = Rule(FlowToolCallOperator.Exactly, FlowToolCallCountMode.Successful, 1);
        var second = first with { Id = "uses-second", Tool = "second", Correction = "Verify with the second Tool." };
        FlowToolCallsConstraint[] rules = [first, second];
        var authority = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var review = await authority.ReviewAsync(Scope, "item", "read", Guid.NewGuid(), rules, "candidate", EmptySession, default);
        Assert.AreEqual(first.Correction, review.Correction);
        await authority.DispatchAsync(Scope, "item", "read", rules, first.Tool, "logical-1", "arguments",
            _ => ValueTask.FromResult(new ToolInvocationResult(JsonSerializer.SerializeToElement(4), null)), default);

        var replacement = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var replay = await replacement.DispatchAsync(Scope, "item", "read", rules, first.Tool, "logical-1", "arguments",
            UnexpectedDispatch, default);
        Assert.AreEqual(4, replay.Output!.Value.GetInt32());
        var changed = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => replacement.DispatchAsync(
            Scope, "item", "read", rules, second.Tool, "logical-1", "arguments", UnexpectedDispatch, default));
        Assert.AreEqual("agent_constraint_call_changed", changed.Code);
        review = await replacement.ReviewAsync(Scope, "item", "read", Guid.NewGuid(), rules, "candidate", EmptySession, default);
        Assert.AreEqual(second.Correction, review.Correction);
        var resumed = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var failure = await resumed.ReviewAsync(Scope, "item", "read", Guid.NewGuid(), rules, "candidate", EmptySession, default);
        Assert.AreEqual("agent_constraint_tool_count_unsatisfied", failure.ErrorCode);
        var independent = await resumed.ReviewAsync(Scope, "next-item", "read", Guid.NewGuid(), rules, "candidate", EmptySession, default);
        Assert.AreEqual(first.Correction, independent.Correction);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(5)]
    [DataRow(null)]
    public async Task OutputCorrectionPersistsItsDiagnosticAndDoesNotSpendAnotherItemsBudget(int? retries)
    {
        var store = CreateStore();
        var authority = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var rule = new FlowOutputContractConstraint { Id = "valid-record" };
        if (retries is { } configured) rule = rule with { Retries = configured };
        var contract = DataContracts.Declared(JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}
            """), "agent:inventory/output");
        const string invalid = """{"id":"one","extra":"ignored"}""";
        const string valid = """{"id":"one"}""";
        var command = Guid.NewGuid();
        Task<FlowAgentConstraintReview> Review(FlowAgentConstraintLedger ledger, string item, Guid id, string text) =>
            ledger.ReviewAsync(Scope, item, "read", id, [], text, EmptySession, default, rule, contract);

        var first = await Review(authority, "unit-0", command, invalid);
        Assert.IsFalse(first.Accepted);
        StringAssert.Contains(first.Correction!, "Correct the previous answer.");
        StringAssert.Contains(first.Correction!, "Do not call Tools again.");
        StringAssert.Contains(first.Correction!, "json_schema_instance_additional_property");
        Assert.AreEqual("agent-output", first.ContractFailure?.Boundary);
        Assert.AreEqual("$", first.ContractFailure?.Path);

        var replacement = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var checkpoint = await replacement.ReadAsync(Scope, "unit-0", "read", default);
        Assert.AreEqual(first.ContractFailure, checkpoint?.ContractFailure);
        Assert.IsTrue(JsonElement.DeepEquals(EmptySession, checkpoint!.Session!.Value));
        Assert.AreEqual(first.Correction, (await Review(replacement, "unit-0", command, invalid)).Correction);
        var refused = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => replacement.DispatchAsync(
            Scope, "unit-0", "read", [], "fixture", "new-call", "arguments", UnexpectedDispatch, default));
        Assert.AreEqual("agent_constraint_output_correction_tool_call", refused.Code);
        for (var spent = 1; spent < (retries ?? 4); spent++)
            Assert.IsNotNull((await Review(replacement, "unit-0", Guid.NewGuid(), invalid)).Correction);
        var exhausted = await Review(replacement, "unit-0", Guid.NewGuid(), invalid);
        Assert.AreEqual("data_contract_violation", exhausted.ErrorCode);
        Assert.AreEqual(first.ContractFailure, exhausted.ContractFailure);

        Assert.IsNotNull((await Review(replacement, "unit-1", Guid.NewGuid(), invalid)).Correction);
        var accepted = await Review(replacement, "unit-1", Guid.NewGuid(), valid);
        Assert.IsTrue(accepted.Accepted);
        Assert.AreEqual(valid, accepted.Candidate);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OutputCorrectionKeepsItsToolDeclarationPolicyAcrossAuthorityReplacement(bool preserve)
    {
        var store = CreateStore();
        var authority = new FlowAgentConstraintLedger(store, TimeProvider.System,
            preserveToolDefinitionsDuringOutputCorrection: preserve);
        var replacement = new FlowAgentConstraintLedger(store, TimeProvider.System,
            preserveToolDefinitionsDuringOutputCorrection: !preserve);
        var rule = new FlowOutputContractConstraint { Id = "valid-record" };
        var contract = DataContracts.Declared(JsonSerializer.SerializeToElement(new { type = "object" }), "agent:inventory/output");
        const string run = "run";
        const string step = "read";
        var tool = new RuntimeExecutionToolMaterial("fixture", ResourceNamespace.Default, "fixture", null,
            EmptySession, null, false, null, null, null);
        var agent = new RuntimeExecutionAgentMaterial("agent", "participant", Guid.NewGuid(), "inventory", 1, "revision",
            "digest", "prompt-agent", "Inventory", "", "Read inventory.", "test-model", ResourceNamespace.Default, [tool]);
        var request = new RuntimeGovernedModelRequest(agent,
            [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("Correct the answer.")])],
            [new(tool.Name, null, EmptySession)], new(), Guid.Empty, default, Guid.Empty)
        {
            ExecutionScopeRef = Scope,
            UsesDeferredGraphOutputCorrection = true
        };
        var result = new RuntimeGovernedModelResponse([new RuntimeGovernedModelText("{}")], null, null, null, null);
        Task<RuntimeGovernedModelResponse> CheckRequest(RuntimeGovernedModelRequest effective)
        {
            Assert.IsTrue(effective.IsOutputCorrection);
            Assert.HasCount(preserve ? 1 : 0, effective.Tools);
            Assert.HasCount(preserve ? 1 : 0, effective.Agent.Tools);
            return Task.FromResult(result);
        }

        await authority.ReviewAsync(Scope, run, step, Guid.NewGuid(), [], "invalid", EmptySession, default, rule, contract);
        await authority.InvokeModelAsync(request, run, step, CheckRequest, default);
        var replay = await replacement.InvokeModelAsync(request, run, step,
            _ => throw new AssertFailedException("The recorded response should be reused."), default);
        CollectionAssert.AreEqual(result.Contents.ToArray(), replay.Contents.ToArray());

        await replacement.ReviewAsync(Scope, run, step, Guid.NewGuid(), [], "still invalid", EmptySession, default, rule, contract);
        await replacement.InvokeModelAsync(request, run, step, CheckRequest, default);
    }

    [TestMethod]
    public async Task TechnicalRetriesRunInsideOneConstraintAdmission()
    {
        var store = CreateStore();
        var authority = new FlowAgentConstraintLedger(store, TimeProvider.System);
        var tool = new RuntimeExecutionToolMaterial("fixture", ResourceNamespace.Default, "fixture", null,
            EmptySession, null, false, null, null, null)
        {
            Execution = new(false, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20))
            { TechnicalRetry = new() { MaximumRetries = 1 } }
        };
        var request = new RuntimeGovernedToolRequest(null!, tool, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid(), "run", EmptySession, false)
        { ExecutionScopeRef = Scope };
        var gate = new RetryTestGate(authority);
        var context = new ToolExecutionContext
        {
            ToolId = tool.Id,
            ToolName = tool.Name,
            ToolCallId = "call",
            InvocationId = "invocation",
            Arguments = EmptySession,
            DispatchGate = gate
        };
        var attempts = new List<string>();
        var events = new List<ToolExecutionLifecycleEvent>();
        var sink = new Mock<IToolExecutionEventSink>();
        sink.Setup(s => s.PublishAsync(It.IsAny<ToolExecutionLifecycleEvent>(), It.IsAny<CancellationToken>()))
            .Callback((ToolExecutionLifecycleEvent value, CancellationToken _) => events.Add(value))
            .Returns(ValueTask.CompletedTask);
        var hook = new Mock<IToolExecutionHook>();
        hook.SetupGet(h => h.Id).Returns("test");
        hook.SetupGet(h => h.Identity).Returns(new ToolExecutionHookIdentity("test", 0));
        var checks = 0;
        var denied = false;
        hook.Setup(h => h.BeforeInvokeAsync(It.IsAny<ToolExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                checks++;
                return ValueTask.FromResult(denied ? ToolExecutionHookDecision.Deny("no_access", "Denied") : ToolExecutionHookDecision.Allowed);
            });
        var invoker = new Mock<IToolInvoker>();
        var pipeline = new ToolExecutionPipeline(invoker.Object, [hook.Object], [sink.Object], TimeProvider.System);
        invoker.Setup(p => p.InvokeDetailedAsync(It.IsAny<ToolExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns((ToolExecutionContext attempt, CancellationToken _) =>
            {
                attempts.Add(attempt.InvocationId);
                if (attempts.Count == 1) throw new ToolDefinitionInvocationException("provider_unavailable", "Transient.");
                return ValueTask.FromResult(new ToolInvocationResult(JsonSerializer.SerializeToElement(4), null));
            });
        var verifier = new Mock<IDeferredToolReplayVerifier>();
        verifier.Setup(v => v.CanReplayAsync(tool, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(true));
        var gateway = new RuntimeWorkerOperationGateway(null!, pipeline, null!, store, null!, null!, null!,
            null!, null!, TimeProvider.System, null!, NullLogger<RuntimeWorkerOperationGateway>.Instance,
            replayVerifiers: [verifier.Object]);

        denied = true;
        await Assert.ThrowsExactlyAsync<ToolExecutionDeniedException>(async () =>
            await gateway.ExecuteAgentToolWithRetriesAsync(request, context, default));
        Assert.AreEqual(1, checks);
        Assert.AreEqual(1, events.OfType<ToolExecutionStarted>().Count());
        Assert.AreEqual("no_access", events.OfType<ToolExecutionFailed>().Single().ErrorCode);
        Assert.IsEmpty(attempts);
        events.Clear();
        denied = false;
        Assert.AreEqual(4, (await gateway.ExecuteAgentToolWithRetriesAsync(request, context, default))?.GetInt32());
        Assert.AreEqual(3, checks);
        Assert.AreEqual("invocation", events.OfType<ToolExecutionFailed>().Single().Context.InvocationId);
        Assert.AreEqual("invocation:retry:1", events.OfType<ToolExecutionCompleted>().Single().Context.InvocationId);
        Assert.AreEqual(4, (await gateway.ExecuteAgentToolWithRetriesAsync(request, context, default))?.GetInt32());
        Assert.AreEqual(4, checks);
        CollectionAssert.AreEqual(new[] { "invocation", "invocation:retry:1" }, attempts);
    }

    private sealed class RetryTestGate(FlowAgentConstraintLedger authority) : IToolDispatchGate
    {
        public async ValueTask<ToolInvocationResult> DispatchAsync(Func<CancellationToken, ValueTask<ToolInvocationResult>> dispatch, CancellationToken ct) =>
            await authority.DispatchAsync(Scope, "run", "classify", [Rule(FlowToolCallOperator.AtMost, FlowToolCallCountMode.Successful, 1)],
                "fixture", "call", "arguments", dispatch, ct);
    }

    private static FlowToolCallsConstraint Rule(FlowToolCallOperator op, FlowToolCallCountMode mode, int count) =>
        new() { Id = "uses-fixture", Tool = "fixture", Operator = op, CountMode = mode, Count = count, Retries = 1, Correction = "Correct this result." };

    private static ValueTask<ToolInvocationResult> UnexpectedDispatch(CancellationToken ct) =>
        throw new AssertFailedException("A repeated or refused call must not dispatch the Tool.");

    private static IRuntimeExecutionStateStore CreateStore()
    {
        var records = new ConcurrentDictionary<(ResourceScopeRef Scope, string Run, string Type, string Id), RuntimeExecutionState>();
        var store = new Mock<IRuntimeExecutionStateStore>();
        store.Setup(target => target.TryCreateAsync(It.IsAny<RuntimeExecutionState>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RuntimeExecutionState state, CancellationToken _) => records.TryAdd((state.ScopeRef, state.RunId, state.RuntimeType, state.StateId), state));
        store.Setup(target => target.GetExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ResourceScopeRef scope, string run, string type, string id, CancellationToken _) => records.GetValueOrDefault((scope, run, type, id)));
        store.Setup(target => target.ListExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ResourceScopeRef scope, string run, string type, string parent, CancellationToken _) =>
                (IReadOnlyList<RuntimeExecutionState>)records.Values.Where(state =>
                    state.ScopeRef == scope && state.RunId == run && state.RuntimeType == type && state.ParentStateId == parent).ToArray());
        return store.Object;
    }
}
