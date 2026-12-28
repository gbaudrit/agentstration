using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.SystemGraph.Contracts;
using Agentstration.SystemOperations.Contracts;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class SystemOperationsApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    public async Task SqliteOverlayAndPrivateOrderedStreamUseNativeIdentityAndClearDeletedRoot()
    {
        await using var factory = Factory();
        var current = await GetBootstrapContextAsync(factory);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var resources = factory.Services.GetRequiredService<IResourceStore>();
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var owner = ResourceScopeRef.Workspace(current.WorkspaceId);
        var ns = ResourceNamespace.Parse("operations-fixture");
        StoredResource<AgentResource> agent;
        RuntimeRun run;
        using (scopes.PushSystem())
        {
            agent = await resources.PutExactAsync(owner, new AgentResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = AgentResourceKinds.Agent,
                ScopeRef = owner,
                Metadata = new() { Name = "same-name", Namespace = ns },
                Generation = 1,
                Definition = new() { DisplayName = "Safe", Instructions = "private-instructions", ModelProfile = new("metadata-only") }
            }, null, true, default);
            var scope = RuntimeRunScope.Workspace(current.TenantId, new(current.WorkspaceId), current.PrincipalId);
            run = new RuntimeRun
            {
                Id = "attested-run",
                Name = "attested-run",
                WorkspaceId = scope.WorkspaceId,
                Scope = scope,
                Properties = new()
                {
                    Agent = new("same-name", 1) { ResourceUid = agent.Value.Uid, ScopeRef = owner, Namespace = ns },
                    Scope = scope,
                    Input = new() { Messages = [new(RuntimeMessageRole.User, "private-input")] },
                    Execution = new()
                },
                Status = new()
                {
                    State = RuntimeRunState.Succeeded,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-5),
                    StartedAt = DateTimeOffset.UtcNow.AddSeconds(-4),
                    CompletedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                    InputTokens = 11,
                    OutputTokens = 5
                }
            };
            await runs.CreateAsync(run, default);
            await runs.CreateAsync(run with
            {
                Id = "homonym-run",
                Name = "homonym-run",
                Properties = run.Properties with
                { Agent = run.Properties.Agent with { ResourceUid = Guid.NewGuid() } }
            }, default);
        }
        using var client = factory.CreateClient(); SelectConsoleContext(client, owner);
        var root = SystemGraphIds.Definition(agent.Value.Uid);
        var path = $"/api/system-operations?root={Uri.EscapeDataString(root)}&namespace={ns.Value}";
        using (var response = await client.GetAsync(path))
        {
            response.EnsureSuccessStatusCode();
            Assert.IsTrue(response.Headers.CacheControl?.NoStore);
            var json = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("private-input", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-instructions", json, StringComparison.Ordinal);
            var snapshot = JsonSerializer.Deserialize<SystemOperationalSnapshot>(json, JsonSerializerOptions.Web)!;
            Assert.IsNotNull(snapshot.Facts);
            CollectionAssert.AreEqual(new[] { "attested-run" }, snapshot.Facts.Runs.Select(run => run.RunId).ToArray());
            Assert.AreEqual(owner, snapshot.Facts.DataScope);
            Assert.AreEqual(1, snapshot.Facts.Metrics!.ObservedSucceeded);
            Assert.AreEqual("complete", snapshot.Facts.Runs.Single().TokenCoverage);
            Assert.AreEqual(11L, snapshot.Facts.Metrics.ReportedInputTokens);
            Assert.AreEqual(5L, snapshot.Facts.Metrics.ReportedOutputTokens);
            Assert.AreEqual("reported-complete", snapshot.Facts.Metrics.TokenCoverage);
        }
        using (var invalid = await client.GetAsync(path + "&maximumRuns=101")) Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        await using var connection = new HubConnectionBuilder().WithUrl(new Uri(client.BaseAddress!, "/hubs/system-operations?context=" + Uri.EscapeDataString(owner.Value)),
            options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.Headers["X-Agentstration-Context"] = owner.Value;
            }).Build();
        // Bound connection setup and each frame independently of earlier metadata reads.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var query = new SystemOperationsQuery(root, ns);
        await connection.StartAsync(deadline.Token);
        Guid initialEpoch;
        await using (var initial = connection.StreamAsync<SystemOperationsFrame>("WatchAsync", query, deadline.Token).GetAsyncEnumerator(deadline.Token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            Assert.IsTrue(await initial.MoveNextAsync());
            Assert.AreEqual("snapshot", initial.Current.Kind);
            Assert.AreEqual(root, initial.Current.Upsert!.NodeId);
            CollectionAssert.AreEqual(new[] { "attested-run" }, initial.Current.Upsert.Runs.Select(run => run.RunId).ToArray());
            initialEpoch = initial.Current.Epoch;
        }

        // A new transport subscription must start from a fresh authorized snapshot.
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await connection.StopAsync(deadline.Token);
        using (scopes.PushSystem())
            await runs.CreateAsync(run with { Id = "during-disconnect", Name = "during-disconnect" }, deadline.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await connection.StartAsync(deadline.Token);
        await using var stream = connection.StreamAsync<SystemOperationsFrame>("WatchAsync", query, deadline.Token).GetAsyncEnumerator(deadline.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        Assert.IsTrue(await stream.MoveNextAsync());
        var first = stream.Current;
        Assert.AreEqual("snapshot", first.Kind); Assert.AreEqual(1L, first.Sequence);
        Assert.AreNotEqual(initialEpoch, first.Epoch);
        Assert.AreEqual(0L, first.BaseSequence);
        Assert.AreEqual(root, first.Upsert!.NodeId);
        Assert.AreEqual(owner, first.Upsert.DataScope);
        CollectionAssert.AreEquivalent(new[] { "attested-run", "during-disconnect" }, first.Upsert.Runs.Select(run => run.RunId).ToArray());
        Assert.AreEqual(2, first.Upsert.Metrics!.ObservedSucceeded);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using (scopes.PushSystem())
            await resources.DeleteExactAsync(new(owner, ns, AgentResourceKinds.Agent, "same-name"), agent.ETag, default);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(first.Epoch, stream.Current.Epoch);
        Assert.AreEqual(2L, stream.Current.Sequence);
        Assert.IsTrue(stream.Current.Clear); Assert.IsNull(stream.Current.Upsert);
        using var missing = await client.GetAsync(path);
        missing.EnsureSuccessStatusCode();
        Assert.IsNull((await missing.Content.ReadFromJsonAsync<SystemOperationalSnapshot>())!.Facts);
    }

    [TestMethod]
    public async Task FlowOverlayDoesNotTreatStoredStepTotalsAsCompleteAttemptCoverage()
    {
        await using var factory = Factory();
        var current = await GetBootstrapContextAsync(factory);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var repository = factory.Services.GetRequiredService<IFlowRepository>();
        var owner = ResourceScopeRef.Workspace(current.WorkspaceId);
        var scope = FlowRunScope.Workspace(current.TenantId, new(current.WorkspaceId), current.PrincipalId);
        var ns = ResourceNamespace.Parse("operations-flow-fixture");
        var flowId = new FlowId("usage-flow", ns);
        var definition = new DirectFlowDefinition(new(FlowTargetKind.Agent, "metadata-only"));
        var metadata = new Dictionary<string, string>();
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        Guid flowUid;
        using (scopes.PushSystem())
        {
            var flow = await repository.CreateAsync(new(owner, flowId, "Usage flow", null, "2.0", true, "2.0", definition, metadata, now, now), default);
            flowUid = flow.Value.Uid;
            var first = new FlowVersion(owner, flowId, "1.0", null, definition, metadata, now, DefinitionHash: "usage-v1") { ResourceUid = flowUid };
            var second = first with { Version = "2.0", DefinitionHash = "usage-v2" };
            await repository.CreateVersionAsync(first, default);
            await repository.CreateVersionAsync(second, default);

            var failedAttempt = Guid.NewGuid();
            var successfulAttempt = Guid.NewGuid();
            var retried = new FlowRun
            {
                Id = "retried-run",
                Scope = scope,
                WorkspaceId = scope.WorkspaceId,
                FlowId = flowId,
                FlowVersion = first.Version,
                DefinitionSnapshot = first,
                DefinitionHash = first.DefinitionHash,
                Status = FlowRunStatus.Succeeded,
                Input = JsonSerializer.SerializeToElement(new { }),
                CreatedAt = now,
                StartedAt = now,
                CompletedAt = now,
                Steps = [new() { StepName = "collect", StepType = "agent", Status = FlowStepRunStatus.Succeeded,
                    StartedAt = now, CompletedAt = now, Attempt = 2, Usage = new(7, 3, 10), UsageStepExecutionId = successfulAttempt }]
            };
            var stored = await repository.CreateRunAsync(retried, default);
            await repository.AppendRunEventAsync(new(owner, retried.Id, 0, FlowRunEventType.StepRunFailed, "collect", null, now)
            { StepExecutionId = failedAttempt }, default);
            var call = new FlowModelCall(Guid.NewGuid(), "metadata-only", null, now, true, false, false, new(7, 3, 10)) { StepExecutionId = successfulAttempt };
            await repository.AppendRunEventAsync(new(owner, retried.Id, 0, FlowRunEventType.ModelCallCompleted, "collect",
                JsonSerializer.SerializeToElement(call, JsonSerializerOptions.Web), now), default);
            await repository.AppendRunEventAsync(new(owner, retried.Id, 0, FlowRunEventType.StepRunCompleted, "collect", null, now)
            { StepExecutionId = successfulAttempt }, default);

            var events = await repository.ListRunEventsExactAsync(owner, retried.Id, 0, default);
            var journalUsage = FlowRunUsageMetrics.Project(retried, events, FlowRunUsageMetrics.ReadModelCalls(events));
            Assert.AreEqual(ExecutionMetricCoverage.Partial, journalUsage.Input.Coverage);
            Assert.AreEqual(ExecutionMetricCoverage.Partial, journalUsage.Output.Coverage);
            // Legacy documents can report a complete logical step despite missing counters for an attempt.
            var storedStepTotal = new FlowRunTokenUsageTotal(7, 3, 10, FlowRunTokenUsageCoverage.Complete, 1, 1);
            var legacyUsage = new FlowRunTokenUsage(FlowRunTokenUsageState.Final, storedStepTotal, storedStepTotal);
            await repository.UpdateRunAsync(retried with { TokenUsage = legacyUsage }, stored.ETag, default);
            await repository.CreateRunAsync(retried with { Id = "foreign-run", Scope = scope with { PrincipalId = Guid.NewGuid() } }, default);
            await repository.CreateRunAsync(retried with
            {
                Id = "unmeasured-run",
                FlowVersion = second.Version,
                DefinitionSnapshot = second,
                DefinitionHash = second.DefinitionHash,
                Steps = []
            }, default);
        }

        using var client = factory.CreateClient(); SelectConsoleContext(client, owner);
        async Task<SystemOperationalFacts> ReadPublicationAsync(string version)
        {
            var root = SystemGraphIds.Publication(flowUid, version);
            var snapshot = await client.GetFromJsonAsync<SystemOperationalSnapshot>(
                $"/api/system-operations?root={Uri.EscapeDataString(root)}&namespace={ns.Value}");
            Assert.IsNotNull(snapshot?.Facts);
            return snapshot.Facts;
        }

        var measured = await ReadPublicationAsync("1.0");
        var retry = measured.Runs.Single();
        Assert.AreEqual("retried-run", retry.RunId);
        Assert.AreEqual("partial", retry.TokenCoverage);
        Assert.AreEqual(7L, measured.Metrics!.ReportedInputTokens);
        Assert.AreEqual(3L, measured.Metrics.ReportedOutputTokens);
        Assert.AreEqual("reported-partial", measured.Metrics.TokenCoverage);

        var unmeasured = await ReadPublicationAsync("2.0");
        var unknown = unmeasured.Runs.Single();
        Assert.AreEqual("unmeasured-run", unknown.RunId);
        Assert.AreEqual("unavailable", unknown.TokenCoverage);
        Assert.IsNull(unmeasured.Metrics!.ReportedInputTokens);
        Assert.IsNull(unmeasured.Metrics.ReportedOutputTokens);
        Assert.AreEqual("unavailable", unmeasured.Metrics.TokenCoverage);
    }
}
