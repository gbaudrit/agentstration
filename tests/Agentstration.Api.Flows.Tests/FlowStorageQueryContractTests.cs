using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task FlowVersionHistoryAndDeletionUseExactIdentity()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var repository = fixture.Repository;
        var scope = ResourceScopeRef.Instance;
        var otherScope = ResourceScopeRef.Tenant(TestScope.TenantId);
        var flow = new FlowId("inventory");
        var related = new FlowId("inventory-index");
        var namespaced = new FlowId(flow.Value, new ResourceNamespace("team"));
        var definition = new DirectFlowDefinition(new(FlowTargetKind.Agent, "assistant"));
        var metadata = new Dictionary<string, string>();
        foreach (var (owner, id) in new[] { (scope, flow), (scope, related), (scope, namespaced), (otherScope, flow) })
        {
            await repository.CreateAsync(new(owner, id, id.Value, null, "1.0.0", true, "1.0.0", definition, metadata, Now, Now), default);
            await repository.CreateVersionAsync(new(owner, id, "1.0.0", null, definition, metadata, Now), default);
        }
        await repository.CreateVersionAsync(new(scope, flow, "2.0.0", null, definition, metadata, Now), default);

        var history = await repository.ListVersionsExactAsync(scope, flow, default);
        CollectionAssert.AreEqual(new[] { "1.0.0", "2.0.0" }, history.Select(version => version.Value.Version).ToArray());
        Assert.IsTrue(history.All(version => version.Value.FlowId == flow && version.Value.ScopeRef == scope));

        var firstPage = await repository.ListVersionsPageExactAsync(scope, flow, skip: 0, take: 1, default);
        var secondPage = await repository.ListVersionsPageExactAsync(scope, flow, skip: 1, take: 1, default);
        Assert.IsTrue(firstPage.HasMore);
        Assert.IsFalse(secondPage.HasMore);
        var pagedHistory = firstPage.Items.Concat(secondPage.Items).ToArray();
        CollectionAssert.AreEqual(new[] { "1.0.0", "2.0.0" },
            pagedHistory.Select(version => version.Value.Version).ToArray());
        Assert.IsTrue(pagedHistory.All(version => version.Value.FlowId == flow && version.Value.ScopeRef == scope));

        var stored = await repository.GetExactAsync(scope, flow, default);
        await repository.DeleteExactAsync(scope, flow, stored!.ETag, default);
        Assert.IsNull(await repository.GetExactAsync(scope, flow, default));
        Assert.IsEmpty(await repository.ListVersionsExactAsync(scope, flow, default));
        foreach (var (owner, id) in new[] { (scope, related), (scope, namespaced), (otherScope, flow) })
        {
            Assert.IsNotNull(await repository.GetExactAsync(owner, id, default));
            Assert.IsNotNull(await repository.GetVersionExactAsync(owner, id, "1.0.0", default));
        }
    }

    [TestMethod]
    public async Task SqliteConcurrentFlowRunCreationDoesNotSubmitDuplicateInserts()
    {
        var commands = new FlowCommandInterceptor();
        await using var fixture = await FlowFixture.CreateAsync(commands);
        var run = CreateStoredRun($"flowrun-root-{Guid.NewGuid():N}", new FlowId("catalog"), FlowRunStatus.Pending);
        commands.Reset();

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            try
            {
                await fixture.Repository.CreateRunAsync(run, default);
                return true;
            }
            catch (FlowConcurrencyException)
            {
                return false;
            }
        })));

        Assert.AreEqual(1, outcomes.Count(created => created));
        // The winning transaction inserts exactly one Run and its empty projection cursor.
        Assert.AreEqual(2, commands.CommandTexts.Count(sql => sql.StartsWith("INSERT INTO \"FlowResources\"", StringComparison.Ordinal)));
        Assert.IsNotNull(await fixture.Repository.GetRunExactAsync(run.Scope.ScopeRef, run.Id, default));
        var metrics = await fixture.Repository.ReadMetricsExactAsync(run.Scope.ScopeRef, run.Id, default);
        Assert.IsTrue(metrics.IsComplete);
        Assert.IsEmpty(metrics.Observations);
    }

    [TestMethod]
    public async Task SqliteFlowRunEventsHaveUniqueSequencesDuringConcurrentAppends()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        const string runId = "concurrent-events";
        const int count = 24;
        var scope = TestScope.ScopeRef;
        var writes = Enumerable.Range(0, count).Select(index => Task.Run(() =>
            fixture.Repository.AppendRunEventAsync(new FlowRunEvent(scope, runId, 0, FlowRunEventType.FlowRunCreated,
                null, JsonSerializer.SerializeToElement(index), Now), default))).ToArray();

        await Task.WhenAll(writes);
        var stored = await fixture.Repository.ListRunEventsExactAsync(scope, runId, 0, default);
        CollectionAssert.AreEqual(Enumerable.Range(1, count).Select(value => (long)value).ToArray(),
            stored.Select(value => value.Sequence).ToArray());
        CollectionAssert.AreEquivalent(Enumerable.Range(0, count).ToArray(),
            stored.Select(value => value.Payload!.Value.GetInt32()).ToArray());

        var run = CreateStoredRun(runId, new FlowId("catalog"), FlowRunStatus.Pending);
        await fixture.Repository.CreateRunAsync(run, default);
        var next = await fixture.Repository.AppendRunEventAsync(stored[0], default);
        Assert.AreEqual(count + 1L, next.Sequence);
        Assert.IsTrue((await fixture.Repository.ReadMetricsExactAsync(scope, runId, default)).IsComplete);
        await Assert.ThrowsExactlyAsync<FlowConcurrencyException>(() => fixture.Repository.CreateRunAsync(run, default));
    }

    [TestMethod]
    public async Task SqliteRecoveryPagesFilterInSqlAndKeepTheirCursorAfterUpdatesAndDeletion()
    {
        var commands = new FlowCommandInterceptor();
        var clock = new AdvancingTimeProvider(Now);
        await using var fixture = await FlowFixture.CreateAsync(commands, clock);
        var expected = new List<FlowRunKey>();
        foreach (var scope in new[] { TestScope, FlowRunScope.Instance(TestScope.PrincipalId), FlowRunScope.Tenant(TestScope.TenantId, TestScope.PrincipalId) })
        {
            for (var index = 0; index < 32; index++)
            {
                var status = (FlowRunStatus)(index % Enum.GetValues<FlowRunStatus>().Length);
                var run = CreateStoredRun($"same-id-{index:D4}", new("recovery"), status) with { Scope = scope, WorkspaceId = scope.WorkspaceId };
                await fixture.Repository.CreateRunAsync(run, default);
                if (!status.IsTerminal()) expected.Add(new(scope.ScopeRef, run.Id));
            }
        }

        var actual = new List<FlowRunKey>();
        FlowRunKey? after = null;
        while (true)
        {
            commands.Reset();
            var page = await fixture.Repository.ListRecoverableRunsAsync(after, 7, default);
            Assert.HasCount(1, commands.CommandTexts);
            var sql = commands.CommandTexts[0];
            StringAssert.Contains(sql, "LIMIT");
            StringAssert.Contains(sql, "\"Status\"");
            Assert.IsFalse(sql.Contains("\"Payload\"", StringComparison.Ordinal), "Recovery pages should only read keys, not run payloads.");
            Assert.IsFalse(sql.Contains("OFFSET", StringComparison.Ordinal));
            actual.AddRange(page);
            clock.Advance(TimeSpan.FromSeconds(1));
            foreach (var key in page)
            {
                var run = (await fixture.Repository.GetRunExactAsync(key.ScopeRef, key.RunId, default))!;
                var terminal = await fixture.Repository.UpdateRunAsync(run.Value with { Status = FlowRunStatus.Succeeded }, run.ETag, default);
                await fixture.Repository.DeleteRunExactAsync(key.ScopeRef, key.RunId, terminal.ETag, default);
            }
            if (page.Count < 7) break;
            after = page[^1];
        }

        CollectionAssert.AreEquivalent(expected.ToArray(), actual.ToArray());
    }

    [TestMethod]
    public async Task SqliteFlowRunPaginationFiltersAndBoundsEveryPageInSql()
    {
        var commands = new FlowCommandInterceptor();
        var clock = new AdvancingTimeProvider(Now);
        await using var fixture = await FlowFixture.CreateAsync(commands, clock);
        var firstFlow = new FlowId("first-flow");
        var secondFlow = new FlowId("second-flow", new ResourceNamespace("team-a"));
        var runs = new List<FlowRun>();
        for (var index = 0; index < 421; index++)
        {
            var flowId = index % 2 == 0 ? firstFlow : secondFlow;
            var status = (FlowRunStatus)(index % Enum.GetValues<FlowRunStatus>().Length);
            var run = CreateStoredRun($"run-{index:D4}", flowId, status);
            runs.Add(run);
            await fixture.Repository.CreateRunAsync(run, default);
        }
        var changed = runs[0] with { Status = FlowRunStatus.Failed };
        var stored = await fixture.Repository.GetRunAsync(TestScope, changed.Id, default);
        await fixture.Repository.UpdateRunAsync(changed, stored!.ETag, default);
        runs[0] = changed;

        commands.Reset();
        var actual = await ReadAllAsync(firstFlow, FlowRunStatus.Succeeded, 23);
        var expected = runs.Where(value => value.FlowId == firstFlow && value.Status == FlowRunStatus.Succeeded)
            .OrderByDescending(value => value.Id, StringComparer.Ordinal)
            .Select(value => value.Id)
            .ToArray();

        CollectionAssert.AreEqual(expected, actual.Select(value => value.Value.Id).ToArray());
        Assert.AreEqual(actual.Count, actual.Select(value => value.Value.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.IsTrue(commands.CommandTexts.All(value => value.Contains("LIMIT", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(commands.CommandTexts.All(value => value.Contains("\"Status\" =", StringComparison.Ordinal)));
        Assert.IsTrue(commands.CommandTexts.All(value => value.Contains("\"Namespace\" =", StringComparison.Ordinal)));
        Assert.IsTrue(commands.CommandTexts.All(value => value.Contains("\"FlowId\" =", StringComparison.Ordinal)));
        AssertQueriesAreScoped();

        commands.Reset();
        var failed = await ReadAllAsync(null, FlowRunStatus.Failed, 31);
        CollectionAssert.AreEqual(
            runs.Where(value => value.Status == FlowRunStatus.Failed).OrderByDescending(value => value.Id, StringComparer.Ordinal).Select(value => value.Id).ToArray(),
            failed.Select(value => value.Value.Id).ToArray());
        Assert.IsTrue(commands.CommandTexts.All(value => value.Contains("LIMIT", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(commands.CommandTexts.All(value => value.Contains("\"Status\" =", StringComparison.Ordinal)));
        AssertQueriesAreScoped();

        commands.Reset();
        var all = await ReadAllAsync(null, null, 37);
        CollectionAssert.AreEqual(
            runs.OrderByDescending(value => value.Id, StringComparer.Ordinal).Select(value => value.Id).ToArray(),
            all.Select(value => value.Value.Id).ToArray());
        Assert.AreEqual(runs.Count, all.Select(value => value.Value.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.IsTrue(commands.CommandTexts.All(value => value.Contains("LIMIT", StringComparison.OrdinalIgnoreCase)));
        AssertQueriesAreScoped();

        void AssertQueriesAreScoped()
        {
            Assert.IsTrue(commands.CommandTexts.All(value => value.Contains("\"TenantId\" =", StringComparison.Ordinal)));
            Assert.IsTrue(commands.CommandTexts.All(value => value.Contains("\"PrincipalId\" =", StringComparison.Ordinal)));
        }

        async Task<IReadOnlyList<Agentstration.Flows.Storage.Abstractions.StoredFlowRun>> ReadAllAsync(
            FlowId? flowId,
            FlowRunStatus? status,
            int take)
        {
            var items = new List<Agentstration.Flows.Storage.Abstractions.StoredFlowRun>();
            for (var skip = 0; ; skip += take)
            {
                var page = await fixture.Repository.ListRunsAsync(TestScope, flowId, status, skip, take, default);
                items.AddRange(page.Items);
                if (!page.HasMore) return items;
            }
        }
    }

    [TestMethod]
    public async Task SqliteOperationalFlowQueryFiltersNativeIdentityAndActorBeforeTakingBoundedSample()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var uid = Guid.NewGuid();
        var run = CreateStoredRun("own-attested", new("same-name"), FlowRunStatus.Pending);
        run = run with { DefinitionSnapshot = run.DefinitionSnapshot with { ResourceUid = uid, ScopeRef = ResourceScopeRef.Instance } };
        await fixture.Repository.CreateRunAsync(run, default);
        for (var index = 0; index < 6; index++)
        {
            var foreign = run with { Id = $"foreign-{index}" };
            foreign = index switch
            {
                0 => foreign with { DefinitionSnapshot = run.DefinitionSnapshot with { ResourceUid = Guid.NewGuid() } },
                1 => foreign with { DefinitionSnapshot = run.DefinitionSnapshot with { ResourceUid = null } },
                2 => foreign with { Scope = run.Scope with { PrincipalId = Guid.NewGuid() } },
                3 => foreign with { DefinitionSnapshot = run.DefinitionSnapshot with { ScopeRef = run.Scope.ScopeRef } },
                4 => foreign with { Scope = run.Scope with { LogicalScopeRef = ResourceScopeRef.Instance } },
                _ => foreign with { FlowVersion = "999.0.0" }
            };
            await fixture.Repository.CreateRunAsync(foreign, default);
        }
        var page = await fixture.Repository.ListRunsByIdentityAsync(new(run.Scope, ResourceScopeRef.Instance,
            run.FlowId.Namespace, uid, run.FlowVersion, DateTimeOffset.MinValue, 1), default);
        Assert.HasCount(1, page.Items); Assert.IsFalse(page.HasMore);
        Assert.AreEqual(run.Id, page.Items[0].Value.Id);
    }

    [TestMethod]
    public async Task SqliteAgentBindingQueryFiltersTargetIdentityAndActorBeforeLimitAcrossFlowNamespaces()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var uid = Guid.NewGuid(); var revision = Guid.NewGuid(); var targetNs = ResourceNamespace.Parse("agents");
        var binding = new RuntimeExecutionBinding
        {
            ParticipantId = "participant",
            AgentNamespace = targetNs,
            AgentScopeRef = ResourceScopeRef.Instance,
            AgentUid = uid,
            RevisionUid = revision,
            AgentResourceId = "same-name",
            AgentGeneration = 2,
            RevisionId = "revision-v2",
            DeploymentId = "deployment",
            DefinitionHash = "agent-hash",
            RuntimeProfileName = "metadata-only",
            ModelProfileName = "metadata-only"
        };
        var run = CreateStoredRun("own-binding", new("consumer", ResourceNamespace.Parse("flows")), FlowRunStatus.Pending)
            with
        { RuntimeBindings = [binding] };
        await fixture.Repository.CreateRunAsync(run, default);
        for (var index = 0; index < 8; index++)
        {
            var other = binding;
            var foreign = run with { Id = $"foreign-binding-{index}" };
            foreign = index switch
            {
                0 => foreign with { Scope = run.Scope with { PrincipalId = Guid.NewGuid() } },
                1 => foreign with { Scope = run.Scope with { LogicalScopeRef = ResourceScopeRef.Instance } },
                2 => foreign with { RuntimeBindings = [other with { AgentUid = Guid.NewGuid() }] },
                3 => foreign with { RuntimeBindings = [other with { RevisionUid = Guid.NewGuid() }] },
                4 => foreign with { RuntimeBindings = [other with { AgentNamespace = ResourceNamespace.Default }] },
                5 => foreign with { RuntimeBindings = [other with { AgentScopeRef = run.Scope.ScopeRef }] },
                6 => foreign with { RuntimeBindings = [other with { AgentGeneration = 1 }] },
                _ => foreign with { RuntimeBindings = [other with { DefinitionHash = "different" }] }
            };
            await fixture.Repository.CreateRunAsync(foreign, default);
        }
        var page = await fixture.Repository.ListRunsByAgentBindingAsync(new(run.Scope, ResourceScopeRef.Instance, targetNs,
            uid, revision, 2, "agent-hash", DateTimeOffset.MinValue, 1), default);
        Assert.HasCount(1, page.Items); Assert.IsFalse(page.HasMore);
        Assert.AreEqual(run.Id, page.Items[0].Value.Id);
        Assert.IsEmpty((await fixture.Repository.ListRunsByAgentBindingAsync(new(run.Scope, ResourceScopeRef.Instance, targetNs,
            uid, Guid.NewGuid(), 2, "agent-hash", DateTimeOffset.MinValue, 1), default)).Items);
    }

    private static FlowRun CreateStoredRun(string id, FlowId flowId, FlowRunStatus status)
    {
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "assistant"));
        var version = new FlowVersion(ResourceScopeRef.Workspace(TestScope.WorkspaceId.Value), flowId, "1.0.0", null, definition, new Dictionary<string, string>(), Now);
        return new FlowRun
        {
            WorkspaceId = TestScope.WorkspaceId,
            Id = id,
            FlowId = flowId,
            FlowVersion = version.Version,
            Status = status,
            Trigger = FlowRunTrigger.Manual,
            Scope = TestScope,
            Input = JsonSerializer.SerializeToElement(new { prompt = id }),
            CreatedAt = Now,
            DefinitionSnapshot = version
        };
    }

    private sealed class FlowCommandInterceptor : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _commandTexts = new();
        public IReadOnlyList<string> CommandTexts => _commandTexts.ToArray();
        public void Reset() => _commandTexts.Clear();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            _commandTexts.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
