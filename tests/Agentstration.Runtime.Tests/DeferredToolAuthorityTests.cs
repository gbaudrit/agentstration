using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class DeferredToolAuthorityTests
{
    [TestMethod]
    [DataRow("schema", "deferred_tool_suspension_invalid")]
    [DataRow("digest", "deferred_tool_suspension_invalid")]
    [DataRow("transient", "deferred_tool_suspension_invalid")]
    [DataRow("cancelled", "deferred_tool_suspension_invalid")]
    [DataRow("payload", "deferred_tool_payload_invalid")]
    [DataRow("oversized-arguments", "deferred_tool_payload_invalid")]
    [DataRow("duplicate", "deferred_tool_not_authorized")]
    [DataRow("turn", "deferred_tool_not_authorized")]
    [DataRow("immediate", "deferred_tool_not_authorized")]
    public async Task InvalidSuspensionsNeverWriteACheckpoint(string reason, string code)
    {
        using var fixture = new Fixture();
        var schema = reason == "schema" ? "obsolete" : RuntimeDeferredToolProtocol.CheckpointSchema;
        var digest = reason == "digest" ? "obsolete" : fixture.Material.Digest;
        var payload = reason == "payload" ? JsonSerializer.SerializeToElement("not an object") : fixture.Payload;
        IReadOnlyList<RuntimeDeferredToolCall> calls = reason switch
        {
            "duplicate" => [fixture.Call, fixture.Call],
            "oversized-arguments" => [fixture.Call with
            { Arguments = JsonSerializer.SerializeToElement(new { text = new string('x', 65_536) }) }],
            "turn" => [fixture.Call with { TurnAttemptId = Guid.NewGuid() }],
            _ => [fixture.Call]
        };
        if (reason == "transient")
            fixture.Revise(fixture.Assignment with { TransientPayloads = true });
        if (reason == "cancelled")
            fixture.Revise(fixture.Assignment with { CancellationRequestedAt = fixture.Clock.GetUtcNow() });
        if (reason == "immediate")
            fixture.Material = fixture.Material with { DeferredToolIds = [] };

        var rejection = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
            fixture.Execution.SuspendForToolAsync(fixture.Proof, fixture.CheckpointId, schema, digest, payload, calls, default));

        Assert.AreEqual(code, rejection.Code);
        Assert.IsNull(fixture.Assignment.DeferredBatch);
        Assert.IsEmpty(fixture.Assignment.Checkpoints);
        Assert.AreEqual(0, fixture.ValidationCalls);
        Assert.IsEmpty(fixture.Invocations);
    }

    [TestMethod]
    public async Task SuspensionRetainsTheOriginalCallAndAcknowledgesTheExactReplay()
    {
        using var fixture = new Fixture();
        var acknowledgement = await fixture.SuspendAsync();
        var replay = await fixture.SuspendAsync();

        Assert.AreEqual(fixture.CheckpointId, acknowledgement.CheckpointId);
        Assert.AreEqual(JsonValueKind.Null, acknowledgement.Payload.ValueKind);
        Assert.AreEqual(acknowledgement.CheckpointId, replay.CheckpointId);
        Assert.AreEqual(JsonValueKind.Null, replay.Payload.ValueKind);
        var call = fixture.Assignment.DeferredBatch!.Calls.Single();
        Assert.AreEqual(fixture.Call.CallId, call.CallId);
        Assert.AreEqual(fixture.Call.TurnId, call.TurnId);
        Assert.AreEqual(fixture.Call.TurnAttemptId, call.TurnAttemptId);
        Assert.AreEqual(1, fixture.ValidationCalls);
        Assert.IsEmpty(fixture.Invocations);
    }

    [TestMethod]
    [DataRow("approved", null)]
    [DataRow("denied", "deferred_tool_approval_denied")]
    [DataRow("expired", "deferred_tool_approval_expired")]
    [DataRow("revoked", "deferred_tool_approval_unauthorized")]
    public async Task ApprovalGatesTheEffectAndStartsTheToolBudgetAtDispatch(string scenario, string? outcome)
    {
        using var fixture = new Fixture(approval: true);
        await fixture.SuspendAsync();
        await fixture.Executor.DrainAsync(default);
        Assert.IsEmpty(fixture.Invocations);
        var input = (await fixture.Service.ListToolInputsAsync(fixture.Assignment.ExecutionScopeRef, fixture.Assignment.TargetRunId, default)).Single();
        Assert.AreEqual(fixture.Clock.GetUtcNow().AddSeconds(10), input.ExpiresAt);
        var approver = Guid.NewGuid();
        var approved = scenario != "denied";
        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        var decidedAt = fixture.Clock.GetUtcNow();

        Task<RuntimeToolApprovalInput> DecideAsync(Guid actor, bool decision) =>
            fixture.Service.RespondToToolInputAsync(fixture.Assignment.ExecutionScopeRef, fixture.Assignment.TargetRunId, input.Id, actor, decision, default);

        if (scenario == "expired")
        {
            fixture.Clock.Advance(input.ExpiresAt - decidedAt);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => DecideAsync(approver, true));
        }
        else
        {
            await Assert.ThrowsExactlyAsync<RuntimeRunValidationException>(() => fixture.Service.RespondToToolInputAsync(
                fixture.Assignment.ExecutionScopeRef, fixture.Assignment.TargetRunId, Guid.NewGuid(), approver, approved, default));
            var first = await DecideAsync(approver, approved);
            fixture.Clock.Advance(TimeSpan.FromSeconds(2));
            Assert.AreEqual(first, await DecideAsync(approver, approved));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => DecideAsync(Guid.NewGuid(), approved));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => DecideAsync(approver, !approved));
            Assert.AreEqual(1, fixture.DecisionWrites);
            if (approved)
                Assert.IsNull(fixture.Assignment.DeferredBatch!.Next!.DeadlineAt);
        }
        if (scenario == "revoked")
            fixture.RevokedPrincipal = approver;

        await fixture.Executor.DrainAsync(default);

        Assert.AreEqual(outcome, fixture.Assignment.DeferredBatch!.Calls.Single().OutcomeCode);
        if (outcome is null)
        {
            var dispatchedAt = decidedAt.AddSeconds(2);
            var settled = fixture.Assignment.DeferredBatch!.Calls.Single();
            Assert.AreEqual(dispatchedAt.AddSeconds(30), settled.DeadlineAt);
            Assert.AreEqual(TimeSpan.FromSeconds(5), fixture.Assignment.ApprovalWaitDuration);
            Assert.AreEqual(decidedAt.AddSeconds(17), fixture.Invocations.Single().InvocationOwner!.ExpiresAt);
        }
        else
        {
            Assert.IsEmpty(fixture.Invocations);
        }
    }

    [TestMethod]
    public async Task TheApprovedImmediateCallUnblocksItsDeferredSiblingInBatchOrder()
    {
        using var fixture = new Fixture(approval: true, mixed: true);
        await fixture.SuspendAsync();
        await fixture.Executor.DrainAsync(default);
        Assert.IsEmpty(fixture.Invocations);

        var input = (await fixture.Service.ListToolInputsAsync(fixture.Assignment.ExecutionScopeRef, fixture.Assignment.TargetRunId, default)).Single();
        await fixture.Service.RespondToToolInputAsync(fixture.Assignment.ExecutionScopeRef, fixture.Assignment.TargetRunId,
            input.Id, Guid.NewGuid(), true, default);
        await fixture.Executor.DrainAsync(default);

        Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, fixture.Assignment.State);
        Assert.AreEqual(fixture.Call.ToolId, fixture.Invocations.Single().Tool.Id);
        Assert.AreEqual(fixture.Sibling!.CallId, fixture.Assignment.DeferredBatch!.Next!.CallId);

        await fixture.Executor.DrainAsync(default);

        Assert.AreEqual(RuntimeAssignmentState.Pending, fixture.Assignment.State);
        CollectionAssert.AreEqual(new[] { fixture.Call.ToolId, fixture.Sibling.ToolId },
            fixture.Invocations.Select(invocation => invocation.Tool.Id).ToArray());
    }

    [TestMethod]
    public async Task OverlappingApprovalsPauseTheRunOnlyWhileEachCallIsAtTheHead()
    {
        using var fixture = new Fixture(approval: true, mixed: true, siblingApproval: true);
        await fixture.SuspendAsync();
        var scope = fixture.Assignment.ExecutionScopeRef;
        var runId = fixture.Assignment.TargetRunId;
        var inputs = await fixture.Service.ListToolInputsAsync(scope, runId, default);
        Assert.HasCount(2, inputs);
        fixture.Clock.Advance(TimeSpan.FromSeconds(3));
        await fixture.Service.RespondToToolInputAsync(scope, runId, inputs[0].Id, Guid.NewGuid(), true, default);
        Assert.AreEqual(TimeSpan.FromSeconds(3), fixture.Assignment.ApprovalWaitDuration);
        Assert.IsNull(fixture.Assignment.ApprovalWaitStartedAt);

        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Executor.DrainAsync(default);
        Assert.AreEqual(fixture.Call.ToolId, fixture.Invocations.Single().Tool.Id);
        Assert.AreEqual(fixture.Clock.GetUtcNow(), fixture.Assignment.ApprovalWaitStartedAt);
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        await fixture.Service.RespondToToolInputAsync(scope, runId, inputs[1].Id, Guid.NewGuid(), true, default);
        await fixture.Executor.DrainAsync(default);

        Assert.AreEqual(TimeSpan.FromSeconds(5), fixture.Assignment.ApprovalWaitDuration);
        Assert.AreEqual(RuntimeAssignmentState.Pending, fixture.Assignment.State);
        CollectionAssert.AreEqual(new[] { fixture.Call.ToolId, fixture.Sibling!.ToolId },
            fixture.Invocations.Select(invocation => invocation.Tool.Id).ToArray());
    }

    [TestMethod]
    public async Task AnOrdinaryDeferredToolKeepsItsWholeBudgetUntilTheFirstDispatch()
    {
        using var fixture = new Fixture();
        fixture.Revise(fixture.Assignment with { RunDeadline = fixture.Clock.GetUtcNow().AddMinutes(5) });
        await fixture.SuspendAsync();
        Assert.IsNull(fixture.Assignment.DeferredBatch!.Next!.DeadlineAt);
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        var dispatchedAt = fixture.Clock.GetUtcNow();
        await fixture.Executor.DrainAsync(default);

        Assert.AreEqual(dispatchedAt.AddSeconds(15), fixture.Invocations.Single().InvocationOwner!.ExpiresAt);
        Assert.AreEqual(dispatchedAt.AddSeconds(30), fixture.Assignment.DeferredBatch!.Calls.Single().DeadlineAt);
        Assert.AreEqual(TimeSpan.Zero, fixture.Assignment.ApprovalWaitDuration);
    }

    [TestMethod]
    public async Task ResolvingMaterialPastTheAttemptDeadlinePreventsTheProviderEffect()
    {
        using var fixture = new Fixture { ReplaySafe = true };
        await fixture.SuspendAsync();
        var budget = fixture.Assignment.DeferredBatch!.Next!.AttemptTimeout;
        fixture.OnMaterialResolution = () => fixture.Clock.Advance(budget);

        await fixture.Executor.DrainAsync(default);

        Assert.IsEmpty(fixture.Invocations);
        Assert.AreEqual("deferred_tool_timed_out", fixture.Assignment.DeferredBatch!.Calls.Single().OutcomeCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LostOrLateProviderResponseAfterAnUnqualifiedEffectIsNeverAutomaticallyRepeated(bool late)
    {
        using var fixture = new Fixture();
        fixture.OnEffect = request =>
        {
            if (!late) throw new OperationCanceledException("Provider response lost after the effect.");
            // Reach the deadline before the timer callback fires.
            fixture.Clock.Advance(request.InvocationOwner!.ExpiresAt - fixture.Clock.GetUtcNow());
        };
        await fixture.SuspendAsync();
        var call = fixture.Assignment.DeferredBatch!.Next!;

        await fixture.Executor.DrainAsync(default);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        await fixture.Executor.DrainAsync(default);

        Assert.AreEqual(call.Id, fixture.Invocations.Single().ToolCallId);
        Assert.AreEqual(RuntimeAssignmentState.Pending, fixture.Assignment.State);
        var settled = fixture.Assignment.DeferredBatch!.Calls.Single();
        Assert.AreEqual("deferred_tool_outcome_uncertain", settled.OutcomeCode);
        Assert.IsNotNull(settled.ProtectedResult);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReconciliationNeverRepeatsAnExpiredAttempt(bool qualifiedAtAdmission)
    {
        using var fixture = new Fixture { ReplaySafe = qualifiedAtAdmission };
        await fixture.SuspendAsync();
        var firstId = Guid.NewGuid();
        var batch = fixture.Assignment.DeferredBatch!;
        var expired = batch.Calls.Single() with
        {
            ExecutionId = firstId,
            AttemptNumber = 1,
            LeaseExpiresAt = fixture.Clock.GetUtcNow().AddSeconds(3)
        };
        fixture.Revise(fixture.Assignment with { DeferredBatch = batch with { Calls = [expired] } });
        fixture.Clock.Advance(TimeSpan.FromSeconds(3));

        // Reconciliation queries persisted eligibility without waiting for a notification.
        await fixture.Executor.DrainAsync(default);
        await fixture.Executor.DrainAsync(default);

        var result = fixture.Assignment.DeferredBatch!.Calls.Single();
        Assert.IsEmpty(fixture.Invocations);
        Assert.AreEqual(firstId, result.ExecutionId);
        Assert.AreEqual(1, result.AttemptNumber);
        Assert.AreEqual("deferred_tool_outcome_uncertain", result.OutcomeCode);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task GraphStepConsumesOneDurableResultEvenWhenConfirmationIsLost(bool deferred, bool lost)
    {
        using var fixture = new Fixture();
        var step = fixture.ConfigureGraph(deferred);
        fixture.LoseConfirmation = lost;
        var payload = JsonSerializer.SerializeToElement(new
        {
            runId = step.FlowRunId,
            definitionHash = step.FlowDefinitionHash,
            step = step.StepDefinitionId,
            revisionId = (string?)null,
            agentSession = (object?)null,
            arguments = new { text = "fixture" }
        });
        Task<RuntimeAssignmentCheckpoint> Suspend(Guid id) => fixture.Execution.SuspendGraphToolAsync(
            fixture.Proof, id, fixture.CheckpointId, RuntimeDeferredToolProtocol.GraphCheckpointSchema,
            fixture.Material.Digest, payload, default);

        await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() => Suspend(Guid.NewGuid()));
        Assert.IsNull(fixture.Assignment.DeferredBatch);
        await Suspend(step.Id);
        await Suspend(step.Id);
        Assert.IsFalse(fixture.Assignment.CanRecoverGraphContinuation(fixture.Clock.GetUtcNow()));
        await fixture.Executor.DrainAsync(default);
        await fixture.Executor.DrainAsync(default);

        var settled = fixture.Assignment.DeferredBatch!.Calls.Single();
        Assert.AreEqual(step.Id, settled.StepExecutionId);
        Assert.AreEqual(step.StepDefinitionId, settled.GraphToolStep);
        Assert.AreEqual(deferred, settled.Deferred);
        Assert.IsEmpty(fixture.Assignment.Turns);
        var owner = fixture.GraphEffects.Single();
        Assert.AreEqual(settled.Id, owner.ToolCallId);
        Assert.AreEqual(settled.ExecutionId, owner.AttemptId);
        Assert.AreEqual(lost ? "deferred_tool_outcome_uncertain" : null, settled.OutcomeCode);
        Assert.AreEqual(lost ? RuntimeAssignmentState.Failed : RuntimeAssignmentState.Pending, fixture.Assignment.State);
        Assert.AreEqual(settled.OutcomeCode, fixture.Assignment.TerminationErrorCode);
        Assert.AreEqual(!lost, fixture.Assignment.CanRecoverGraphContinuation(fixture.Clock.GetUtcNow()));
        Assert.IsFalse((fixture.Assignment with { CancellationRequestedAt = fixture.Clock.GetUtcNow() })
            .CanRecoverGraphContinuation(fixture.Clock.GetUtcNow()));
        Assert.IsFalse(fixture.Assignment.CanRecoverGraphContinuation(fixture.Assignment.RunDeadline!.Value));

        var inFlight = settled with { ProtectedResult = null, OutcomeCode = null, LeaseExpiresAt = fixture.Assignment.RunDeadline };
        var expired = (fixture.Assignment with
        {
            State = RuntimeAssignmentState.Failed,
            TerminationErrorCode = "flow_run_timed_out",
            DeferredBatch = fixture.Assignment.DeferredBatch.Replace(inFlight)
        }).WithoutTerminalDeferredToolPayloads();
        Assert.AreEqual("deferred_tool_outcome_uncertain", expired.TerminationErrorCode);
        Assert.AreEqual(owner.AttemptId, expired.DeferredBatch!.Calls.Single().ExecutionId);
        Assert.IsNull(expired.DeferredBatch.Calls.Single().ProtectedArguments);
    }

    [TestMethod]
    public void GraphOutputCorrectionRecoversOnlyThePinnedActiveStepWithinItsRunBudget()
    {
        using var fixture = new Fixture();
        var step = fixture.ConfigureGraph(deferred: true) with { StepType = "agent" };
        var current = fixture.Assignment with
        {
            ExecutionMaterialVersion = RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection,
            StepExecutions = [step],
            GraphAdmission = fixture.Assignment.GraphAdmission! with { OutputCorrectionSteps = [step.StepDefinitionId] }
        };
        var now = fixture.Clock.GetUtcNow();
        Assert.IsTrue(current.CanRecoverGraphContinuation(now));
        Assert.IsFalse((current with { StepExecutions = [step with { FlowRunId = "child" }] }).CanRecoverGraphContinuation(now));
        Assert.IsFalse((current with { StepExecutions = [step with { StepDefinitionId = "another-step" }] }).CanRecoverGraphContinuation(now));
        Assert.IsFalse((current with { CancellationRequestedAt = now }).CanRecoverGraphContinuation(now));
        Assert.IsFalse(current.CanRecoverGraphContinuation(current.RunDeadline!.Value));
    }

    private sealed class Fixture : IDisposable
    {
        private StoredRuntimeWorkerAssignment stored;
        private int version;
        private readonly RuntimeAssignmentLeaseGuardRegistry leases;
        public RuntimeWorkerAssignment Assignment => stored.Value;
        public RuntimeDirectAgentExecutionMaterial Material { get; set; }
        private RuntimeRootFlowExecutionMaterial? graph;
        public List<ToolInvocationOwner> GraphEffects { get; } = [];
        public bool LoseConfirmation { get; set; }

        public RuntimeAssignmentStepExecution ConfigureGraph(bool deferred)
        {
            var step = new RuntimeAssignmentStepExecution
            {
                Id = Guid.NewGuid(),
                CommandId = Guid.NewGuid(),
                StepDefinitionId = "deliver",
                StepName = "deliver",
                StepType = "tool",
                FlowRunId = Assignment.TargetRunId,
                FlowDefinitionHash = "graph-hash",
                FlowVersion = "1",
                DefinitionPosition = 1,
                OpenedAt = Clock.GetUtcNow()
            };
            var pin = new RuntimeGraphToolPin(step.StepName, "send", Guid.NewGuid(), 2, Guid.NewGuid(), 3,
                new(deferred, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)), false);
            Revise(Assignment with
            {
                TargetKind = RuntimeAssignmentTargetKind.FlowRun,
                ExecutionMaterialVersion = RuntimeExecutionMaterialVersions.DeferredGraph,
                Turns = [],
                StepExecutions = [step],
                GraphAdmission = new(new Dictionary<string, Guid>(), [pin])
            });
            graph = new(Assignment.ExecutionMaterialId, Assignment.ExecutionMaterialVersion, Assignment.ExecutionMaterialDigest,
                Assignment.WorkspaceId, Assignment.TenantId, Material.PrincipalId, step.FlowRunId, "sample", "default",
                step.FlowVersion, step.FlowDefinitionHash, Payload, Payload, [])
            { ActiveGraphStep = step.StepName };
            return step;
        }
        public RuntimeAssignmentOwnershipProof Proof { get; }
        public RuntimeDeferredToolCall Call { get; }
        public RuntimeDeferredToolCall? Sibling { get; }
        public string CheckpointId { get; } = Guid.NewGuid().ToString("N");
        public JsonElement Payload { get; } = JsonSerializer.SerializeToElement(new { session = "fixture" });
        public ManualClock Clock { get; } = new();
        public RuntimeWorkerAssignmentService Service { get; }
        public RuntimeWorkerExecutionService Execution { get; }
        public RuntimeDeferredToolExecutor Executor { get; }
        public List<RuntimeGovernedToolRequest> Invocations { get; } = [];
        public int ValidationCalls { get; private set; }
        public int DecisionWrites { get; private set; }
        public bool ReplaySafe { get; set; }
        public Action? OnMaterialResolution { get; set; }
        public Action<RuntimeGovernedToolRequest>? OnEffect { get; set; }
        public Guid? RevokedPrincipal { get; set; }

        public Fixture(bool approval = false, bool mixed = false, bool siblingApproval = false)
        {
            var now = Clock.GetUtcNow();
            var workspace = new WorkspaceId(Guid.NewGuid());
            var attempt = new RuntimeAssignmentAttempt
            {
                Id = new(Guid.NewGuid()),
                WorkerId = new(Guid.NewGuid()),
                WorkerSessionId = new(Guid.NewGuid()),
                FencingGeneration = 1,
                AcquiredAt = now,
                LeaseExpiresAt = now.AddSeconds(45),
                LastHeartbeatAt = now,
                State = RuntimeAssignmentAttemptState.Active
            };
            var turn = new RuntimeAssignmentTurn
            {
                Id = Guid.NewGuid(),
                CommandId = Guid.NewGuid(),
                AttemptId = attempt.Id.Value,
                RunId = "fixture-run",
                ParticipantId = "agent",
                OpenedAt = now
            };
            var assignment = new RuntimeWorkerAssignment
            {
                Id = new(Guid.NewGuid()),
                WorkspaceId = workspace,
                TenantId = Guid.NewGuid(),
                TargetRunId = turn.RunId,
                RuntimeCapability = "microsoft-agent-framework",
                RuntimeCapabilityVersion = "1.0",
                ExecutionMaterialId = "fixture-material",
                ExecutionMaterialVersion = RuntimeDeferredToolProtocol.MaterialVersion,
                ExecutionMaterialDigest = "fixture-digest",
                State = RuntimeAssignmentState.Assigned,
                FencingGeneration = attempt.FencingGeneration,
                CreatedAt = now,
                UpdatedAt = now,
                RunDeadline = now.AddSeconds(17),
                Attempts = [attempt],
                Turns = [turn]
            };
            stored = new(assignment, "initial");
            Proof = new()
            {
                WorkspaceId = workspace,
                AssignmentId = assignment.Id,
                AttemptId = attempt.Id,
                WorkerId = attempt.WorkerId,
                WorkerSessionId = attempt.WorkerSessionId,
                FencingGeneration = attempt.FencingGeneration,
                OwnershipToken = "fixture"
            };
            var arguments = JsonSerializer.SerializeToElement(new { });
            var tool = new RuntimeExecutionToolMaterial("fixture-tool", default, "Fixture Tool", null, arguments,
                null, approval, null, null, null)
            {
                Uid = Guid.NewGuid(),
                Generation = 1,
                Execution = new(!approval, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30))
            };
            Call = new(tool.Id, "original-provider-call", turn.Id, turn.AttemptId, arguments);
            var agent = new RuntimeExecutionAgentMaterial("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
                "prompt-agent", "Agent", "", "", "deterministic", default, [tool]);
            if (mixed)
            {
                var deferred = tool with { Id = "deferred-sibling", RequiresApproval = siblingApproval, Execution = tool.Execution! with { Deferred = true } };
                agent = agent with { Tools = [tool, deferred] };
                Sibling = Call with { ToolId = deferred.Id, CallId = "deferred-provider-call" };
            }
            Material = new(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion, assignment.ExecutionMaterialDigest,
                workspace, assignment.TenantId, Guid.NewGuid(), turn.RunId,
                new() { Messages = [new(RuntimeMessageRole.User, "Fixture request")] }, new(), agent)
            {
                RunDeadline = assignment.RunDeadline,
                DeferredToolIds = Sibling is { } sibling ? [sibling.ToolId] : approval ? [] : [tool.Id]
            };

            var store = CreateStore();
            var materials = new Mock<IRuntimeExecutionMaterialResolver>(MockBehavior.Strict);
            materials.Setup(port => port.ResolveAsync(It.IsAny<RuntimeWorkerAssignment>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    OnMaterialResolution?.Invoke();
                    return (RuntimeExecutionMaterial?)graph ?? Material;
                });
            var operations = new Mock<IRuntimeWorkerOperationGateway>(MockBehavior.Strict);
            operations.Setup(port => port.DispatchGraphToolAsync(It.IsAny<RuntimeRootFlowExecutionMaterial>(), It.IsAny<RuntimeGraphToolPin>(),
                    It.IsAny<ToolInvocationOwner>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
                .Returns((RuntimeRootFlowExecutionMaterial _, RuntimeGraphToolPin pin, ToolInvocationOwner owner, JsonElement input, CancellationToken _) =>
                {
                    GraphEffects.Add(owner);
                    if (LoseConfirmation) throw new IOException("Confirmation unavailable");
                    return Task.FromResult(new RuntimeGovernedFlowToolResult(input, pin.ToolName, default, pin.ToolUid,
                        pin.ToolGeneration, "provider", default, "internal", "dispatch", null));
                });
            operations.Setup(port => port.ValidateDeferredToolArguments(It.IsAny<RuntimeExecutionToolMaterial>(), arguments, false))
                .Callback(() => ValidationCalls++);
            operations.Setup(port => port.CanReplayDeferredToolAsync(It.IsAny<RuntimeExecutionMaterial>(), It.IsAny<RuntimeExecutionToolMaterial>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
                .Returns(() => ValueTask.FromResult(ReplaySafe));
            operations.Setup(port => port.InvokeToolAsync(It.IsAny<RuntimeGovernedToolRequest>(), It.IsAny<CancellationToken>()))
                .Returns((RuntimeGovernedToolRequest request, CancellationToken _) =>
                {
                    Invocations.Add(request);
                    OnEffect?.Invoke(request);
                    return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { ok = true }));
                });
            var scopes = new Mock<IRuntimeRunExecutionScope>(MockBehavior.Strict);
            scopes.Setup(port => port.ValidateAsync(It.IsAny<RuntimeRunScope>(), It.IsAny<CancellationToken>()))
                .Returns((RuntimeRunScope scope, CancellationToken _) => scope.PrincipalId == RevokedPrincipal
                    ? ValueTask.FromException(new RuntimeRunValidationException("runtime_run_forbidden", "Fixture principal was revoked."))
                    : ValueTask.CompletedTask);
            var protector = new FixturePayloads();
            var availability = new RuntimeAssignmentAvailabilitySignal(Clock);
            var leaseOptions = new RuntimeWorkerLeaseOptions();
            leases = new RuntimeAssignmentLeaseGuardRegistry(Clock, leaseOptions);
            Service = new(store, Clock, leaseOptions, availability, leases);
            Execution = new(Service, materials.Object, operations.Object, leaseOptions, leases, protector, Clock,
                new RuntimeDeferredToolOptions { ApprovalTimeout = TimeSpan.FromSeconds(10) });
            Executor = new(store, materials.Object, operations.Object, protector, availability, leases, scopes.Object,
                Clock, NullLogger<RuntimeDeferredToolExecutor>.Instance);
        }

        public Task<RuntimeAssignmentCheckpoint> SuspendAsync() => Execution.SuspendForToolAsync(Proof, CheckpointId,
            RuntimeDeferredToolProtocol.CheckpointSchema, Material.Digest, Payload, Sibling is { } sibling ? [Call, sibling] : [Call], default);

        public void Dispose() => leases.Dispose();

        public void Revise(RuntimeWorkerAssignment assignment) =>
            stored = new(assignment, (++version).ToString(System.Globalization.CultureInfo.InvariantCulture));

        private IRuntimeWorkerAssignmentStore CreateStore()
        {
            var store = new Mock<IRuntimeWorkerAssignmentStore>(MockBehavior.Strict);
            store.Setup(port => port.GetExactAsync(Proof.ExecutionScopeRef, Proof.AssignmentId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => stored);
            store.Setup(port => port.ValidateOwnershipAsync(Proof, It.IsAny<byte[]>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new RuntimeAssignmentAuthorization(Assignment, Assignment.CancellationRequestedAt is not null, TimeSpan.FromSeconds(45)));
            store.Setup(port => port.GetByTargetExactAsync(Proof.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun,
                Assignment.TargetRunId, It.IsAny<CancellationToken>())).ReturnsAsync(() => stored);
            store.Setup(port => port.SuspendForToolAsync(Proof, It.IsAny<byte[]>(), It.IsAny<RuntimeAssignmentCheckpoint>(),
                It.IsAny<RuntimeDeferredToolBatch>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .Callback((RuntimeAssignmentOwnershipProof _, byte[] _, RuntimeAssignmentCheckpoint checkpoint,
                    RuntimeDeferredToolBatch batch, DateTimeOffset now, CancellationToken _) =>
                    Revise(Assignment.WithDeferredToolBatch(batch, now) with { State = RuntimeAssignmentState.WaitingForTool, Checkpoints = [checkpoint] }))
                .Returns(Task.CompletedTask);
            store.Setup(port => port.ListDueDeferredToolsAsync(It.IsAny<DateTimeOffset>(), 50, It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTimeOffset now, int _, CancellationToken _) =>
                    (IReadOnlyList<StoredRuntimeWorkerAssignment>)(Assignment.State == RuntimeAssignmentState.WaitingForTool
                        && Assignment.DeferredBatch?.Next is { } call && call.GetDispatchAt() <= now ? [stored] : []));
            store.Setup(port => port.TryResolveDeferredApprovalAsync(It.IsAny<StoredRuntimeWorkerAssignment>(),
                It.IsAny<Guid>(), It.IsAny<RuntimeDeferredToolDecision>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((StoredRuntimeWorkerAssignment supplied, Guid callId, RuntimeDeferredToolDecision decision, CancellationToken _) =>
                {
                    Assert.AreEqual(stored, supplied);
                    var batch = Assignment.DeferredBatch!;
                    var call = batch.Calls.Single(candidate => candidate.Id == callId);
                    DecisionWrites++;
                    Revise(Assignment.WithDeferredToolBatch(batch.Replace(call.ResolveApproval(decision)), decision.DecidedAt));
                    return true;
                });
            store.Setup(port => port.TryUpdateDeferredToolAsync(It.IsAny<StoredRuntimeWorkerAssignment>(),
                It.IsAny<RuntimeDeferredToolWork>(), It.IsAny<RuntimeAssignmentState>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((StoredRuntimeWorkerAssignment supplied, RuntimeDeferredToolWork call, RuntimeAssignmentState state,
                    DateTimeOffset now, CancellationToken _) =>
                {
                    Assert.AreEqual(stored, supplied);
                    var batch = Assignment.DeferredBatch!;
                    Assert.IsTrue(batch.Next!.CanUpdate(call, state, now));
                    var updated = batch.Replace(call);
                    Revise(Assignment.WithDeferredToolProgress(updated, now).WithoutTerminalDeferredToolPayloads());
                    return true;
                });
            return store.Object;
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class FixturePayloads : IRuntimeDeferredPayloadProtector
    {
        public string Protect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, JsonElement value) => value.GetRawText();
        public JsonElement Unprotect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, string value) =>
            JsonSerializer.Deserialize<JsonElement>(value);
    }
}
