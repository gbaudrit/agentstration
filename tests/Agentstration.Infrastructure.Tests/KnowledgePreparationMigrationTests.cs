using System.Text.Json;
using Agentstration.DataSpaces;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task PreparationRetriesRejectChangedQueryAndToolCallersShareThePendingSnapshot()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var f = new Fixture(structured: true);
        using var scope = f.Push();
        var artifact = f.Snapshot.Artifacts.Single();
        var publication = artifact.Content!.DataSpace!;
        var owner = f.Source.ScopeRef!.Value;
        var evidence = ContributionInput("input", Guid.NewGuid()) with
        {
            AcquiredAt = f.Clock.GetUtcNow(),
            AcquiredArtifacts = [new() { ArtifactId = artifact.ArtifactId, Kind = KnowledgeArtifactKind.Durable,
                Disposition = KnowledgeArtifactDisposition.Publishable }]
        };
        var dependency = new ResolvedKnowledgeDataSourceBinding
        {
            BindingName = evidence.BindingName,
            DataSourceScopeRef = owner,
            DataSourceNamespace = evidence.DataSourceNamespace,
            DataSourceName = evidence.DataSourceName,
            DataSourceUid = evidence.DataSourceUid,
            DataSourceGeneration = evidence.DataSourceGeneration,
            DataSpace = new(publication.Address, publication.DataSpaceUid, publication.ModelRevisionUid),
            EntitySetUid = publication.EntitySetUid
        };
        var binding = new KnowledgeDataSourceBinding { Name = "input", DataSource = new(dependency.DataSourceName, owner), MaximumAge = TimeSpan.FromHours(1) };
        var flow = new ResolvedKnowledgeFlowBinding("knowledge-projection-builtin", ResourceNamespace.Default, "1", false,
            JsonSerializer.SerializeToElement(new { type = "object" }), KnowledgeBuiltinSchemas.ArtifactManifestOutput,
            KnowledgeFlowContracts.Projection)
        { ScopeRef = owner };
        var source = f.Source with
        {
            Definition = f.Source.Definition with { DataSources = [binding], ProjectionFlow = new() { Name = flow.Name, ScopeRef = owner } },
            Composition = new() { ProjectionFlow = flow, DataSources = [dependency], DependencyHash = "pinned" }
        };
        f.Store.Add(source);
        f.Documents.Page = new([new(publication.Members.Single().Id, "v1", JsonSerializer.SerializeToElement(new { value = 1 }))], []);

        var flows = new Mock<IKnowledgeFlowResolver>(MockBehavior.Loose);
        flows.Setup(resolver => resolver.ValidatePinnedAsync(flow, CancellationToken.None)).Returns(Task.CompletedTask);
        var inputs = new Mock<IKnowledgeProjectionInputResolver>(MockBehavior.Loose);
        inputs.Setup(resolver => resolver.ResolveForProjectionAsync(owner, source.Namespace, binding, dependency,
            null, It.IsAny<string>(), It.IsAny<string>(), null, CancellationToken.None)).ReturnsAsync(evidence);
        inputs.Setup(resolver => resolver.ReleaseAsync(evidence, CancellationToken.None)).Returns(Task.CompletedTask);
        var output = JsonSerializer.SerializeToElement(new { artifacts = new[] { new { artifactId = artifact.ArtifactId, kind = "durable", disposition = "publishable" } } });
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Mock<IKnowledgeProjectionFlowGateway>(MockBehavior.Loose);
        gateway.Setup(runner => runner.ExecuteAsync(It.Is<KnowledgeProjectionFlowRunRequest>(request => request.Flow == flow
            && request.WorkspaceId == f.Caller.WorkspaceId), CancellationToken.None))
            .Returns(async (KnowledgeProjectionFlowRunRequest request, CancellationToken token) =>
            {
                await completion.Task.WaitAsync(ct);
                return new KnowledgeProjectionFlowRunResult(request.RunId, KnowledgeProjectionState.Succeeded, output, null, null, f.Clock.GetUtcNow());
            });
        var artifacts = new Mock<IKnowledgeSnapshotArtifactResolver>(MockBehavior.Loose);
        artifacts.Setup(resolver => resolver.ResolveAsync(f.Caller.WorkspaceId,
            It.Is<IReadOnlyList<string>>(ids => ids.Count == 1 && ids[0] == artifact.ArtifactId), CancellationToken.None))
            .ReturnsAsync([new(artifact.ArtifactId, artifact.ProducerFlowRunId, artifact.ProducerFlowStepId!, artifact.StorageFlowRunId,
                artifact.MediaType, artifact.Length, artifact.Sha256, artifact.Provenance) { Content = artifact.Content }]);
        var scopeWrites = new Mock<IResourceScopeOperations>(MockBehavior.Loose);
        scopeWrites.Setup(operations => operations.WriteAsync(It.Is<KnowledgeProjectionResource>(projection => projection.KnowledgeSourceUid == source.Uid),
            owner, AuthorizationPermissions.RunsExecute, It.IsAny<Func<CancellationToken, Task<StoredResource<KnowledgeProjectionResource>>>>(), CancellationToken.None))
            .Returns((Resource _, ResourceScopeRef _, string _, Func<CancellationToken, Task<StoredResource<KnowledgeProjectionResource>>> write,
                CancellationToken token) => write(token));
        var projections = new KnowledgeProjectionService(f.Store, scopeWrites.Object, f.Context, f.Context, f.Authorization,
            f.Sources, flows.Object, inputs.Object, gateway.Object, null!, artifacts.Object, new Audit(), f.Clock, null!);
        using var clock = new PreparationWaitClock();
        var access = f.CreateAccess(projections, clock);
        var query = new KnowledgeDocumentQueryRequest { Query = JsonSerializer.SerializeToElement(new { }) };
        var tool = new KnowledgeDocumentQueryMcpTool(access, f.Sources, f.Context);
        var invocation = new InternalMcpToolInvocation(f.Caller.TenantId, new(f.Caller.WorkspaceId), f.Caller.PrincipalId,
            "knowledge-query", null, JsonSerializer.SerializeToElement(new
            {
                source = new { name = source.Name, @namespace = source.Namespace.Value, scopeRef = owner.Value, uid = source.Uid },
                request = new { query = query.Query }
            }), ToolDefinitionCallerKind.Agent);

        Task<JsonElement?[]> callers;
        string preparationId;
        try
        {
            var client = access.QueryDocumentsAsync(f.Id, query, ct);
            var clientTimer = await clock.ClientTimer.Task.WaitAsync(ct);
            Assert.IsTrue(clientTimer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
            var preparing = await client;
            Assert.AreEqual("preparing", preparing.State);
            Assert.IsNotNull(preparing.PreparationId);
            Assert.IsNotNull(preparing.RetryAfterMilliseconds);
            Assert.IsNull(preparing.SnapshotId);
            preparationId = preparing.PreparationId;

            var changed = await Assert.ThrowsExactlyAsync<KnowledgeAccessException>(() => access.QueryDocumentsAsync(f.Id,
                query with { PreparationId = preparationId, PageSize = 1 }, ct));
            Assert.AreEqual("knowledge_documents_preparation_parameters", changed.Code);

            var agent = tool.ExecuteAsync(invocation, ct);
            var mcp = tool.ExecuteAsync(invocation with { CallId = "mcp-query", CallerKind = ToolDefinitionCallerKind.Mcp }, ct);
            var flowAgent = tool.ExecuteAsync(invocation with { CallId = "flow-query", CallerKind = ToolDefinitionCallerKind.Flow, CallerId = "agent:fixture" }, ct);
            callers = Task.WhenAll(agent, mcp, flowAgent);
            for (var index = 0; index < 3; index++) await clock.ToolTimers.WaitAsync(ct);
            Assert.IsFalse(agent.IsCompleted);
            Assert.IsFalse(mcp.IsCompleted);
            Assert.IsFalse(flowAgent.IsCompleted);
        }
        finally { completion.TrySetResult(); }

        var results = await callers.WaitAsync(ct);
        var ready = await access.QueryDocumentsAsync(f.Id, query with { PreparationId = preparationId }, ct);
        Assert.AreEqual("ready", ready.State);
        Assert.AreNotEqual(f.Snapshot.Name, ready.SnapshotId);
        Assert.AreEqual(ready.SnapshotId, (await f.Snapshots.GetActiveAsync(f.Id, ct))!.Snapshot.Name);
        foreach (var result in results)
        {
            Assert.IsNotNull(result);
            Assert.AreEqual("ready", result.Value.GetProperty("state").GetString());
            Assert.AreEqual(ready.SnapshotId, result.Value.GetProperty("snapshotId").GetString());
            Assert.AreEqual(1, result.Value.GetProperty("documentPage").GetProperty("documents")[0].GetProperty("value").GetProperty("value").GetInt32());
        }
        Assert.HasCount(1, await projections.ListAsync(f.Id, ct));
        gateway.Verify(runner => runner.ExecuteAsync(It.IsAny<KnowledgeProjectionFlowRunRequest>(), CancellationToken.None), Times.Once());
    }

    private sealed class PreparationWaitClock : TimeProvider, IDisposable
    {
        private readonly KnowledgeAccessOptions options = new();
        public TaskCompletionSource<ITimer> ClientTimer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SemaphoreSlim ToolTimers { get; } = new(0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == options.ClientPreparationWait && !ClientTimer.Task.IsCompleted)
            {
                var timer = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
                ClientTimer.TrySetResult(timer);
                return timer;
            }
            if (dueTime != options.ToolPreparationWait) return base.CreateTimer(callback, state, dueTime, period);
            var toolTimer = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            ToolTimers.Release();
            return toolTimer;
        }

        public void Dispose() => ToolTimers.Dispose();
    }
}
