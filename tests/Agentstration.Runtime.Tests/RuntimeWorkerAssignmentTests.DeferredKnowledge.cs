using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Npgsql;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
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
                first.Service.SuspendForToolAsync(otherScope, checkpoint, work, default));
            await first.Service.StoreCheckpointAsync(initial.Ownership, "other-checkpoint", "other-schema",
                initial.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("other-state"), default);
            await first.Service.SuspendForToolAsync(initial.Ownership, checkpoint, work, default);
            var waiting = (await first.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!.Value;
            Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State);
            Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, waiting.CurrentAttempt!.State);
            Assert.AreEqual(work.Id, waiting.DeferredTool!.Id);
            Assert.AreEqual(RuntimeRunState.WaitingForTool, (await first.Runs.GetAsync(Workspace, runId, default))!.Value.Status.State);
            await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => first.Service.AuthorizeAsync(initial.Ownership, default));
            Assert.IsNull(await first.ClaimAsync(initial.Ownership.WorkerId.Value, initial.Ownership.WorkerSessionId.Value));
        }

        await using var restarted = await database.OpenAsync();
        var stored = (await restarted.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;
        Assert.AreEqual(work.CallId, stored.Value.DeferredTool!.CallId);
        Assert.IsTrue(stored.Value.Checkpoints.Any(value => value.CheckpointId == work.CheckpointId));
        var now = restarted.Clock.GetUtcNow();
        var claimed = work with { ExecutionId = Guid.NewGuid(), LeaseExpiresAt = now.AddMinutes(1) };
        Assert.IsTrue(await restarted.Assignments.TryUpdateDeferredToolAsync(stored, claimed,
            RuntimeAssignmentState.WaitingForTool, now, default));
        var locked = (await restarted.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;
        var completed = claimed with { ProtectedResult = "protected-result", LeaseExpiresAt = null };
        Assert.IsFalse(await restarted.Assignments.TryUpdateDeferredToolAsync(locked, completed with { ExecutionId = Guid.NewGuid() },
            RuntimeAssignmentState.Pending, now, default));
        Assert.IsTrue(await restarted.Assignments.TryUpdateDeferredToolAsync(locked, completed, RuntimeAssignmentState.Pending, now, default));
        Assert.IsFalse(await restarted.Assignments.TryUpdateDeferredToolAsync(locked, completed, RuntimeAssignmentState.Pending, now, default));
        var resumed = await restarted.ClaimRequiredAsync();
        Assert.AreEqual(initial.Assignment.TargetRunId, resumed.Assignment.TargetRunId);
        Assert.AreNotEqual(initial.Ownership.WorkerId, resumed.Ownership.WorkerId);
        Assert.AreNotEqual(initial.Ownership.AttemptId, resumed.Ownership.AttemptId);
        Assert.AreEqual("protected-arguments", resumed.Assignment.DeferredTool!.ProtectedArguments);
        Assert.AreEqual("protected-result", resumed.Assignment.DeferredTool!.ProtectedResult);
        Assert.AreEqual(work.CallId, resumed.Assignment.DeferredTool.CallId);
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
        Assert.IsNull(terminal.Assignment.DeferredTool!.ProtectedResult);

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
        await fixture.Service.SuspendForToolAsync(initial.Ownership, checkpoint, work, default);
        var waiting = (await fixture.Assignments.GetAsync(Workspace, initial.Assignment.Id, default))!;
        var claimed = work with { ExecutionId = Guid.NewGuid(), LeaseExpiresAt = now.AddMinutes(1) };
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

        public Task<AssignmentFixture> OpenAsync() => server is null
            ? AssignmentFixture.CreateAsync(address)
            : AssignmentFixture.CreateAsync(postgresConnectionString: new NpgsqlConnectionStringBuilder(server)
                { Database = address, Pooling = false }.ConnectionString);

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
        Assert.IsNotNull(assignment.DeferredTool);
        Assert.AreEqual(original.Id, assignment.DeferredTool.Id);
        Assert.AreEqual(original.CheckpointId, assignment.DeferredTool.CheckpointId);
        Assert.AreEqual(original.CallId, assignment.DeferredTool.CallId);
        Assert.IsNull(assignment.DeferredTool.ProtectedArguments);
        Assert.IsNull(assignment.DeferredTool.ProtectedResult);
        Assert.IsNull(assignment.DeferredTool.LeaseExpiresAt);
    }
}
