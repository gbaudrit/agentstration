using System.Runtime.ExceptionServices;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Runtime.Storage.PostgreSql;
using Agentstration.Runtime.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    public async Task HostAdmissionSkipsOlderOrdinaryWorkAndAnEmptySetClaimsNothing()
    {
        var admission = new ControlledAdmission();
        await using var fixture = await AssignmentFixture.CreateAsync(admission: admission);
        await fixture.CreateAssignmentAsync("ordinary");
        var ordinary = fixture.AssignmentId;
        await fixture.CreateAssignmentAsync("bootstrap");
        var bootstrap = fixture.AssignmentId;
        Assert.IsNull(await fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));
        admission.ClaimableAssignmentIds = new HashSet<RuntimeAssignmentId> { bootstrap };
        var selected = await fixture.ClaimRequiredAsync();
        Assert.AreEqual(bootstrap, selected.Assignment.Id);
        Assert.AreEqual(RuntimeAssignmentState.Pending, (await fixture.Assignments.GetAsync(Workspace, ordinary, default))!.Value.State);
        admission.ClaimableAssignmentIds = new HashSet<RuntimeAssignmentId>();
        var suspended = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => fixture.Service.AuthorizeAsync(selected.Ownership, default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.ExecutionSuspended, suspended.Code);
        suspended = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => fixture.Service.HeartbeatAsync(selected.Ownership, default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.ExecutionSuspended, suspended.Code);
        admission.ClaimableAssignmentIds = null;
        Assert.AreEqual(ordinary, (await fixture.ClaimRequiredAsync()).Assignment.Id);
    }

    private sealed class ControlledAdmission : IRuntimeAssignmentAdmission
    {
        public IReadOnlySet<RuntimeAssignmentId>? ClaimableAssignmentIds { get; set; } = new HashSet<RuntimeAssignmentId>();
    }

    private static readonly WorkspaceId Workspace = new(Guid.Parse("9bc73ec9-83b2-44ef-96e4-971d2d2eb85e"));

    [TestMethod]
    public async Task ConcurrentWorkersCannotOwnTheSameAssignment()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();

        var claims = await Task.WhenAll(
            fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()),
            fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));

        Assert.AreEqual(1, claims.Count(value => value is not null));
        var stored = await fixture.Assignments.GetAsync(Workspace, fixture.AssignmentId, default);
        Assert.IsNotNull(stored);
        Assert.AreEqual(RuntimeAssignmentState.Assigned, stored.Value.State);
        Assert.AreEqual(1, stored.Value.Attempts.Count);
    }

    [TestMethod]
    public async Task HeartbeatUsesServerTimeAndRejectsAnotherOpaqueToken()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var originalExpiry = claim.Assignment.CurrentAttempt!.LeaseExpiresAt;
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));

        var heartbeat = await fixture.Service.HeartbeatAsync(claim.Ownership, default);

        Assert.AreEqual(fixture.Clock.GetUtcNow().AddSeconds(45), heartbeat.Assignment.CurrentAttempt!.LeaseExpiresAt);
        Assert.IsTrue(heartbeat.Assignment.CurrentAttempt.LeaseExpiresAt > originalExpiry);
        var forged = claim.Ownership with { OwnershipToken = "another-opaque-token" };
        var exception = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => fixture.Service.HeartbeatAsync(forged, default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.NotOwned, exception.Code);
        var staleFence = claim.Ownership with { FencingGeneration = claim.Ownership.FencingGeneration + 1 };
        exception = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => fixture.Service.HeartbeatAsync(staleFence, default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.FencingRejected, exception.Code);
        var anotherSession = claim.Ownership with { WorkerSessionId = new RuntimeWorkerSessionId(Guid.NewGuid()) };
        exception = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => fixture.Service.HeartbeatAsync(anotherSession, default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.NotOwned, exception.Code);
    }

    [TestMethod]
    public async Task ExpiredLeaseInterruptsAttemptAndFailsRunAsWorkerLost()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(46));

        var expired = await fixture.Service.ExpireLeasesAsync(10, default);

        Assert.AreEqual(1, expired.Count);
        Assert.AreEqual(RuntimeAssignmentState.Failed, expired[0].Assignment.State);
        Assert.AreEqual(RuntimeAssignmentAttemptState.Interrupted, expired[0].Assignment.CurrentAttempt!.State);
        Assert.AreEqual("worker_lost", expired[0].Assignment.CurrentAttempt!.ErrorCode);
        var run = await fixture.Runs.GetAsync(Workspace, fixture.RunId, default);
        Assert.IsNotNull(run);
        Assert.AreEqual(RuntimeRunState.Failed, run.Value.Status.State);
        Assert.AreEqual("worker_lost", run.Value.Status.ErrorCode);
        var exception = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => fixture.Service.HeartbeatAsync(claim.Ownership, default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.NotOwned, exception.Code);
        Assert.IsNull(await fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));
    }

    [TestMethod]
    public async Task CancellationPersistedBeforeCompletionWinsTheTerminalRace()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        await fixture.Service.RequestCancellationAsync(Workspace, claim.Assignment.Id, default);

        var terminal = await fixture.Service.CompleteAsync(
            claim.Ownership,
            new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid(), "too late"),
            default);

        Assert.AreEqual(RuntimeRunState.Cancelled, terminal.RunState);
        Assert.AreEqual(RuntimeAssignmentState.Cancelled, terminal.Assignment.State);
        Assert.AreEqual(RuntimeAssignmentAttemptState.Interrupted, terminal.Assignment.CurrentAttempt!.State);
    }

    [TestMethod]
    public async Task CompletionBeforeCancellationRemainsCompletedAndTerminalReplayIsIdempotent()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var turn = await fixture.Service.OpenTurnAsync(claim.Ownership, fixture.RunId, null, "agent", default);
        await fixture.Service.AppendEventsAsync(claim.Ownership,
            [new RuntimeAssignmentExecutionEvent
            {
                EventId = Guid.NewGuid(),
                AttemptEventSequence = 1,
                OccurredAt = fixture.Clock.GetUtcNow(),
                Kind = "Diagnostic",
                RunId = fixture.RunId,
                TurnId = turn.Id,
                TurnAttemptId = turn.AttemptId,
                Payload = System.Text.Json.JsonSerializer.SerializeToElement(new { inputTokens = 35, outputTokens = 0, totalTokens = 35 })
            }], default);
        var eventId = Guid.NewGuid();
        var command = new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, eventId, "done");

        var first = await fixture.Service.CompleteAsync(claim.Ownership, command, default);
        var replay = await fixture.Service.CompleteAsync(claim.Ownership, command, default);
        var afterCancellation = await fixture.Service.RequestCancellationAsync(Workspace, claim.Assignment.Id, default);

        Assert.AreEqual(RuntimeRunState.Succeeded, first.RunState);
        Assert.IsFalse(first.IdempotentReplay);
        Assert.IsTrue(replay.IdempotentReplay);
        Assert.AreEqual(RuntimeAssignmentState.Succeeded, afterCancellation.Value.State);
        var run = await fixture.Runs.GetAsync(Workspace, fixture.RunId, default);
        Assert.IsNotNull(run);
        Assert.AreEqual(35, run.Value.Status.InputTokens);
        Assert.AreEqual(0, run.Value.Status.OutputTokens);
        Assert.AreEqual(35, run.Value.Status.TotalTokens);
        var events = await fixture.Runs.ListEventsAsync(Workspace, fixture.RunId, 0, default);
        Assert.AreEqual(1, events.Count(value => value.EventId == eventId));
        var conflict = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => fixture.Service.CompleteAsync(
            claim.Ownership,
            command with { EventId = Guid.NewGuid() },
            default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.TerminalConflict, conflict.Code);
    }

    [TestMethod]
    public async Task SuspendedFlowAssignmentCanBeRequeuedWithANewAttemptAndFence()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var runId = $"flowrun-{Guid.NewGuid():N}";
        var created = await fixture.Service.CreateAsync(Workspace, Guid.NewGuid(),
            RuntimeAssignmentTargetKind.FlowRun, runId, "microsoft-agent-framework", "1.0", "1.0",
            $"material-{runId}", "sha256:flow", default);
        var first = await fixture.ClaimRequiredAsync();
        await fixture.Service.CompleteAsync(first.Ownership,
            new(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid()), default);

        var pending = await fixture.Service.RequeueAsync(Workspace, created.Value.Id, default);
        var second = await fixture.ClaimRequiredAsync();

        Assert.AreEqual(RuntimeAssignmentState.Pending, pending.Value.State);
        Assert.AreEqual(2, second.Assignment.Attempts.Count);
        Assert.AreEqual(first.Ownership.FencingGeneration + 1, second.Ownership.FencingGeneration);
        Assert.AreNotEqual(first.Ownership.AttemptId, second.Ownership.AttemptId);
        var stale = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
            fixture.Service.HeartbeatAsync(first.Ownership, default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.NotOwned, stale.Code);
    }

    [TestMethod]
    public async Task CancellationBeforeExpiryProducesCancelledRunAndInterruptedAttempt()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        await fixture.Service.RequestCancellationAsync(Workspace, claim.Assignment.Id, default);
        fixture.Clock.Advance(TimeSpan.FromSeconds(46));

        var expired = await fixture.Service.ExpireLeasesAsync(10, default);

        Assert.AreEqual(RuntimeRunState.Cancelled, expired.Single().RunState);
        Assert.AreEqual(RuntimeAssignmentAttemptState.Interrupted, expired.Single().Assignment.CurrentAttempt!.State);
        Assert.IsNull(expired.Single().Assignment.CurrentAttempt!.ErrorCode);
    }

    [TestMethod]
    public async Task AssignmentOwnershipAndLeaseSurviveStoreRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"agentstration-runtime-assignment-{Guid.NewGuid():N}.db");
        try
        {
            RuntimeAssignmentId assignmentId;
            DateTimeOffset expiresAt;
            RuntimeAssignmentOwnershipProof ownership;
            await using (var first = await AssignmentFixture.CreateAsync(path))
            {
                await first.CreateAssignmentAsync();
                var claim = await first.ClaimRequiredAsync();
                assignmentId = claim.Assignment.Id;
                expiresAt = claim.Assignment.CurrentAttempt!.LeaseExpiresAt;
                ownership = claim.Ownership;
            }

            await using var second = await AssignmentFixture.CreateAsync(path);
            var stored = await second.Assignments.GetAsync(Workspace, assignmentId, default);
            Assert.IsNotNull(stored);
            Assert.AreEqual(RuntimeAssignmentState.Assigned, stored.Value.State);
            Assert.AreEqual(expiresAt, stored.Value.CurrentAttempt!.LeaseExpiresAt);
            var authorized = await second.Service.AuthorizeAsync(ownership, default);
            Assert.AreEqual(assignmentId, authorized.Assignment.Id);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ClaimRequiresCompatibleRuntimeAndExecutionMaterialVersions()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();

        var incompatible = await fixture.Service.ClaimNextAsync(
            new RuntimeWorkerId(Guid.NewGuid()),
            new RuntimeWorkerSessionId(Guid.NewGuid()),
            "microsoft-agent-framework",
            new HashSet<string>(StringComparer.Ordinal) { "2.0" },
            new HashSet<string>(StringComparer.Ordinal) { "1.0" },
            1,
            default);

        Assert.IsNull(incompatible);
        Assert.IsNotNull(await fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));
    }

    [TestMethod]
    public async Task DeferredGraphOutputCorrectionRequiresTheCombinedWorkerCapability()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        const string version = RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection;
        await fixture.CreateAssignmentAsync(materialVersion: version);

        Assert.IsNull(await fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));
        var claim = await fixture.Service.ClaimNextAsync(
            new RuntimeWorkerId(Guid.NewGuid()), new RuntimeWorkerSessionId(Guid.NewGuid()), "microsoft-agent-framework",
            new HashSet<string>(StringComparer.Ordinal) { "1.0" },
            new HashSet<string>(StringComparer.Ordinal) { version }, 1, default);
        Assert.IsNotNull(claim);
        Assert.AreEqual(version, claim.Assignment.ExecutionMaterialVersion);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GraphCorrectionCheckpointsAreRemovedAtRunDeadline(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        const string runId = "flowrun-correction-timeout";
        const string version = RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection;
        var deadline = fixture.Clock.GetUtcNow().AddSeconds(30);
        await fixture.Service.CreateExactAsync(ResourceScopeRef.Workspace(Workspace.Value), Guid.NewGuid(),
            RuntimeAssignmentTargetKind.FlowRun, runId, "microsoft-agent-framework", "1.0", version,
            "material-root", "sha256:flow", default, runDeadline: deadline,
            graphAdmission: new(new Dictionary<string, Guid>(), []) { OutputCorrectionSteps = ["compose"] });
        var claim = await fixture.Service.ClaimNextAsync(
            new RuntimeWorkerId(Guid.NewGuid()), new RuntimeWorkerSessionId(Guid.NewGuid()), "microsoft-agent-framework",
            new HashSet<string>(StringComparer.Ordinal) { "1.0" },
            new HashSet<string>(StringComparer.Ordinal) { version }, 1, default)
            ?? throw new AssertFailedException("Expected a correction-capable Worker claim.");
        var step = await fixture.Service.OpenStepExecutionAsync(claim.Ownership, runId, "1.0.0", "sha256:def",
            "compose", "compose", "agent", 0, default);
        var checkpointId = RuntimeDeferredToolProtocol.GraphCorrectionCheckpointPrefix(step.Id) + Guid.NewGuid().ToString("N");
        await fixture.Service.StoreCheckpointAsync(claim.Ownership, checkpointId,
            RuntimeDeferredToolProtocol.GraphCorrectionCheckpointSchema, claim.Assignment.ExecutionMaterialDigest,
            JsonSerializer.SerializeToElement("protected-correction-session"), default);
        Assert.IsNotNull(await fixture.Service.GetCheckpointAsync(claim.Ownership, checkpointId, default));
        Assert.IsTrue((await fixture.Assignments.GetAsync(Workspace, claim.Assignment.Id, default))!.Value.HasGraphCorrectionCheckpoint(step.Id));

        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        var terminal = (await fixture.Service.ExpireLeasesAsync(20, default)).Single();
        Assert.AreEqual(RuntimeRunState.TimedOut, terminal.RunState);
        var stored = (await fixture.Assignments.GetAsync(Workspace, claim.Assignment.Id, default))!.Value;
        Assert.IsFalse(stored.HasGraphCorrectionCheckpoint(step.Id));
    }

    [TestMethod]
    public async Task WorkerCapacityIsEnforcedByTheAtomicStoreClaim()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        await fixture.CreateAssignmentAsync($"run-{Guid.NewGuid():N}");
        var workerId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();

        var claims = await Task.WhenAll(
            fixture.ClaimAsync(workerId, sessionId, 1),
            fixture.ClaimAsync(workerId, sessionId, 1));

        Assert.AreEqual(1, claims.Count(value => value is not null));
        Assert.IsNotNull(await fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid(), 1));
    }

    [TestMethod]
    public async Task RegisteringReplacementSessionInterruptsFormerOwnership()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var workerId = Guid.NewGuid();
        var firstSession = Guid.NewGuid();
        var claim = await fixture.ClaimAsync(workerId, firstSession, 1)
            ?? throw new AssertFailedException("Expected an assignment claim.");

        var interrupted = await fixture.Service.InterruptSupersededSessionsAsync(
            new RuntimeWorkerId(workerId), new RuntimeWorkerSessionId(Guid.NewGuid()), default);

        Assert.HasCount(1, interrupted);
        Assert.AreEqual(RuntimeAssignmentState.Failed, interrupted[0].Assignment.State);
        Assert.AreEqual(RuntimeAssignmentAttemptState.Interrupted, interrupted[0].Assignment.CurrentAttempt!.State);
        Assert.AreEqual("worker_lost", interrupted[0].Assignment.CurrentAttempt!.ErrorCode);
        var exception = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
            fixture.Service.HeartbeatAsync(claim.Ownership, default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.NotOwned, exception.Code);
    }

    [TestMethod]
    public async Task AvailabilityWaitExpiresWithoutThrowing()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var signal = new RuntimeAssignmentAvailabilitySignal(clock);
        var interval = TimeSpan.FromSeconds(3);
        var observing = new AsyncLocal<bool> { Value = true };
        var timeouts = 0;

        void OnFirstChanceException(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (observing.Value && args.Exception is TimeoutException)
                Interlocked.Increment(ref timeouts);
        }

        AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;
        try
        {
            var waiting = signal.WaitForChangeAsync(signal.Capture(), interval, default);
            clock.Advance(interval - TimeSpan.FromMilliseconds(1));
            Assert.IsFalse(waiting.IsCompleted);

            clock.Advance(TimeSpan.FromMilliseconds(1));
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnFirstChanceException;
        }

        Assert.AreEqual(0, timeouts);
    }

    [TestMethod]
    public async Task AvailabilityWaitWakesOnSignalAndHonorsCancellation()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var signal = new RuntimeAssignmentAvailabilitySignal(clock);
        var interval = TimeSpan.FromSeconds(3);
        var observed = signal.Capture();

        var waiting = signal.WaitForChangeAsync(observed, interval, default);
        signal.Pulse();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(signal.WaitForChangeAsync(observed, interval, default).IsCompletedSuccessfully);

        using var cancellation = new CancellationTokenSource();
        var next = signal.WaitForChangeAsync(signal.Capture(), interval, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => next.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public async Task ReplacementSessionWakesAndRejectsFormerSessionLongPoll()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var workerId = new RuntimeWorkerId(Guid.NewGuid());
        var firstSession = new RuntimeWorkerSessionId(Guid.NewGuid());
        var replacementSession = new RuntimeWorkerSessionId(Guid.NewGuid());
        RuntimeWorkerCapabilityRegistration[] capabilities =
        [
            new("microsoft-agent-framework", "1.0",
                new HashSet<string>(StringComparer.Ordinal) { "1.0" }, "test-maf")
        ];
        await fixture.Dispatch.RegisterAsync(workerId, firstSession, "test-worker", 1, capabilities, default);
        var waiting = fixture.Dispatch.ClaimAsync(workerId, firstSession, 1, 5, default);
        await Task.Delay(25);

        await fixture.Dispatch.RegisterAsync(workerId, replacementSession, "test-worker", 1, capabilities, default);

        var exception = await Assert.ThrowsExactlyAsync<RuntimeWorkerDispatchException>(() => waiting);
        Assert.AreEqual("worker_session_superseded", exception.Code);
    }

    [TestMethod]
    public async Task LongPollRechecksDurableWorkWhenAvailabilitySignalArrives()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var workerId = new RuntimeWorkerId(Guid.NewGuid());
        var sessionId = new RuntimeWorkerSessionId(Guid.NewGuid());
        await fixture.Dispatch.RegisterAsync(workerId, sessionId, "test-worker", 1,
        [
            new RuntimeWorkerCapabilityRegistration(
                "microsoft-agent-framework", "1.0", new HashSet<string>(StringComparer.Ordinal) { "1.0" }, "test-maf")
        ], default);
        var waiting = fixture.Dispatch.ClaimAsync(workerId, sessionId, 1, 5, default);

        await Task.Delay(100);
        await fixture.CreateAssignmentAsync();
        var claimed = await waiting;

        Assert.IsNotNull(claimed);
        Assert.AreEqual(fixture.RunId, claimed.Assignment.TargetRunId);
    }

    [TestMethod]
    public async Task CompatibleWorkersWithDifferentImplementationsServeTheSameRuntimeFamily()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        await fixture.CreateAssignmentAsync($"run-{Guid.NewGuid():N}");
        var firstWorker = new RuntimeWorkerId(Guid.NewGuid());
        var firstSession = new RuntimeWorkerSessionId(Guid.NewGuid());
        var secondWorker = new RuntimeWorkerId(Guid.NewGuid());
        var secondSession = new RuntimeWorkerSessionId(Guid.NewGuid());
        await fixture.Dispatch.RegisterAsync(firstWorker, firstSession, "worker-1.0", 1,
        [
            new RuntimeWorkerCapabilityRegistration(
                "microsoft-agent-framework", "1.0", new HashSet<string>(StringComparer.Ordinal) { "1.0" }, "maf-1.0")
        ], default);
        await fixture.Dispatch.RegisterAsync(secondWorker, secondSession, "worker-2.0", 1,
        [
            new RuntimeWorkerCapabilityRegistration(
                "microsoft-agent-framework", "1.0", new HashSet<string>(StringComparer.Ordinal) { "1.0" }, "maf-2.0")
        ], default);

        var claims = await Task.WhenAll(
            fixture.Dispatch.ClaimAsync(firstWorker, firstSession, 1, 0, default),
            fixture.Dispatch.ClaimAsync(secondWorker, secondSession, 1, 0, default));

        Assert.IsTrue(claims.All(value => value is not null));
        Assert.AreEqual(2, claims.Select(value => value!.Assignment.Id).Distinct().Count());
    }

    [TestMethod]
    public async Task IdleClaimPollingRefreshesObservableWorkerPresence()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var workerId = new RuntimeWorkerId(Guid.NewGuid());
        var sessionId = new RuntimeWorkerSessionId(Guid.NewGuid());
        var registered = await fixture.Dispatch.RegisterAsync(workerId, sessionId, "worker-1.0", 2,
        [
            new RuntimeWorkerCapabilityRegistration(
                "microsoft-agent-framework", "1.0", new HashSet<string>(StringComparer.Ordinal) { "1.0" }, "maf-1.0")
        ], default);
        fixture.Clock.Advance(TimeSpan.FromSeconds(20));

        Assert.IsNull(await fixture.Dispatch.ClaimAsync(workerId, sessionId, 0, 0, default));

        var observed = fixture.Dispatch.ListRegistrations().Single();
        Assert.AreEqual(registered.RegisteredAt, observed.RegisteredAt);
        Assert.AreEqual(fixture.Clock.GetUtcNow(), observed.LastSeenAt);
    }

    [TestMethod]
    public async Task AssignmentQueryFiltersByWorkspaceWorkerAndState()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var workerId = Guid.NewGuid();
        var claim = await fixture.ClaimAsync(workerId, Guid.NewGuid())
            ?? throw new AssertFailedException("Expected an assignment claim.");

        var visible = await fixture.Assignments.ListAsync(new RuntimeWorkerAssignmentQuery
        {
            WorkspaceId = Workspace,
            WorkerId = new RuntimeWorkerId(workerId),
            States = new HashSet<RuntimeAssignmentState> { RuntimeAssignmentState.Assigned }
        }, default);
        var anotherWorkspace = await fixture.Assignments.ListAsync(new RuntimeWorkerAssignmentQuery
        {
            WorkspaceId = new WorkspaceId(Guid.NewGuid())
        }, default);

        Assert.HasCount(1, visible);
        Assert.AreEqual(claim.Assignment.Id, visible[0].Value.Id);
        Assert.IsEmpty(anotherWorkspace);
    }

    [TestMethod]
    public async Task AssignmentQueryRetainsCompletedHistoryForTheWorker()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var workerId = Guid.NewGuid();
        var claim = await fixture.ClaimAsync(workerId, Guid.NewGuid())
            ?? throw new AssertFailedException("Expected an assignment claim.");
        await fixture.Service.CompleteAsync(claim.Ownership,
            new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid(), "done"), default);

        var history = await fixture.Assignments.ListAsync(new RuntimeWorkerAssignmentQuery
        {
            WorkerId = new RuntimeWorkerId(workerId)
        }, default);

        Assert.HasCount(1, history);
        Assert.AreEqual(RuntimeAssignmentState.Succeeded, history[0].Value.State);
        Assert.AreEqual(workerId, history[0].Value.Attempts.Single().WorkerId.Value);
    }

    [TestMethod]
    public async Task RestartedDispatcherRequiresRegistrationThenFindsPreexistingDurableWork()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var workerId = new RuntimeWorkerId(Guid.NewGuid());
        var sessionId = new RuntimeWorkerSessionId(Guid.NewGuid());
        var restarted = new RuntimeWorkerDispatchService(
            fixture.Service, fixture.Availability, fixture.Clock, new RuntimeWorkerDispatchOptions());

        var exception = await Assert.ThrowsExactlyAsync<RuntimeWorkerDispatchException>(() =>
            restarted.ClaimAsync(workerId, sessionId, 1, 0, default));
        Assert.AreEqual("worker_not_registered", exception.Code);
        await restarted.RegisterAsync(workerId, sessionId, "restarted-worker", 1,
        [
            new RuntimeWorkerCapabilityRegistration(
                "microsoft-agent-framework", "1.0", new HashSet<string>(StringComparer.Ordinal) { "1.0" }, null)
        ], default);

        var claimed = await restarted.ClaimAsync(workerId, sessionId, 1, 0, default);

        Assert.IsNotNull(claimed);
        Assert.AreEqual(fixture.RunId, claimed.Assignment.TargetRunId);
    }

    [TestMethod]
    public async Task AssignmentAuthorizesMultipleTurnsWithOneInitialAttemptEach()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();

        var first = await fixture.Service.OpenTurnAsync(claim.Ownership, fixture.RunId, null, "agent", default);
        var second = await fixture.Service.OpenTurnAsync(claim.Ownership, fixture.RunId, null, "agent", default);

        Assert.AreNotEqual(first.Id, second.Id);
        Assert.AreNotEqual(first.AttemptId, second.AttemptId);
        Assert.AreEqual(1, first.AttemptNumber);
        Assert.AreEqual(1, second.AttemptNumber);
        var stored = await fixture.Assignments.GetAsync(Workspace, claim.Assignment.Id, default);
        Assert.IsNotNull(stored);
        Assert.HasCount(2, stored.Value.Turns);
    }

    [TestMethod]
    public async Task EventReplayIsIdempotentAndRequiresAttemptLocalContiguousOrdering()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var turn = await fixture.Service.OpenTurnAsync(claim.Ownership, fixture.RunId, null, "agent", default);
        var executionEvent = new RuntimeAssignmentExecutionEvent
        {
            EventId = Guid.NewGuid(),
            AttemptEventSequence = 1,
            OccurredAt = fixture.Clock.GetUtcNow(),
            Kind = "TurnStarted",
            RunId = fixture.RunId,
            TurnId = turn.Id,
            TurnAttemptId = turn.AttemptId,
            Payload = System.Text.Json.JsonSerializer.SerializeToElement(new { value = "stable" })
        };

        var accepted = await fixture.Service.AppendEventsAsync(claim.Ownership, [executionEvent], default);
        var replay = await fixture.Service.AppendEventsAsync(claim.Ownership, [executionEvent], default);

        Assert.AreEqual(1, accepted.AcceptedThroughSequence);
        Assert.AreEqual(executionEvent.EventId, replay.DuplicateEventIds.Single());
        var exception = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => fixture.Service.AppendEventsAsync(
            claim.Ownership,
            [executionEvent with { EventId = Guid.NewGuid(), AttemptEventSequence = 3 }],
            default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.InvalidEventSequence, exception.Code);
    }

    [TestMethod]
    public async Task EventPayloadAllowsBase64ReadChunksAndRejectsPayloadsAboveTwoMebibytes()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var chunkPayload = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            output = new
            {
                structuredContent = new
                {
                    contentBase64 = Convert.ToBase64String(new byte[64 * 1024])
                }
            }
        });
        var executionEvent = new RuntimeAssignmentExecutionEvent
        {
            EventId = Guid.NewGuid(),
            AttemptEventSequence = 1,
            OccurredAt = fixture.Clock.GetUtcNow(),
            Kind = "StepCompleted",
            RunId = fixture.RunId,
            Payload = chunkPayload
        };

        var accepted = await fixture.Service.AppendEventsAsync(claim.Ownership, [executionEvent], default);

        Assert.AreEqual(1, accepted.AcceptedThroughSequence);
        var oversized = executionEvent with
        {
            EventId = Guid.NewGuid(),
            AttemptEventSequence = 2,
            Payload = System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                output = new string('x', 2 * 1024 * 1024)
            })
        };
        var exception = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
            fixture.Service.AppendEventsAsync(claim.Ownership, [oversized], default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.LimitExceeded, exception.Code);
    }

    [TestMethod]
    public async Task CheckpointRequiresCurrentOwnershipAndSurvivesStoreRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"agentstration-runtime-checkpoint-{Guid.NewGuid():N}.db");
        try
        {
            RuntimeAssignmentOwnershipProof ownership;
            await using (var first = await AssignmentFixture.CreateAsync(path))
            {
                await first.CreateAssignmentAsync();
                var claim = await first.ClaimRequiredAsync();
                ownership = claim.Ownership;
                await first.Service.StoreCheckpointAsync(ownership, "checkpoint-1", "maf-json-v1", "sha256:test",
                    System.Text.Json.JsonSerializer.SerializeToElement(new { state = 1 }), default);
            }

            await using var second = await AssignmentFixture.CreateAsync(path);
            var checkpoint = await second.Service.GetCheckpointAsync(ownership, "checkpoint-1", default);
            Assert.IsNotNull(checkpoint);
            Assert.AreEqual(1, checkpoint.Payload.GetProperty("state").GetInt32());
            second.Clock.Advance(TimeSpan.FromSeconds(46));
            var exception = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
                second.Service.GetCheckpointAsync(ownership, "checkpoint-1", default));
            Assert.AreEqual(RuntimeAssignmentErrorCodes.LeaseExpired, exception.Code);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [TestMethod]
    public async Task GovernedSideEffectIsRejectedInsideLeaseSafetyMargin()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(40));

        var exception = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
            fixture.Execution.StoreArtifactAsync(claim.Ownership, "result.txt", "text/plain", "value"u8.ToArray(), default));

        Assert.AreEqual(RuntimeAssignmentErrorCodes.LeaseTooShort, exception.Code);
    }

    [TestMethod]
    public async Task PersistedHeartbeatExtendsAnInFlightGovernedOperation()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var operation = fixture.Execution.StoreArtifactAsync(
            claim.Ownership, "result.txt", "text/plain", "value"u8.ToArray(), default);
        await fixture.Operations.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        _ = await fixture.Service.HeartbeatAsync(claim.Ownership, default);
        fixture.Clock.Advance(TimeSpan.FromSeconds(11));

        Assert.IsFalse(operation.IsCompleted,
            "The persisted heartbeat must keep the governed operation alive beyond its original deadline.");
        fixture.Operations.Release.TrySetResult();
        var artifact = await operation;
        Assert.AreEqual("result.txt", artifact.Name);
    }

    [TestMethod]
    public async Task CancellationRequestRevokesAnInFlightLeaseGuard()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        using var guard = fixture.LeaseGuards.Register(claim.Ownership,
            claim.Assignment.CurrentAttempt!.LeaseExpiresAt, default);

        _ = await fixture.Service.RequestCancellationAsync(Workspace, claim.Assignment.Id, default);

        Assert.IsTrue(guard.Token.IsCancellationRequested);
    }

    [TestMethod]
    public async Task CancelledAssignmentStopsBeforeMaterialResolution()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        _ = await fixture.Service.RequestCancellationAsync(Workspace, claim.Assignment.Id, default);

        var refused = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
            fixture.Execution.GetMaterialAsync(claim.Ownership, default));

        Assert.AreEqual(RuntimeAssignmentErrorCodes.CancellationRequested, refused.Code);
    }

    [TestMethod]
    public async Task MaterialResolutionReturnsAnAssignmentConflictWhenCancelledInFlight()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var resolver = new BlockingMaterialResolver();
        var execution = new RuntimeWorkerExecutionService(fixture.Service, resolver, fixture.Operations,
            new(), fixture.LeaseGuards, clock: fixture.Clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var material = execution.GetMaterialAsync(claim.Ownership, deadline.Token);
        await resolver.Started.Task.WaitAsync(deadline.Token);
        _ = await fixture.Service.RequestCancellationAsync(Workspace, claim.Assignment.Id, deadline.Token);

        var refused = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(async () => await material);
        Assert.AreEqual(RuntimeAssignmentErrorCodes.CancellationRequested, refused.Code);
    }

    [TestMethod]
    [DataRow(false, "waiting")]
    [DataRow(false, "dispatched")]
    [DataRow(false, "confirmed")]
    [DataRow(true, "waiting")]
    [DataRow(true, "dispatched")]
    [DataRow(true, "confirmed")]
    public async Task GraphCancellationKeepsOnlyUnsettledDispatchReferences(bool postgres, string phase)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        const string runId = "flowrun-cancelled";
        _ = await fixture.Service.CreateExactAsync(ResourceScopeRef.Workspace(Workspace.Value), Guid.NewGuid(),
            RuntimeAssignmentTargetKind.FlowRun, runId, "microsoft-agent-framework", "1.0", RuntimeExecutionMaterialVersions.DeferredGraph,
            "material-root", "sha256:flow", default, graphAdmission: new(new Dictionary<string, Guid>(), []));
        var first = await fixture.ClaimRequiredAsync();
        var step = await fixture.Service.OpenStepExecutionAsync(first.Ownership, runId, "1.0.0", "sha256:def",
            "send", "send", "tool", 0, default);
        var now = fixture.Clock.GetUtcNow();
        var work = new RuntimeDeferredToolWork(Guid.NewGuid(), "checkpoint", "send", Guid.NewGuid(), 1, "send",
            Guid.Empty, Guid.Empty, "protected-arguments", now)
        { GraphToolStep = "send", StepExecutionId = step.Id };
        var checkpoint = new RuntimeAssignmentCheckpoint(work.CheckpointId, RuntimeDeferredToolProtocol.GraphCheckpointSchema,
            first.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("protected-session"), now);
        await fixture.Service.SuspendForToolAsync(first.Ownership, checkpoint, new(work.Id, work.CheckpointId, [work]), default);
        var waiting = (await fixture.Assignments.GetAsync(Workspace, first.Assignment.Id, default))!;
        Guid? attemptId = null;
        if (phase != "waiting")
        {
            var claim = work with
            {
                ExecutionId = Guid.NewGuid(),
                AttemptNumber = 1,
                DeadlineAt = work.GetToolDeadline(now),
                LeaseExpiresAt = now.AddMinutes(1)
            };
            Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(waiting, claim, RuntimeAssignmentState.WaitingForTool, now, default));
            var leased = (await fixture.Assignments.GetAsync(Workspace, first.Assignment.Id, default))!;
            var completed = claim with { ProtectedResult = "protected-result", LeaseExpiresAt = null };
            attemptId = claim.ExecutionId;
            if (phase == "confirmed")
                Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(leased, completed, RuntimeAssignmentState.Pending, now, default));
            else
                waiting = leased;
        }

        _ = await fixture.Service.RequestCancellationAsync(Workspace, first.Assignment.Id, default);
        var stored = (await fixture.Assignments.GetAsync(Workspace, first.Assignment.Id, default))!.Value;
        var retained = stored.DeferredBatch!.Calls.Single();
        Assert.AreEqual(RuntimeAssignmentState.Cancelled, stored.State);
        Assert.AreEqual(work.Id, retained.Id);
        Assert.AreEqual(attemptId, retained.ExecutionId);
        Assert.AreEqual(phase == "dispatched" ? "deferred_tool_outcome_uncertain" : null, retained.OutcomeCode);
        Assert.AreEqual(retained.OutcomeCode, stored.TerminationErrorCode);
        Assert.IsNull(retained.ProtectedResult);
        Assert.IsNull(retained.ProtectedArguments);
        Assert.IsNull(retained.LeaseExpiresAt);
        Assert.IsEmpty(stored.Checkpoints);

        if (phase == "dispatched")
        {
            var late = waiting.Value.DeferredBatch!.Calls.Single() with { ProtectedResult = "late-result", LeaseExpiresAt = null };
            Assert.IsFalse(await fixture.Assignments.TryUpdateDeferredToolAsync(waiting, late, RuntimeAssignmentState.Pending, now, default));
            var afterLateResult = (await fixture.Assignments.GetAsync(Workspace, first.Assignment.Id, default))!.Value;
            Assert.AreEqual(RuntimeAssignmentState.Cancelled, afterLateResult.State);
            Assert.AreEqual(retained, afterLateResult.DeferredBatch!.Calls.Single());
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GraphRejectsCompletionAfterCancellationEvenBeforeTheNextHeartbeat(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        const string runId = "flowrun-cancelled";
        _ = await fixture.Service.CreateExactAsync(ResourceScopeRef.Workspace(Workspace.Value), Guid.NewGuid(),
            RuntimeAssignmentTargetKind.FlowRun, runId, "microsoft-agent-framework", "1.0", RuntimeExecutionMaterialVersions.DeferredGraph,
            "material-root", "sha256:flow", default, graphAdmission: new(new Dictionary<string, Guid>(), []));
        var first = await fixture.ClaimRequiredAsync();
        var step = await fixture.Service.OpenStepExecutionAsync(first.Ownership, runId, "1.0.0", "sha256:def",
            "send", "send", "tool", 0, default);
        var now = fixture.Clock.GetUtcNow();
        var work = new RuntimeDeferredToolWork(Guid.NewGuid(), "checkpoint", "send", Guid.NewGuid(), 1, "send",
            Guid.Empty, Guid.Empty, "protected-arguments", now)
        { GraphToolStep = "send", StepExecutionId = step.Id };
        var checkpoint = new RuntimeAssignmentCheckpoint(work.CheckpointId, RuntimeDeferredToolProtocol.GraphCheckpointSchema,
            first.Assignment.ExecutionMaterialDigest, JsonSerializer.SerializeToElement("protected-session"), now);
        await fixture.Service.SuspendForToolAsync(first.Ownership, checkpoint, new(work.Id, work.CheckpointId, [work]), default);
        var waiting = (await fixture.Assignments.GetAsync(Workspace, first.Assignment.Id, default))!;
        var dispatched = work with
        {
            ExecutionId = Guid.NewGuid(),
            AttemptNumber = 1,
            DeadlineAt = work.GetToolDeadline(now),
            LeaseExpiresAt = now.AddMinutes(1)
        };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(waiting, dispatched, RuntimeAssignmentState.WaitingForTool, now, default));
        var leased = (await fixture.Assignments.GetAsync(Workspace, first.Assignment.Id, default))!;
        var completed = dispatched with { ProtectedResult = "protected-result", LeaseExpiresAt = null };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(leased, completed, RuntimeAssignmentState.Pending, now, default));
        var claim = await fixture.ClaimRequiredAsync();
        Assert.AreNotEqual(first.Ownership.AttemptId, claim.Ownership.AttemptId);
        _ = await fixture.Service.RequestCancellationAsync(Workspace, claim.Assignment.Id, default);
        var completion = new RuntimeAssignmentExecutionEvent
        {
            EventId = Guid.NewGuid(),
            AttemptEventSequence = 1,
            OccurredAt = fixture.Clock.GetUtcNow(),
            Kind = "StepCompleted",
            RunId = runId,
            StepExecutionId = step.Id,
            Payload = JsonSerializer.SerializeToElement(new { status = "succeeded", selectedTransition = "done" })
        };
        var refused = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
            fixture.Service.AppendEventsAsync(claim.Ownership, [completion], default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.CancellationRequested, refused.Code);
        Assert.IsEmpty((await fixture.Assignments.GetAsync(Workspace, claim.Assignment.Id, default))!.Value.ExecutionEvents);
    }

    [TestMethod]
    public async Task ChildMaterialResolutionReportsCancellationAfterTheChildIsRegistered()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        const string root = "flowrun-root";
        const string child = "flowrun-child";
        _ = await fixture.Service.CreateAsync(Workspace, Guid.NewGuid(), RuntimeAssignmentTargetKind.FlowRun,
            root, "microsoft-agent-framework", "1.0", "1.0", "material-root", "sha256:flow", default);
        var claim = await fixture.ClaimRequiredAsync();
        var step = await fixture.Service.OpenStepExecutionAsync(claim.Ownership, root, "1.0.0", "sha256:def",
            "child", "child", "flow", 0, default);
        fixture.Operations.Child = new(child, "Pending", null);
        var resolver = new BlockingMaterialResolver();
        var execution = new RuntimeWorkerExecutionService(fixture.Service, resolver, fixture.Operations,
            new(), fixture.LeaseGuards, clock: fixture.Clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var resolving = execution.CreateOrGetChildFlowAsync(claim.Ownership, step.Id,
            System.Text.Json.JsonSerializer.SerializeToElement(new { }), "flow", null, deadline.Token);
        await resolver.Started.Task.WaitAsync(deadline.Token);
        _ = await fixture.Service.RequestCancellationAsync(Workspace, claim.Assignment.Id, deadline.Token);

        var refused = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(async () => await resolving);
        Assert.AreEqual(RuntimeAssignmentErrorCodes.CancellationRequested, refused.Code);
    }

    private sealed class BlockingMaterialResolver : IRuntimeExecutionMaterialResolver
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ValidateAccessAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public async Task<RuntimeExecutionMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new AssertFailedException("Material resolution should have been cancelled.");
        }

        public async Task<RuntimeRootFlowExecutionMaterial> ResolveFlowRunAsync(RuntimeWorkerAssignment assignment, string flowRunId,
            CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new AssertFailedException("Child material resolution should have been cancelled.");
        }

        public Task<RuntimeFlowStepMaterial> ResolveStepAsync(RuntimeWorkerAssignment assignment, string flowRunId,
            string flowVersion, string flowDefinitionHash, string stepDefinitionId, CancellationToken cancellationToken) =>
            throw new AssertFailedException("Step resolution was not expected.");
    }

    [TestMethod]
    public async Task RootFlowAssignmentCanBeClaimedWithoutARuntimeRunMirror()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var flowRunId = $"flowrun-{Guid.NewGuid():N}";
        var tenantId = Guid.NewGuid();
        _ = await fixture.Service.CreateAsync(Workspace, tenantId, RuntimeAssignmentTargetKind.FlowRun,
            flowRunId, "microsoft-agent-framework", "1.0", "1.0", $"material-{flowRunId}",
            "sha256:flow", default);

        var claim = await fixture.ClaimRequiredAsync();

        Assert.AreEqual(RuntimeAssignmentTargetKind.FlowRun, claim.Assignment.TargetKind);
        Assert.AreEqual(flowRunId, claim.Assignment.TargetRunId);
        Assert.AreEqual(tenantId, claim.Assignment.TenantId);
    }

    private sealed class AssignmentFixture : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly string databasePath;
        private readonly bool ownsDatabase;

        private AssignmentFixture(ServiceProvider provider, MutableTimeProvider clock, string databasePath, bool ownsDatabase)
        {
            this.provider = provider;
            this.databasePath = databasePath;
            this.ownsDatabase = ownsDatabase;
            Clock = clock;
            Runs = provider.GetRequiredService<IRuntimeRunStore>();
            Assignments = provider.GetRequiredService<IRuntimeWorkerAssignmentStore>();
            Service = provider.GetRequiredService<RuntimeWorkerAssignmentService>();
            Dispatch = provider.GetRequiredService<RuntimeWorkerDispatchService>();
            Availability = provider.GetRequiredService<RuntimeAssignmentAvailabilitySignal>();
            LeaseGuards = provider.GetRequiredService<RuntimeAssignmentLeaseGuardRegistry>();
            Operations = provider.GetRequiredService<ControlledOperationGateway>();
            Execution = provider.GetRequiredService<RuntimeWorkerExecutionService>();
        }

        public MutableTimeProvider Clock { get; }
        public IRuntimeRunStore Runs { get; }
        public IRuntimeWorkerAssignmentStore Assignments { get; }
        public RuntimeWorkerAssignmentService Service { get; }
        public RuntimeWorkerDispatchService Dispatch { get; }
        public RuntimeAssignmentAvailabilitySignal Availability { get; }
        public RuntimeAssignmentLeaseGuardRegistry LeaseGuards { get; }
        public ControlledOperationGateway Operations { get; }
        public RuntimeWorkerExecutionService Execution { get; }
        public IRuntimeExecutionStateStore ExecutionStates => provider.GetRequiredService<IRuntimeExecutionStateStore>();
        public string RunId { get; } = $"run-{Guid.NewGuid():N}";
        public RuntimeAssignmentId AssignmentId { get; private set; }

        public static async Task<AssignmentFixture> CreateAsync(string? databasePath = null, IRuntimeAssignmentAdmission? admission = null,
            string? postgresConnectionString = null, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null)
        {
            var ownsDatabase = databasePath is null;
            databasePath ??= Path.Combine(Path.GetTempPath(), $"agentstration-runtime-assignment-{Guid.NewGuid():N}.db");
            var clock = new MutableTimeProvider(DateTimeOffset.Parse("2026-10-03T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
            var services = new ServiceCollection();
            if (admission is not null) services.AddSingleton(admission);
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(new RuntimeWorkerLeaseOptions());
            services.AddSingleton(new RuntimeWorkerDispatchOptions());
            services.AddSingleton<RuntimeAssignmentAvailabilitySignal>();
            services.AddSingleton<RuntimeAssignmentLeaseGuardRegistry>();
            services.AddSingleton<RuntimeWorkerAssignmentService>();
            services.AddSingleton<RuntimeWorkerDispatchService>();
            services.AddSingleton<IRuntimeExecutionMaterialResolver, UnusedMaterialResolver>();
            services.AddSingleton<ControlledOperationGateway>();
            services.AddSingleton<IRuntimeWorkerOperationGateway>(provider =>
                provider.GetRequiredService<ControlledOperationGateway>());
            services.AddSingleton<RuntimeWorkerExecutionService>();
            if (postgresConnectionString is null)
                services.AddSqliteRuntimeRuns($"Data Source={databasePath};Pooling=False");
            else
                services.AddPostgreSqlRuntimeRuns(postgresConnectionString);
            if (interceptor is not null)
            {
                if (postgresConnectionString is null)
                    services.ConfigureDbContext<Agentstration.Runtime.Storage.Sqlite.RuntimeRunDbContext>(
                        options => options.AddInterceptors(interceptor), ServiceLifetime.Singleton);
                else
                    services.ConfigureDbContext<Agentstration.Runtime.Storage.PostgreSql.RuntimeRunDbContext>(
                        options => options.AddInterceptors(interceptor), ServiceLifetime.Singleton);
            }
            var provider = services.BuildServiceProvider();
            if (postgresConnectionString is not null)
            {
                var factory = provider.GetRequiredService<IDbContextFactory<Agentstration.Runtime.Storage.PostgreSql.RuntimeRunDbContext>>();
                await using var context = await factory.CreateDbContextAsync();
                await context.Database.MigrateAsync();
            }
            var fixture = new AssignmentFixture(provider, clock, databasePath, ownsDatabase);
            await fixture.Runs.InitializeAsync(default);
            await fixture.Service.InitializeAsync(default);
            return fixture;
        }

        public async Task CreateAssignmentAsync(string? runId = null, DateTimeOffset? runDeadline = null,
            string materialVersion = RuntimeExecutionMaterialVersions.V1)
        {
            runId ??= RunId;
            await Runs.CreateAsync(new RuntimeRun
            {
                WorkspaceId = Workspace,
                Scope = new RuntimeRunScope(Guid.NewGuid(), Workspace, Guid.NewGuid()),
                Id = runId,
                Name = runId,
                Properties = new RuntimeRunProperties
                {
                    Agent = new RuntimeAgentReference("agent", 1),
                    Input = new RuntimeRunInput { Messages = [new RuntimeRunMessage(RuntimeMessageRole.User, "test")] },
                    Execution = new RuntimeExecutionOptions()
                },
                Status = new RuntimeRunStatus { State = RuntimeRunState.Pending, CreatedAt = Clock.GetUtcNow() }
            }, default);
            var assignment = await Service.CreateExactAsync(ResourceScopeRef.Workspace(Workspace.Value), null,
                RuntimeAssignmentTargetKind.RuntimeRun, runId, "microsoft-agent-framework", "1.0", materialVersion,
                $"material-{runId}", "sha256:test", default, runDeadline);
            AssignmentId = assignment.Value.Id;
        }

        public Task<ClaimedRuntimeWorkerAssignment?> ClaimAsync(Guid workerId, Guid sessionId, int maximumConcurrentAssignments = 1) => Service.ClaimNextAsync(
            new RuntimeWorkerId(workerId),
            new RuntimeWorkerSessionId(sessionId),
            "microsoft-agent-framework",
            new HashSet<string>(StringComparer.Ordinal) { "1.0" },
            new HashSet<string>(StringComparer.Ordinal) { "1.0", RuntimeDeferredToolProtocol.MaterialVersion, RuntimeExecutionMaterialVersions.DeferredGraph },
            maximumConcurrentAssignments,
            default);

        public async Task<ClaimedRuntimeWorkerAssignment> ClaimRequiredAsync() =>
            await ClaimAsync(Guid.NewGuid(), Guid.NewGuid()) ?? throw new AssertFailedException("Expected an assignment claim.");

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            if (ownsDatabase && File.Exists(databasePath)) File.Delete(databasePath);
        }

        private sealed class UnusedMaterialResolver : IRuntimeExecutionMaterialResolver
        {
            public Task ValidateAccessAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken) =>
                Task.CompletedTask;

            public Task<RuntimeExecutionMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken) =>
                Task.FromException<RuntimeExecutionMaterial>(new AssertFailedException("Material resolution was not expected."));

            public Task<RuntimeFlowStepMaterial> ResolveStepAsync(RuntimeWorkerAssignment assignment, string flowRunId,
                string flowVersion, string flowDefinitionHash, string stepDefinitionId, CancellationToken cancellationToken) =>
                Task.FromException<RuntimeFlowStepMaterial>(new AssertFailedException("Step resolution was not expected."));
        }

        public sealed class ControlledOperationGateway : IRuntimeWorkerOperationGateway
        {
            private int toolInvocations;
            public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken ToolInvocationToken { get; private set; }
            public int ToolInvocations => Volatile.Read(ref toolInvocations);
            public bool AllowDeferredValidation { get; set; }
            public Func<RuntimeGovernedModelRequest, RuntimeGovernedModelResponse>? ModelResponse { get; set; }
            public Func<RuntimeGovernedToolRequest, System.Text.Json.JsonElement>? DeferredResponse { get; set; }
            public RuntimeGovernedChildFlow? Child { get; set; }
            public bool CanReplay { get; set; }

            public ValueTask<bool> CanReplayDeferredToolAsync(RuntimeExecutionMaterial material,
                RuntimeExecutionToolMaterial tool, JsonElement arguments, CancellationToken cancellationToken) =>
                ValueTask.FromResult(CanReplay);

            public Task<RuntimeGovernedModelResponse> InvokeModelAsync(RuntimeGovernedModelRequest request, CancellationToken cancellationToken) =>
                ModelResponse is { } respond ? Task.FromResult(respond(request)) : Unexpected<RuntimeGovernedModelResponse>();
            public IAsyncEnumerable<RuntimeGovernedModelUpdate> StreamModelAsync(
                RuntimeGovernedModelRequest request,
                CancellationToken cancellationToken) => throw new AssertFailedException("Unexpected operation.");
            public void ValidateDeferredToolArguments(RuntimeExecutionToolMaterial tool, System.Text.Json.JsonElement arguments, bool redactPath = false)
            {
                if (!AllowDeferredValidation) throw new AssertFailedException("Unexpected deferred argument validation.");
            }
            public Task<System.Text.Json.JsonElement?> InvokeToolAsync(RuntimeGovernedToolRequest request, CancellationToken cancellationToken)
            {
                ToolInvocationToken = cancellationToken;
                Interlocked.Increment(ref toolInvocations);
                if (DeferredResponse is { } respond) return Task.FromResult<System.Text.Json.JsonElement?>(respond(request));
                return Unexpected<System.Text.Json.JsonElement?>();
            }
            public Task<RuntimeGovernedFlowToolResult> InvokeFlowToolAsync(ResourceScopeRef executionScopeRef, WorkspaceId workspaceId,
                string flowRunId, string stepDefinitionId, System.Text.Json.JsonElement arguments,
                CancellationToken cancellationToken) => Unexpected<RuntimeGovernedFlowToolResult>();
            public Task<RuntimeGovernedFlowArtifact> CaptureFlowArtifactAsync(ResourceScopeRef executionScopeRef, WorkspaceId workspaceId,
                string flowRunId, string stepDefinitionId, string? fileName, string mediaType,
                System.Text.Json.JsonElement content, IReadOnlyDictionary<string, string> provenance,
                CancellationToken cancellationToken) => Unexpected<RuntimeGovernedFlowArtifact>();
            public Task CleanupFlowArtifactAsync(ResourceScopeRef executionScopeRef, WorkspaceId workspaceId, string flowRunId,
                string stepDefinitionId, RuntimeGovernedFlowArtifact artifact,
                CancellationToken cancellationToken) =>
                Task.FromException(new AssertFailedException("A governed operation was not expected."));
            public async Task<RuntimeGovernedArtifact> StoreArtifactAsync(WorkspaceId workspaceId,
                RuntimeAssignmentId assignmentId, string name, string contentType, byte[] content,
                CancellationToken cancellationToken)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
                return new(Guid.NewGuid(), name, contentType, content.LongLength, content);
            }
            public Task<RuntimeGovernedArtifact?> GetArtifactAsync(WorkspaceId workspaceId, RuntimeAssignmentId assignmentId, Guid artifactId, CancellationToken cancellationToken) => Unexpected<RuntimeGovernedArtifact?>();
            public Task<RuntimeGovernedChildFlow> CreateOrGetChildFlowAsync(ResourceScopeRef executionScopeRef, WorkspaceId workspaceId, string parentRunId,
                string stepDefinitionId, System.Text.Json.JsonElement input, string purpose, int? iteration,
                CancellationToken cancellationToken) => Child is { } child ? Task.FromResult(child) : Unexpected<RuntimeGovernedChildFlow>();

            private static Task<T> Unexpected<T>() => Task.FromException<T>(new AssertFailedException("A governed operation was not expected."));
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset current) : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];

        public override DateTimeOffset GetUtcNow() => current;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (gate) timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan duration)
        {
            current = current.Add(duration);
            while (true)
            {
                ManualTimer[] due;
                lock (gate) due = timers.Where(value => value.IsDue(current)).ToArray();
                if (due.Length == 0) return;
                foreach (var timer in due) timer.Fire(current);
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (gate) timers.Remove(timer);
        }

        private sealed class ManualTimer(
            MutableTimeProvider owner,
            TimerCallback callback,
            object? state) : ITimer
        {
            private DateTimeOffset? dueAt;
            private TimeSpan period = Timeout.InfiniteTimeSpan;
            private bool disposed;

            public bool Change(TimeSpan dueTime, TimeSpan newPeriod)
            {
                if (disposed) return false;
                dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.GetUtcNow().Add(dueTime);
                period = newPeriod;
                return true;
            }

            public bool IsDue(DateTimeOffset now) => !disposed && dueAt is { } due && due <= now;

            public void Fire(DateTimeOffset now)
            {
                if (!IsDue(now)) return;
                dueAt = period == Timeout.InfiniteTimeSpan ? null : now.Add(period);
                callback(state);
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
