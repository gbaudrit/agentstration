using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Moq;

namespace Agentstration.Runtime.Tests;

[TestClass]
public sealed class RuntimeTerminalTransitionTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public async Task ConcurrentTerminalTransitionAcceptsTheWinningStateWithoutDuplicateEvents()
    {
        var run = new RuntimeRun
        {
            WorkspaceId = TestScope.WorkspaceId,
            Scope = TestScope,
            Id = "concurrent-terminal",
            Name = "concurrent-terminal",
            Properties = new RuntimeRunProperties
            {
                Agent = new RuntimeAgentReference("sql-expert", 3),
                Input = Input("test"),
                Execution = new RuntimeExecutionOptions()
            },
            Status = new RuntimeRunStatus { State = RuntimeRunState.Running, CreatedAt = DateTimeOffset.UtcNow }
        };
        var store = new ConcurrentTerminalRunStore(run);
        var manager = new RuntimeRunStateManager(store, TimeProvider.System);

        await manager.CompleteFailureAsync(run.WorkspaceId, run.Id, RuntimeRunState.TimedOut, "Run timed out.", default);

        Assert.AreEqual(RuntimeRunState.Cancelled, store.Current.Value.Status.State);
        Assert.AreEqual(1, store.UpdateAttempts);
        Assert.HasCount(0, store.Events);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ObservationDrainsModelAndToolEventsCommittedWhileAnEmptyPollCompletes()
    {
        var run = ObservationRun(RuntimeRunState.Running);
        var model = new RuntimeRunEvent
        {
            ScopeRef = run.ExecutionScopeRef,
            RunId = run.Id,
            EventId = Guid.NewGuid(),
            Sequence = 2,
            Kind = RuntimeRunEventKind.ModelCallCompleted,
            Timestamp = DateTimeOffset.UnixEpoch,
            ModelCall = new(Guid.NewGuid(), "collector", null, DateTimeOffset.UnixEpoch, true, true, false, new())
        };
        var tool = model with
        {
            EventId = Guid.NewGuid(),
            Sequence = 3,
            Kind = RuntimeRunEventKind.ToolCallStarted,
            ModelCall = null,
            ToolCall = new()
            {
                Id = "lookup",
                Name = "lookup",
                ToolId = "lookup",
                InvocationId = "one",
                State = RuntimeRunState.Running,
                StartedAt = DateTimeOffset.UnixEpoch
            }
        };
        var end = model with
        {
            EventId = Guid.NewGuid(),
            Sequence = 4,
            Kind = RuntimeRunEventKind.RunCompleted,
            State = RuntimeRunState.Succeeded,
            ModelCall = null
        };
        var store = new Mock<IRuntimeRunStore>(MockBehavior.Strict);
        var current = new StoredRuntimeRun(run, "running", DateTimeOffset.UnixEpoch);
        store.Setup(s => s.GetExactAsync(run.ExecutionScopeRef, run.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => current);
        store.SetupSequence(s => s.ListEventsExactAsync(run.ExecutionScopeRef, run.Id, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                // A concurrent completion commits after the empty journal snapshot, before the next status read.
                current = new(run with { Status = run.Status with { State = RuntimeRunState.Succeeded } },
                    "completed", DateTimeOffset.UnixEpoch);
                return Array.Empty<RuntimeRunEvent>();
            })
            .ReturnsAsync([model, tool, end]);
        store.Setup(s => s.ListEventsExactAsync(run.ExecutionScopeRef, run.Id, 4, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var service = new RuntimeRunService(store.Object, null!, null!, null!, null!, null!,
            new RuntimeRunStateManager(store.Object, TimeProvider.System), TimeProvider.System);
        var observed = new List<RuntimeRunEvent>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var item in service.ObserveExactAsync(run.ExecutionScopeRef, run.Id, 1, limit.Token))
            observed.Add(item);

        CollectionAssert.AreEqual(new[] { model, tool, end }, observed);
    }

    [TestMethod]
    [DataRow(RuntimeRunState.Cancelled, RuntimeRunEventKind.StatusChanged)]
    [DataRow(RuntimeRunState.Failed, RuntimeRunEventKind.Error)]
    [DataRow(RuntimeRunState.TimedOut, RuntimeRunEventKind.Error)]
    public async Task ObservationWaitsForSeparatelyCommittedTerminalEvents(RuntimeRunState state, RuntimeRunEventKind firstKind)
    {
        var run = ObservationRun(state);
        var first = new RuntimeRunEvent
        {
            ScopeRef = run.ExecutionScopeRef,
            RunId = run.Id,
            EventId = Guid.NewGuid(),
            Sequence = 2,
            Kind = firstKind,
            State = state,
            Timestamp = DateTimeOffset.UnixEpoch
        };
        var end = first with { Sequence = 3, EventId = Guid.NewGuid(), Kind = RuntimeRunEventKind.RunCompleted };
        var store = new Mock<IRuntimeRunStore>(MockBehavior.Strict);
        store.SetupSequence(s => s.ListEventsExactAsync(run.ExecutionScopeRef, run.Id, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ReturnsAsync([first]);
        store.SetupSequence(s => s.ListEventsExactAsync(run.ExecutionScopeRef, run.Id, 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ReturnsAsync([end]);
        store.Setup(s => s.ListEventsExactAsync(run.ExecutionScopeRef, run.Id, 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        CollectionAssert.AreEqual(new[] { first, end }, await ObserveAsync(run, store));
    }

    [TestMethod]
    public async Task ObservationTerminatesWithCursorAlreadyPastCompletion()
    {
        var run = ObservationRun(RuntimeRunState.Cancelled);
        var store = new Mock<IRuntimeRunStore>(MockBehavior.Strict);
        store.Setup(s => s.ListEventsExactAsync(run.ExecutionScopeRef, run.Id, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        Assert.IsEmpty(await ObserveAsync(run, store));
    }

    private static async Task<List<RuntimeRunEvent>> ObserveAsync(RuntimeRun run, Mock<IRuntimeRunStore> store)
    {
        store.Setup(s => s.GetExactAsync(run.ExecutionScopeRef, run.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredRuntimeRun(run, "terminal", DateTimeOffset.UnixEpoch));
        var service = new RuntimeRunService(store.Object, null!, null!, null!, null!, null!,
            new RuntimeRunStateManager(store.Object, TimeProvider.System), TimeProvider.System);
        var observed = new List<RuntimeRunEvent>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var item in service.ObserveExactAsync(run.ExecutionScopeRef, run.Id, 1, limit.Token))
            observed.Add(item);
        limit.Token.ThrowIfCancellationRequested();
        return observed;
    }

    private static RuntimeRun ObservationRun(RuntimeRunState state) => new()
    {
        WorkspaceId = TestScope.WorkspaceId,
        Scope = TestScope,
        Id = "observation",
        Name = "observation",
        Properties = new() { Agent = new("collector", 1), Input = Input("test"), Execution = new() },
        Status = new() { State = state, CreatedAt = DateTimeOffset.UnixEpoch }
    };

    private static RuntimeRunInput Input(string prompt, string? context = null) => new()
    {
        Messages = [new RuntimeRunMessage(RuntimeMessageRole.User, prompt)],
        Context = context
    };

    private sealed class ConcurrentTerminalRunStore(RuntimeRun run) : IRuntimeRunStore
    {
        public StoredRuntimeRun Current { get; private set; } = new(run, "etag-1", DateTimeOffset.UtcNow);
        public int UpdateAttempts { get; private set; }
        public List<RuntimeRunEvent> Events { get; } = [];

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<StoredRuntimeRun> CreateAsync(RuntimeRun value, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StoredRuntimeRun?> GetAsync(Agentstration.Resources.WorkspaceId workspaceId, string runId, CancellationToken cancellationToken) => Task.FromResult<StoredRuntimeRun?>(Current);
        public Task<IReadOnlyList<StoredRuntimeRun>> ListAsync(Agentstration.Resources.WorkspaceId workspaceId, string? agentResourceId, int skip, int take, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RuntimeRunKey>> ListRecoverableAsync(int skip, int take, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(Agentstration.Resources.WorkspaceId workspaceId, string runId, string expectedETag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StoredRuntimeRun> UpdateAsync(RuntimeRun value, string expectedETag, CancellationToken cancellationToken)
        {
            UpdateAttempts++;
            Current = new StoredRuntimeRun(
                Current.Value with { Status = Current.Value.Status with { State = RuntimeRunState.Cancelled } },
                "etag-2",
                DateTimeOffset.UtcNow);
            throw new RuntimeRunConcurrencyException("Concurrent terminal transition won.");
        }

        public Task UpdateWithEventAsync(RuntimeRun value, string expectedETag, RuntimeRunEvent runEvent, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<RuntimeRunEvent> AppendEventAsync(RuntimeRunEvent runEvent, CancellationToken cancellationToken)
        {
            Events.Add(runEvent);
            return Task.FromResult(runEvent);
        }

        public Task<ExecutionMetricProjection<RuntimeRunEvent>> ReadMetricsExactAsync(ResourceScopeRef scopeRef, string runId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<RuntimeRunEvent>> ListEventsAsync(Agentstration.Resources.WorkspaceId workspaceId, string runId, long afterSequence, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RuntimeRunEvent>>(Events);
    }

    private static RuntimeRunScope TestScope { get; } = new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        new(Guid.Parse("22222222-2222-2222-2222-222222222222")),
        Guid.Parse("33333333-3333-3333-3333-333333333333"));
}
