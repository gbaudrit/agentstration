using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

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
