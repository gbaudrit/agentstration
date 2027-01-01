using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Schemas;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ToolStartSequenceCollisionCommitsExactlyOneAttempt(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        var collision = new ConcurrentEventWriter();
        await using var fixture = await database.OpenAsync(collision);
        await fixture.CreateAssignmentAsync();
        var scope = ResourceScopeRef.Workspace(Workspace.Value);
        var manager = new RuntimeRunStateManager(fixture.Runs, fixture.Clock);
        var context = new ToolExecutionContext
        {
            OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
            WorkspaceId = Workspace,
            RunId = fixture.RunId,
            ToolId = "search",
            ToolName = "Search",
            ToolCallId = "call",
            InvocationId = "invocation"
        };
        var now = fixture.Clock.GetUtcNow();
        var competitor = Guid.NewGuid();
        collision.Append = () => fixture.Runs.AppendEventAsync(new()
        {
            ScopeRef = scope,
            RunId = fixture.RunId,
            EventId = competitor,
            Kind = RuntimeRunEventKind.ModelCallCompleted,
            ModelCall = new(competitor, "agent", null, now, true, false, false, new(1, 2, 3)),
            Timestamp = now
        }, default);
        await manager.ProjectToolCallAsync(scope, fixture.RunId, new ToolExecutionStarted(context, now), default);
        await manager.ProjectToolCallAsync(scope, fixture.RunId, new ToolExecutionCompleted(context, now, TimeSpan.Zero), default);

        var stored = await fixture.Runs.GetExactAsync(scope, fixture.RunId, default);
        Assert.AreEqual(1, stored!.Value.Status.ToolCalls.Single().Attempt);
        var metrics = await fixture.Runs.ReadMetricsExactAsync(scope, fixture.RunId, default);
        Assert.IsTrue(metrics.IsComplete);
        var winningSequence = metrics.Observations.Single(entry => entry.EventId == competitor).Sequence;
        var started = metrics.Observations.Single(entry => entry.Kind == RuntimeRunEventKind.ToolCallStarted);
        Assert.AreEqual(winningSequence + 1, started.Sequence);
        Assert.AreEqual(1, started.ToolCall!.Attempt);
        Assert.AreEqual(1, metrics.Observations.Single(entry => entry.Kind == RuntimeRunEventKind.ToolCallCompleted).ToolCall!.Attempt);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeletingAgentRunKeepsSameNamedFlowAssignmentAndMetrics(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var scope = ResourceScopeRef.Workspace(Workspace.Value);
        var claim = await fixture.ClaimRequiredAsync();
        await fixture.Service.CompleteAsync(claim.Ownership, new(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid()), default);
        var flow = await fixture.Service.CreateExactAsync(scope, null, RuntimeAssignmentTargetKind.FlowRun,
            fixture.RunId, "microsoft-agent-framework", "1.0", "1.0", "flow-material", "sha256:flow", default);
        var agent = await fixture.Runs.GetExactAsync(scope, fixture.RunId, default);
        Assert.IsNotNull(agent);
        var otherScope = agent.Value.Scope with { WorkspaceId = new(Guid.NewGuid()) };
        var other = otherScope.ScopeRef;
        await fixture.Runs.CreateAsync(agent.Value with { WorkspaceId = otherScope.WorkspaceId, Scope = otherScope }, default);
        var foreign = await fixture.Service.CreateExactAsync(other, null, RuntimeAssignmentTargetKind.RuntimeRun,
            fixture.RunId, "microsoft-agent-framework", "1.0", "1.0", "other-material", "sha256:other", default);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Runs.UpdateWithEventAsync(agent.Value, agent.ETag,
            new()
            {
                ScopeRef = other,
                RunId = fixture.RunId,
                EventId = Guid.NewGuid(),
                Kind = RuntimeRunEventKind.StatusChanged,
                Timestamp = fixture.Clock.GetUtcNow()
            }, default));
        await fixture.Runs.DeleteExactAsync(scope, fixture.RunId, agent.ETag, default);
        Assert.IsNull(await fixture.Assignments.GetExactAsync(scope, fixture.AssignmentId, default));
        Assert.IsNull(await fixture.Assignments.ReadAssignmentMetricsExactAsync(scope, RuntimeAssignmentTargetKind.RuntimeRun, fixture.RunId, default));
        Assert.IsNotNull(await fixture.Assignments.GetExactAsync(scope, flow.Value.Id, default));
        var retained = await fixture.Assignments.ReadAssignmentMetricsExactAsync(scope, RuntimeAssignmentTargetKind.FlowRun, fixture.RunId, default);
        Assert.AreEqual(flow.Value.Id, retained!.Id);
        Assert.IsNotNull(await fixture.Assignments.GetExactAsync(other, foreign.Value.Id, default));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RejectedToolArgumentsAreProjectedToTheFailedRun(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        const string code = "tool_argument_unknown";
        var failure = RuntimeToolInputFailure.Create(code, "query-documents", "$.request");

        await fixture.Service.CompleteAsync(claim.Ownership,
            new(RuntimeAssignmentTerminalOutcome.Failed, Guid.NewGuid(), ErrorCode: code,
                ErrorDetails: JsonSerializer.Serialize(failure)), default);

        var run = (await fixture.Runs.GetAsync(Workspace, fixture.RunId, default))!.Value;
        Assert.AreEqual(RuntimeRunState.Failed, run.Status.State);
        Assert.AreEqual(failure, run.Status.ContractFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DirectRunFailureDiscardsFreeFormWorkerDiagnostics(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        const string omitted = "worker_submitted_response";
        const string code = "data_contract_violation";
        var failure = new DataContractFailure("agent-output", "flow:" + omitted, "$." + omitted,
            "json_schema_instance_type", omitted, omitted, fixture.RunId, "agent", code)
        {
            Limit = new("characters", 8, Maximum: 4, Setting: omitted)
        };

        var completed = await fixture.Service.CompleteAsync(claim.Ownership,
            new(RuntimeAssignmentTerminalOutcome.Failed, Guid.NewGuid(), Error: omitted, ErrorCode: code,
                ErrorDetails: JsonSerializer.Serialize(failure)), default);

        var run = (await fixture.Runs.GetAsync(Workspace, fixture.RunId, default))!.Value;
        Assert.AreEqual(RuntimeRunState.Failed, run.Status.State);
        Assert.AreEqual(code, run.Status.ErrorCode);
        Assert.AreEqual(new DataContractFailure("agent-output", "agent:output", "$", "json_schema_instance_type",
            "value matching the Agent output contract", "invalid", fixture.RunId, "agent", code), run.Status.ContractFailure);
        Assert.DoesNotContain(omitted, JsonSerializer.Serialize(run.Status));
        Assert.DoesNotContain(omitted, JsonSerializer.Serialize(completed.Assignment.CurrentAttempt));
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public async Task InvalidAgentJsonDiagnosticIsProjectedOnlyToItsOwnRun(bool postgres, bool matchingRun)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        const string code = "data_contract_json_invalid";
        var failure = DataContracts.Failure(code, "agent-output", "agent:default/agent@1/output", "$",
            "json_syntax", "valid JSON", "invalid JSON text", matchingRun ? fixture.RunId : "another-run", "agent").Failure;

        await fixture.Service.CompleteAsync(claim.Ownership,
            new(RuntimeAssignmentTerminalOutcome.Failed, Guid.NewGuid(), ErrorCode: code,
                ErrorDetails: JsonSerializer.Serialize(failure)), default);

        var run = (await fixture.Runs.GetAsync(Workspace, fixture.RunId, default))!.Value;
        Assert.AreEqual(RuntimeRunState.Failed, run.Status.State);
        Assert.AreEqual(code, run.Status.ErrorCode);
        var expected = matchingRun ? failure with { Origin = "agent:output" } : null;
        Assert.AreEqual(expected, run.Status.ContractFailure);
    }

    [TestMethod]
    [DataRow(false, RuntimeAssignmentTerminalOutcome.Succeeded, RuntimeRunState.Succeeded)]
    [DataRow(false, RuntimeAssignmentTerminalOutcome.Failed, RuntimeRunState.Failed)]
    [DataRow(true, RuntimeAssignmentTerminalOutcome.Succeeded, RuntimeRunState.Succeeded)]
    [DataRow(true, RuntimeAssignmentTerminalOutcome.Failed, RuntimeRunState.Failed)]
    public async Task DeferredCheckpointAndResultSurviveRestartUntilRunCompletes(
        bool postgres, RuntimeAssignmentTerminalOutcome outcome, RuntimeRunState expectedRunState)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        ClaimedRuntimeWorkerAssignment initial;
        RuntimeDeferredToolWork work;
        string runId;
        await using (var first = await database.OpenAsync())
        {
            await first.CreateAssignmentAsync();
            initial = await first.ClaimRequiredAsync();
            runId = first.RunId;
            var publishedAt = first.Clock.GetUtcNow();
            work = new(Guid.NewGuid(), "checkpoint", "tool", Guid.NewGuid(), 1, "original-call",
                Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", publishedAt);
            var checkpoint = new RuntimeAssignmentCheckpoint(work.CheckpointId, RuntimeDeferredToolProtocol.CheckpointSchema,
                initial.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("protected-session"), publishedAt);
            var otherScope = initial.Ownership with { WorkspaceId = new WorkspaceId(Guid.NewGuid()), ScopeRef = null };
            await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
                first.Service.SuspendForToolAsync(otherScope, checkpoint, new(work.Id, work.CheckpointId, [work]), default));
            await first.Service.StoreCheckpointAsync(initial.Ownership, "other-checkpoint", "other-schema",
                initial.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("other-state"), default);
            await first.Service.SuspendForToolAsync(initial.Ownership, checkpoint, new(work.Id, work.CheckpointId, [work]), default);
            var waiting = (await first.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!.Value;
            Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State);
            Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, waiting.CurrentAttempt!.State);
            Assert.AreEqual(work.Id, waiting.DeferredBatch!.Calls.Single().Id);
            Assert.AreEqual(RuntimeRunState.WaitingForTool, (await first.Runs.GetAsync(Workspace, runId, default))!.Value.Status.State);
            await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => first.Service.AuthorizeAsync(initial.Ownership, default));
            Assert.IsNull(await first.ClaimAsync(initial.Ownership.WorkerId.Value, initial.Ownership.WorkerSessionId.Value));
        }

        var collision = new ConcurrentEventWriter();
        await using var restarted = await database.OpenAsync(collision);
        var stored = (await restarted.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;
        Assert.AreEqual(work.CallId, stored.Value.DeferredBatch!.Calls.Single().CallId);
        Assert.IsTrue(stored.Value.Checkpoints.Any(value => value.CheckpointId == work.CheckpointId));
        var now = restarted.Clock.GetUtcNow();
        var claimed = work with { ExecutionId = Guid.NewGuid(), AttemptNumber = 1, DeadlineAt = work.GetToolDeadline(now), LeaseExpiresAt = now.AddMinutes(1) };
        Assert.IsTrue(await restarted.Assignments.TryUpdateDeferredToolAsync(stored, claimed,
            RuntimeAssignmentState.WaitingForTool, now, default));
        var locked = (await restarted.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;
        var completed = claimed with { ProtectedResult = "protected-result", LeaseExpiresAt = null };
        Assert.IsFalse(await restarted.Assignments.TryUpdateDeferredToolAsync(locked, completed with { ExecutionId = Guid.NewGuid() },
            RuntimeAssignmentState.Pending, now, default));
        // Win the same journal sequence between staging the deferred result and committing it.
        // Test a conflict on both the journal and the sparse measurement key.
        var competingId = Guid.NewGuid();
        collision.Append = () => restarted.Runs.AppendEventAsync(new()
        {
            RunId = runId,
            ScopeRef = initial.Assignment.ExecutionScopeRef,
            EventId = competingId,
            Timestamp = now,
            Kind = outcome == RuntimeAssignmentTerminalOutcome.Succeeded
                ? RuntimeRunEventKind.ResponseDelta : RuntimeRunEventKind.ModelCallCompleted,
            ModelCall = outcome == RuntimeAssignmentTerminalOutcome.Succeeded ? null
                : new(competingId, "agent", null, now, true, false, false, new(1, 2, 3))
        }, default);
        Assert.IsTrue(await restarted.Assignments.TryUpdateDeferredToolAsync(locked, completed, RuntimeAssignmentState.Pending, now, default));
        Assert.IsFalse(await restarted.Assignments.TryUpdateDeferredToolAsync(locked, completed, RuntimeAssignmentState.Pending, now, default));
        var resumed = await restarted.ClaimRequiredAsync();
        Assert.AreEqual(initial.Assignment.TargetRunId, resumed.Assignment.TargetRunId);
        Assert.AreNotEqual(initial.Ownership.WorkerId, resumed.Ownership.WorkerId);
        Assert.AreNotEqual(initial.Ownership.AttemptId, resumed.Ownership.AttemptId);
        Assert.AreEqual("protected-arguments", resumed.Assignment.DeferredBatch!.Calls.Single().ProtectedArguments);
        Assert.AreEqual("protected-result", resumed.Assignment.DeferredBatch!.Calls.Single().ProtectedResult);
        Assert.AreEqual(work.CallId, resumed.Assignment.DeferredBatch!.Calls.Single().CallId);
        var checkpointForResume = await restarted.Service.GetCheckpointAsync(resumed.Ownership, work.CheckpointId, default);
        Assert.IsNotNull(checkpointForResume);
        Assert.AreEqual("protected-session", checkpointForResume.Payload.GetString());
        Assert.AreEqual(RuntimeRunState.Running, (await restarted.Runs.GetAsync(Workspace, runId, default))!.Value.Status.State);

        var turn = await restarted.Service.OpenTurnAsync(resumed.Ownership, runId, null, "agent", default);
        var trace = new RuntimeAssignmentExecutionEvent
        {
            EventId = Guid.NewGuid(),
            AttemptEventSequence = 1,
            OccurredAt = now,
            Kind = "TurnStarted",
            RunId = runId,
            TurnId = turn.Id,
            TurnAttemptId = turn.AttemptId
        };
        await restarted.Service.AppendEventsAsync(resumed.Ownership, [trace], default);
        var command = new RuntimeAssignmentTerminalCommand(outcome, Guid.NewGuid(),
            outcome == RuntimeAssignmentTerminalOutcome.Succeeded ? "answer" : null);
        var terminal = await restarted.Service.CompleteAsync(resumed.Ownership, command, default);
        Assert.AreEqual(expectedRunState, terminal.RunState);
        Assert.IsNull(terminal.Assignment.DeferredBatch!.Calls.Single().ProtectedResult);

        var history = (await restarted.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!.Value;
        AssertDeferredPayloadsRemoved(work, history);
        Assert.AreEqual("other-checkpoint", history.Checkpoints.Single().CheckpointId);
        Assert.HasCount(2, history.Attempts);
        Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, history.Attempts[0].State);
        Assert.AreEqual(resumed.Ownership.AttemptId, history.Attempts[1].Id);
        Assert.AreEqual(turn.Id, history.Turns.Single().Id);
        Assert.AreEqual(trace.EventId, history.ExecutionEvents.Single().EventId);
        var run = (await restarted.Runs.GetAsync(Workspace, runId, default))!.Value;
        Assert.AreEqual(expectedRunState, run.Status.State);
        Assert.AreEqual(command.Response, run.Status.Response);
        var events = await restarted.Runs.ListEventsAsync(Workspace, runId, 0, default);
        var metrics = await restarted.Runs.ReadMetricsExactAsync(run.ExecutionScopeRef, runId, default);
        Assert.IsTrue(metrics.IsComplete);
        var competing = events.Single(entry => entry.EventId == competingId);
        var publication = metrics.Observations.Single(entry => entry.DeferredTool?.CallNumber == 1);
        Assert.AreEqual(competing.Sequence + 1, publication.Sequence);
        Assert.AreEqual(work.Id, publication.EventId);
        Assert.AreEqual(claimed.ExecutionId, publication.DeferredTool!.ExecutionId);
        Assert.AreEqual(RuntimeToolCallIdentity.FromModelCallId(work.CallId), publication.DeferredTool.ModelToolCallId);
        var summary = await restarted.Assignments.ReadAssignmentMetricsExactAsync(run.ExecutionScopeRef,
            RuntimeAssignmentTargetKind.RuntimeRun, runId, default);
        Assert.IsNotNull(summary);
        Assert.AreEqual(1, summary.Suspensions);
        Assert.AreEqual(claimed.ExecutionId, summary.DeferredBatch!.Calls.Single().ExecutionId);
        Assert.DoesNotContain("protected-", JsonSerializer.Serialize(summary));
        var deferred = metrics.Observations.Where(entry => entry.DeferredTool is not null).ToArray();
        Assert.HasCount(3, deferred); // Suspension, publication and resumption.
        CollectionAssert.AreEqual(events.Where(entry => entry.DeferredTool is not null).Select(entry => entry.DeferredTool).ToArray(),
            deferred.Select(entry => entry.DeferredTool).ToArray());
        Assert.DoesNotContain("protected-", JsonSerializer.Serialize(metrics));
        Assert.IsTrue(events.Any(value => value.EventId == command.EventId && value.Kind == RuntimeRunEventKind.RunCompleted));
    }

    [TestMethod]
    [DataRow(false, RuntimeAssignmentState.WaitingForTool)]
    [DataRow(false, RuntimeAssignmentState.Pending)]
    [DataRow(false, RuntimeAssignmentState.Assigned)]
    [DataRow(true, RuntimeAssignmentState.WaitingForTool)]
    [DataRow(true, RuntimeAssignmentState.Pending)]
    [DataRow(true, RuntimeAssignmentState.Assigned)]
    public async Task CancellingDeferredRunRemovesPayloadsAndRejectsLateToolResult(bool postgres, RuntimeAssignmentState state)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var initial = await fixture.ClaimRequiredAsync();
        var now = fixture.Clock.GetUtcNow();
        var work = new RuntimeDeferredToolWork(Guid.NewGuid(), "checkpoint", "tool", Guid.NewGuid(), 1, "original-call",
            Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", now);
        var checkpoint = new RuntimeAssignmentCheckpoint(work.CheckpointId, RuntimeDeferredToolProtocol.CheckpointSchema,
            initial.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("protected-session"), now);
        await fixture.Service.SuspendForToolAsync(initial.Ownership, checkpoint, new(work.Id, work.CheckpointId, [work]), default);
        var waiting = (await fixture.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;
        var claimed = work with { ExecutionId = Guid.NewGuid(), AttemptNumber = 1, DeadlineAt = work.GetToolDeadline(now), LeaseExpiresAt = now.AddMinutes(1) };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(waiting, claimed, RuntimeAssignmentState.WaitingForTool, now, default));
        var leased = (await fixture.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;
        var completed = claimed with { ProtectedResult = "protected-result", LeaseExpiresAt = null };
        if (state != RuntimeAssignmentState.WaitingForTool)
            Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(leased, completed, RuntimeAssignmentState.Pending, now, default));
        if (state == RuntimeAssignmentState.Assigned)
            await fixture.ClaimRequiredAsync();

        var beforeCancellation = (await fixture.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!.Value;
        Assert.AreEqual(state, beforeCancellation.State);
        await fixture.Service.RequestCancellationAsync(Workspace, initial.Assignment.Id, default);

        Assert.AreEqual(RuntimeRunState.Cancelled, (await fixture.Runs.GetAsync(Workspace, fixture.RunId, default))!.Value.Status.State);
        Assert.IsFalse(await fixture.Assignments.TryUpdateDeferredToolAsync(leased, completed, RuntimeAssignmentState.Pending, now, default));
        var history = (await fixture.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!.Value;
        Assert.AreEqual(state == RuntimeAssignmentState.Assigned ? RuntimeAssignmentState.Assigned : RuntimeAssignmentState.Cancelled, history.State);
        AssertDeferredPayloadsRemoved(work, history);
        CollectionAssert.AreEqual(beforeCancellation.Attempts.ToArray(), history.Attempts.ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeferredBatchRemainsWaitingUntilItsLastDurableResult(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var initial = await fixture.ClaimRequiredAsync();
        var now = fixture.Clock.GetUtcNow();
        var batchId = Guid.NewGuid();
        var checkpointId = batchId.ToString("N");
        var checkpoint = new RuntimeAssignmentCheckpoint(checkpointId, RuntimeDeferredToolProtocol.CheckpointSchema,
            initial.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("protected-session"), now);
        var first = new RuntimeDeferredToolWork(Guid.NewGuid(), checkpointId, "tool", Guid.NewGuid(), 1, "first",
            Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", now);
        var second = first with { Id = Guid.NewGuid(), CallId = "second" };
        await fixture.Service.SuspendForToolAsync(initial.Ownership, checkpoint, new(batchId, checkpointId, [first, second]), default);
        async Task<StoredRuntimeWorkerAssignment> ReadAsync() =>
            (await fixture.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;

        var waiting = await ReadAsync();
        var claimedSecond = second with { ExecutionId = Guid.NewGuid(), AttemptNumber = 1, DeadlineAt = second.GetToolDeadline(now), LeaseExpiresAt = now.AddMinutes(1) };
        Assert.IsFalse(await fixture.Assignments.TryUpdateDeferredToolAsync(waiting, claimedSecond,
            RuntimeAssignmentState.WaitingForTool, now, default));
        var claimedFirst = first with { ExecutionId = Guid.NewGuid(), AttemptNumber = 1, DeadlineAt = first.GetToolDeadline(now), LeaseExpiresAt = now.AddMinutes(1) };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(waiting, claimedFirst,
            RuntimeAssignmentState.WaitingForTool, now, default));
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(await ReadAsync(),
            claimedFirst with { ProtectedResult = "result-one", LeaseExpiresAt = null }, RuntimeAssignmentState.Pending, now, default));
        Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, (await ReadAsync()).Value.State);
        Assert.IsNull(await fixture.ClaimAsync(initial.Ownership.WorkerId.Value, initial.Ownership.WorkerSessionId.Value));

        await using var restarted = await database.OpenAsync();
        var reloaded = (await restarted.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;
        Assert.AreEqual("result-one", reloaded.Value.DeferredBatch?.Calls[0].ProtectedResult);
        Assert.IsTrue(await restarted.Assignments.TryUpdateDeferredToolAsync(reloaded, claimedSecond,
            RuntimeAssignmentState.WaitingForTool, now, default));
        reloaded = (await restarted.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;
        Assert.IsTrue(await restarted.Assignments.TryUpdateDeferredToolAsync(reloaded,
            claimedSecond with { ProtectedResult = "result-two", LeaseExpiresAt = null }, RuntimeAssignmentState.Pending, now, default));
        var resumed = await restarted.ClaimRequiredAsync();
        Assert.AreEqual(initial.Assignment.Id, resumed.Assignment.Id);
        CollectionAssert.AreEqual(new[] { "result-one", "result-two" },
            resumed.Assignment.DeferredBatch!.Calls.Select(call => call.ProtectedResult).ToArray());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task DeferredResultOrRetrySurvivesAConcurrentSiblingApproval(bool postgres, bool retry)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var initial = await fixture.ClaimRequiredAsync();
        var now = fixture.Clock.GetUtcNow();
        var batchId = Guid.NewGuid();
        var checkpointId = batchId.ToString("N");
        var checkpoint = new RuntimeAssignmentCheckpoint(checkpointId, RuntimeDeferredToolProtocol.CheckpointSchema,
            initial.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("protected-session"), now);
        var first = new RuntimeDeferredToolWork(Guid.NewGuid(), checkpointId, "tool", Guid.NewGuid(), 1, "first",
            Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", now);
        first = first with { ReplaySafe = retry, TechnicalRetry = new() { MaximumRetries = 1 } };
        var second = first with
        {
            Id = Guid.NewGuid(),
            CallId = "second",
            Approval = new(now.AddMinutes(2)),
            TotalTimeout = TimeSpan.FromSeconds(30),
            ApprovalRunDeadlineAt = now.AddMinutes(1)
        };
        await fixture.Service.SuspendForToolAsync(initial.Ownership, checkpoint, new(batchId, checkpointId, [first, second]), default);
        async Task<StoredRuntimeWorkerAssignment> ReadAsync() =>
            (await fixture.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;

        var claimed = first with { ExecutionId = Guid.NewGuid(), AttemptNumber = 1, DeadlineAt = first.GetToolDeadline(now), LeaseExpiresAt = now.AddMinutes(1) };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(await ReadAsync(), claimed,
            RuntimeAssignmentState.WaitingForTool, now, default));
        var invocationSnapshot = await ReadAsync();
        var decision = new RuntimeDeferredToolDecision(true, Guid.NewGuid(), now);
        Assert.IsTrue(await fixture.Assignments.TryResolveDeferredApprovalAsync(invocationSnapshot, second.Id, decision, default));
        Assert.AreNotEqual(invocationSnapshot.ETag, (await ReadAsync()).ETag);
        if (retry)
        {
            var scheduled = claimed.ScheduleRetry(now);
            Assert.IsNotNull(scheduled);
            Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(invocationSnapshot, scheduled,
                RuntimeAssignmentState.WaitingForTool, now, default));
            var state = await ReadAsync();
            Assert.AreEqual(decision, state.Value.DeferredBatch!.Calls[1].Approval?.Decision);
            var secondAttempt = scheduled with { AttemptNumber = 2, ExecutionId = Guid.NewGuid(), LeaseExpiresAt = now.AddMinutes(1) };
            Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(state, secondAttempt,
                RuntimeAssignmentState.WaitingForTool, now, default));
            Assert.IsFalse(await fixture.Assignments.TryUpdateDeferredToolAsync(invocationSnapshot, scheduled,
                RuntimeAssignmentState.WaitingForTool, now, default));
            return;
        }

        var completion = claimed with { ProtectedResult = "result-one", LeaseExpiresAt = null };

        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(invocationSnapshot, completion,
            RuntimeAssignmentState.Pending, now, default));
        Assert.IsFalse(await fixture.Assignments.TryUpdateDeferredToolAsync(invocationSnapshot, completion,
            RuntimeAssignmentState.Pending, now, default));
        var saved = (await ReadAsync()).Value;
        Assert.AreEqual("result-one", saved.DeferredBatch!.Calls[0].ProtectedResult);
        Assert.AreEqual(1, saved.DeferredBatch.Calls[0].AttemptNumber);
        var approved = saved.DeferredBatch.Next!;
        Assert.AreEqual(decision, approved.Approval?.Decision);
        Assert.IsNull(approved.DeadlineAt);
        Assert.AreEqual(now.AddSeconds(50), approved.GetToolDeadline(now.AddSeconds(20)));
        Assert.IsTrue(approved.IsEligibleForAttempt(now.AddSeconds(30)));
        Assert.AreEqual(TimeSpan.Zero, saved.GetApprovalWaitDuration(now));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeferredDispatchSelectsDueWorkBeforeTheLimitAfterRestart(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        var now = fixture.Clock.GetUtcNow();
        var leased = await SuspendAsync("abandoned", work => work with
        { ExecutionId = Guid.NewGuid(), LeaseExpiresAt = now.AddSeconds(3), AttemptNumber = 1, ReplaySafe = true });
        for (var index = 0; index < 55; index++)
        {
            var pendingApproval = index % 2 == 0;
            await SuspendAsync($"waiting-{index}", work => pendingApproval
                ? work with { Approval = new(now.AddMinutes(2)) }
                : work with { AvailableAt = now.AddMinutes(1) });
        }

        // The oldest eligible call was created last, behind more rows than the page size.
        var suspended = await PrepareSuspensionAsync(fixture);
        await suspended.SendAsync(default);
        var older = suspended.Proof.AssignmentId;
        await using var restarted = await database.OpenAsync();
        restarted.Clock.Advance(fixture.Clock.GetUtcNow() - restarted.Clock.GetUtcNow());
        var due = await restarted.Assignments.ListDueDeferredToolsAsync(restarted.Clock.GetUtcNow(), 50, default);
        Assert.AreEqual(older, due.Single().Value.Id);
        var later = await restarted.Assignments.ListDueDeferredToolsAsync(now.AddSeconds(3), 2, default);
        CollectionAssert.AreEqual(new[] { older, leased }, later.Select(assignment => assignment.Value.Id).ToArray());
        var expiredApprovals = await restarted.Assignments.ListDueDeferredToolsAsync(now.AddMinutes(2), 500, default);
        Assert.HasCount(57, expiredApprovals);

        restarted.Operations.DeferredResponse = _ => JsonSerializer.SerializeToElement(new { answer = 42 });
        var scopes = new ControlledExecutionScope((_, _) => ValueTask.CompletedTask);
        await DeferredExecutor(restarted, suspended.Materials, scopes).DrainAsync(default);
        Assert.AreEqual(1, restarted.Operations.ToolInvocations);
        var resumed = await restarted.ClaimRequiredAsync();
        Assert.AreEqual(older, resumed.Assignment.Id);
        Assert.AreEqual(suspended.Call.CallId, resumed.Assignment.DeferredBatch!.Calls.Single().CallId);

        async Task<RuntimeAssignmentId> SuspendAsync(string label, Func<RuntimeDeferredToolWork, RuntimeDeferredToolWork> configure)
        {
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
            await fixture.CreateAssignmentAsync(label);
            var claim = await fixture.ClaimRequiredAsync();
            var batchId = Guid.NewGuid();
            var checkpointId = batchId.ToString("N");
            var timestamp = fixture.Clock.GetUtcNow();
            var checkpoint = new RuntimeAssignmentCheckpoint(checkpointId, RuntimeDeferredToolProtocol.CheckpointSchema,
                claim.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("protected-session"), timestamp);
            var work = configure(new(Guid.NewGuid(), checkpointId, "tool", Guid.NewGuid(), 1, label,
                Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", timestamp));
            await fixture.Service.SuspendForToolAsync(claim.Ownership, checkpoint, new(batchId, checkpointId, [work]), default);
            return claim.Assignment.Id;
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ExpiredDeferredAttemptCannotBeReclaimed(bool postgres, bool safe)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var initial = await fixture.ClaimRequiredAsync();
        var now = fixture.Clock.GetUtcNow();
        var batchId = Guid.NewGuid();
        var checkpointId = batchId.ToString("N");
        var checkpoint = new RuntimeAssignmentCheckpoint(checkpointId, RuntimeDeferredToolProtocol.CheckpointSchema,
            initial.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("protected-session"), now);
        var work = new RuntimeDeferredToolWork(Guid.NewGuid(), checkpointId, "tool", Guid.NewGuid(), 1, "call",
            Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", now)
        { ReplaySafe = safe, DeadlineAt = now.AddMinutes(3) };
        await fixture.Service.SuspendForToolAsync(initial.Ownership, checkpoint, new(batchId, checkpointId, [work]), default);
        async Task<StoredRuntimeWorkerAssignment> ReadAsync() =>
            (await fixture.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;
        var first = work with { ExecutionId = Guid.NewGuid(), AttemptNumber = 1, DeadlineAt = work.GetToolDeadline(now), LeaseExpiresAt = now.AddMinutes(1) };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(await ReadAsync(), first,
            RuntimeAssignmentState.WaitingForTool, now, default));
        var expiredAt = now.AddMinutes(1);
        var expired = await ReadAsync();
        Assert.IsFalse(await fixture.Assignments.TryUpdateDeferredToolAsync(expired,
            first with { ProtectedResult = "late-result", LeaseExpiresAt = null }, RuntimeAssignmentState.Pending, expiredAt, default));

        var retry = first with { ExecutionId = Guid.NewGuid(), AttemptNumber = 2, LeaseExpiresAt = now.AddMinutes(2) };
        Assert.IsFalse(await fixture.Assignments.TryUpdateDeferredToolAsync(expired, retry,
            RuntimeAssignmentState.WaitingForTool, expiredAt, default));
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(expired,
            first with { ProtectedResult = "outcome-uncertain", LeaseExpiresAt = null, ExpiredWithoutResult = true },
            RuntimeAssignmentState.Pending, expiredAt, default));
        Assert.AreEqual(RuntimeAssignmentState.Pending, (await ReadAsync()).Value.State);
    }

    [TestMethod]
    [DataRow(false, RuntimeAssignmentState.Pending)]
    [DataRow(false, RuntimeAssignmentState.Assigned)]
    [DataRow(false, RuntimeAssignmentState.WaitingForTool)]
    [DataRow(true, RuntimeAssignmentState.Pending)]
    [DataRow(true, RuntimeAssignmentState.Assigned)]
    [DataRow(true, RuntimeAssignmentState.WaitingForTool)]
    public async Task AbsoluteRunDeadlineExpiresQueuedActiveAndSuspendedRuns(bool postgres, RuntimeAssignmentState phase)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        var now = fixture.Clock.GetUtcNow();
        var deadline = now.AddSeconds(6);
        await fixture.CreateAssignmentAsync(runDeadline: deadline);
        ClaimedRuntimeWorkerAssignment? claim = null;
        fixture.Clock.Advance(TimeSpan.FromSeconds(4));
        if (phase != RuntimeAssignmentState.Pending)
            claim = await fixture.ClaimRequiredAsync();
        if (phase == RuntimeAssignmentState.WaitingForTool)
        {
            var id = Guid.NewGuid();
            var checkpoint = new RuntimeAssignmentCheckpoint(id.ToString("N"), RuntimeDeferredToolProtocol.CheckpointSchema,
                claim!.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("protected-session"), now);
            var work = new RuntimeDeferredToolWork(Guid.NewGuid(), checkpoint.CheckpointId, "tool", Guid.NewGuid(), 1, "call",
                Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", now)
            { AvailableAt = deadline.AddMinutes(10) };
            await fixture.Service.SuspendForToolAsync(claim.Ownership, checkpoint, new(id, checkpoint.CheckpointId, [work]), default);
        }

        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        if (phase == RuntimeAssignmentState.Assigned)
            await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => fixture.Service.AuthorizeAsync(claim!.Ownership, default));
        Assert.IsNull(await fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));
        var expired = (await fixture.Service.ExpireLeasesAsync(20, default)).Single();
        Assert.AreEqual(RuntimeRunState.TimedOut, expired.RunState);
        Assert.AreEqual(deadline, expired.Assignment.RunDeadline);
        Assert.AreEqual(phase == RuntimeAssignmentState.Pending ? 0 : 1, expired.Assignment.Attempts.Count);
        Assert.IsTrue(expired.Assignment.Checkpoints.Count == 0);
        Assert.AreEqual(RuntimeRunState.TimedOut, (await fixture.Runs.GetAsync(Workspace, fixture.RunId, default))!.Value.Status.State);
        Assert.IsEmpty(await fixture.Service.ExpireLeasesAsync(20, default));
    }

    [TestMethod]
    [DataRow(false, "cancel-before-creation")]
    [DataRow(false, "cancel-before-completion")]
    [DataRow(false, "cancel-before-publication")]
    [DataRow(false, "expire-before-creation")]
    [DataRow(false, "expire-before-completion")]
    [DataRow(false, "expire-before-publication")]
    [DataRow(false, "cancel-before-reaper-restart")]
    [DataRow(true, "cancel-before-creation")]
    [DataRow(true, "cancel-before-completion")]
    [DataRow(true, "cancel-before-publication")]
    [DataRow(true, "expire-before-creation")]
    [DataRow(true, "expire-before-completion")]
    [DataRow(true, "expire-before-publication")]
    [DataRow(true, "cancel-before-reaper-restart")]
    public async Task OwnedFlowHonorsItsParentInvocation(bool postgres, string scenario)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var parent = await fixture.ClaimRequiredAsync();
        var now = fixture.Clock.GetUtcNow();
        var id = Guid.NewGuid();
        var checkpoint = new RuntimeAssignmentCheckpoint(id.ToString("N"), RuntimeDeferredToolProtocol.CheckpointSchema,
            parent.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("protected-session"), now);
        var work = new RuntimeDeferredToolWork(Guid.NewGuid(), checkpoint.CheckpointId, "tool", Guid.NewGuid(), 1, "call",
            Guid.NewGuid(), Guid.NewGuid(), "protected-arguments", now);
        await fixture.Service.SuspendForToolAsync(parent.Ownership, checkpoint, new(id, checkpoint.CheckpointId, [work]), default);
        var waiting = (await fixture.Assignments.GetAsync(Workspace, parent.Assignment.Id, default))!;
        var effect = Guid.NewGuid();
        var invocation = work with { ExecutionId = effect, AttemptNumber = 1, DeadlineAt = work.GetToolDeadline(now), LeaseExpiresAt = now.AddMinutes(1) };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(waiting, invocation,
            RuntimeAssignmentState.WaitingForTool, now, default));
        var invoker = (await fixture.Assignments.GetAsync(Workspace, parent.Assignment.Id, default))!;
        var owner = new ToolInvocationOwner(parent.Assignment.ExecutionScopeRef, parent.Assignment.Id.Value, work.Id, effect, now.AddMinutes(1));
        if (scenario == "cancel-before-creation") await fixture.Service.RequestCancellationAsync(Workspace, parent.Assignment.Id, default);
        if (scenario == "expire-before-creation") fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        var child = await fixture.Service.CreateExactAsync(parent.Assignment.ExecutionScopeRef, null, RuntimeAssignmentTargetKind.FlowRun,
            $"flowrun-root-{work.Id:N}", "microsoft-agent-framework", "1.0", "1.0", "child-material", "sha256:child", default,
            invocationOwner: owner);
        Assert.AreEqual(owner.ExpiresAt, child.Value.RunDeadline);
        if (scenario is "cancel-before-creation" or "expire-before-creation")
        {
            var expired = scenario == "expire-before-creation";
            Assert.IsNull(await fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));
            await using var restarted = await database.OpenAsync();
            if (expired) restarted.Clock.Advance(TimeSpan.FromMinutes(1));
            var ended = (await restarted.Service.ExpireLeasesAsync(20, default)).Single();
            Assert.AreEqual(child.Value.Id, ended.Assignment.Id);
            Assert.AreEqual(expired ? RuntimeRunState.TimedOut : RuntimeRunState.Cancelled, ended.RunState);
            Assert.IsEmpty(ended.Assignment.Attempts);
            return;
        }

        var childClaim = await fixture.ClaimRequiredAsync();
        var outcome = new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid(), "child output");
        if (scenario is "expire-before-completion" or "cancel-before-reaper-restart")
        {
            var cancelledBeforeDeadline = scenario == "cancel-before-reaper-restart";
            if (cancelledBeforeDeadline) await fixture.Service.RequestCancellationAsync(Workspace, parent.Assignment.Id, default);
            await using var restarted = await database.OpenAsync();
            restarted.Clock.Advance(TimeSpan.FromMinutes(1));
            await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => restarted.Service.CompleteAsync(childClaim.Ownership, outcome, default));
            var ended = (await restarted.Service.ExpireLeasesAsync(20, default)).Single();
            Assert.AreEqual(child.Value.Id, ended.Assignment.Id);
            Assert.AreEqual(cancelledBeforeDeadline ? RuntimeRunState.Cancelled : RuntimeRunState.TimedOut, ended.RunState);
            return;
        }
        if (scenario is "cancel-before-publication" or "expire-before-publication")
        {
            var completed = await fixture.Service.CompleteAsync(childClaim.Ownership, outcome, default);
            Assert.AreEqual(RuntimeRunState.Succeeded, completed.RunState);
            if (scenario == "expire-before-publication") fixture.Clock.Advance(TimeSpan.FromMinutes(1));
            else await fixture.Service.RequestCancellationAsync(Workspace, parent.Assignment.Id, default);
            Assert.IsFalse(await fixture.Assignments.TryUpdateDeferredToolAsync(invoker,
                invocation with { ProtectedResult = "result", LeaseExpiresAt = null }, RuntimeAssignmentState.Pending,
                fixture.Clock.GetUtcNow(), default));
            var retained = await fixture.Assignments.GetAsync(Workspace, child.Value.Id, default);
            Assert.AreEqual(RuntimeAssignmentState.Succeeded, retained!.Value.State);
            return;
        }
        await fixture.Service.RequestCancellationAsync(Workspace, parent.Assignment.Id, default);
        await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => fixture.Service.AuthorizeAsync(childClaim.Ownership, default));
        var cancelled = await fixture.Service.CompleteAsync(childClaim.Ownership, outcome, default);
        Assert.AreEqual(RuntimeRunState.Cancelled, cancelled.RunState);
    }

    private sealed class ConcurrentEventWriter : SaveChangesInterceptor
    {
        public Func<Task>? Append { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Append is { } append && eventData.Context!.ChangeTracker.Entries()
                .Any(entry => entry.State == EntityState.Added && entry.Metadata.GetTableName() == "RuntimeRunEvents"))
            {
                Append = null;
                await append();
            }

            return result;
        }
    }

    private sealed class DeferredTestDatabase(string address, string? server = null) : IAsyncDisposable
    {
        public static async Task<DeferredTestDatabase> CreateAsync(bool postgres)
        {
            if (!postgres) return new(Path.Combine(Path.GetTempPath(), $"agentstration-deferred-assignment-{Guid.NewGuid():N}.db"));
            var connectionString = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES");
            if (string.IsNullOrWhiteSpace(connectionString))
                Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");

            var databaseName = $"deferred_assignment_{Guid.NewGuid():N}";
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
            await command.ExecuteNonQueryAsync();
            return new(databaseName, connectionString);
        }

        public Task<AssignmentFixture> OpenAsync(IInterceptor? interceptor = null) => server is null
            ? AssignmentFixture.CreateAsync(address, interceptor: interceptor)
            : AssignmentFixture.CreateAsync(postgresConnectionString: new NpgsqlConnectionStringBuilder(server)
            { Database = address, Pooling = false }.ConnectionString, interceptor: interceptor);

        public async ValueTask DisposeAsync()
        {
            if (server is null)
            {
                File.Delete(address);
                return;
            }

            await using var connection = new NpgsqlConnection(server);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP DATABASE \"{address}\" WITH (FORCE)", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static void AssertDeferredPayloadsRemoved(RuntimeDeferredToolWork original, RuntimeWorkerAssignment assignment)
    {
        Assert.IsFalse(assignment.Checkpoints.Any(value => value.CheckpointId == original.CheckpointId));
        Assert.IsNotNull(assignment.DeferredBatch);
        Assert.AreEqual(original.Id, assignment.DeferredBatch!.Calls.Single().Id);
        Assert.AreEqual(original.CheckpointId, assignment.DeferredBatch!.Calls.Single().CheckpointId);
        Assert.AreEqual(original.CallId, assignment.DeferredBatch!.Calls.Single().CallId);
        Assert.IsNull(assignment.DeferredBatch!.Calls.Single().ProtectedArguments);
        Assert.IsNull(assignment.DeferredBatch!.Calls.Single().ProtectedResult);
        Assert.IsNull(assignment.DeferredBatch!.Calls.Single().LeaseExpiresAt);
    }
}
