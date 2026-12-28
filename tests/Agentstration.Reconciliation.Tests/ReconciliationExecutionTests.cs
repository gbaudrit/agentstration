using Agentstration.Reconciliation.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Reconciliation.Tests;

[TestClass]
public sealed class ReconciliationExecutionTests
{
    [TestMethod]
    [DataRow("ToolSet", "tool-set-publication-reviewed", "publish", "2.0")]
    [DataRow("ToolDefinition", "tool-relay-publication-reviewed", "publish", "2.0")]
    [DataRow("AgentRevision", "agent-tool-set-adoption-reviewed", "adopt", "2")]
    public async Task ResumingSelectedPublicationUsesOnlyTheSameFamilyAction(string kind, string reason, string action, string publication)
    {
        var fixture = new Fixture(kind);
        var review = await fixture.ReviewAsync();
        Assert.IsTrue(review.CanExecute);
        var step = review.Steps.Single();
        Assert.AreEqual(reason, step.Reason);
        Assert.AreEqual(fixture.Request.From, step.BeforeBindings.Single().Target);
        Assert.AreEqual(fixture.Request.To, step.AfterBindings.Single().Target);
        var command = new ReconciliationExecutionRequest(Guid.NewGuid(), fixture.Request, review.Digest);

        var initial = await fixture.Service().ExecuteAsync(command, default);
        Assert.AreEqual("retry-required", initial.Status);
        var resumed = await fixture.Service().ResumeAsync(command.OperationId, default);
        Assert.IsNotNull(resumed);
        Assert.AreEqual("completed", resumed.Status);
        Assert.AreEqual(action, resumed.Actions.Single().Action);
        Assert.AreEqual(publication, resumed.Actions.Single().Publication);
        Assert.AreEqual(0, fixture.AgentCalls);
        Assert.IsEmpty(fixture.FlowKeys);
        Assert.HasCount(2, fixture.PublicationKeys);
        Assert.AreEqual(fixture.PublicationKeys[0], fixture.PublicationKeys[1]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DownstreamToolSetFlowPreservesTheConfirmedAgentOnRefusalOrRetry(bool refuseFlow)
    {
        var fixture = new Fixture("AgentRevision", includeFlow: true) { RefuseToolSetFlow = refuseFlow };
        var review = await fixture.ReviewAsync();
        Assert.IsTrue(review.CanExecute);
        Assert.IsFalse(review.GloballyComplete);
        CollectionAssert.AreEqual(new[] { "agent-tool-set-adoption-reviewed", "flow-publication-reviewed" },
            review.Steps.Select(step => step.Reason).ToArray());
        var request = new ReconciliationExecutionRequest(Guid.NewGuid(), fixture.Request, review.Digest);

        var outcome = await fixture.Service().ExecuteAsync(request, default);
        Assert.AreEqual(refuseFlow ? "partial" : "retry-required", outcome.Status);
        Assert.AreEqual("published", outcome.Actions[0].Status);
        Assert.AreEqual("2", outcome.Actions[0].Publication);
        Assert.AreEqual(refuseFlow ? "blocked" : "retry-required", outcome.Actions[1].Status);

        var resumed = await fixture.Service().ResumeAsync(request.OperationId, default);
        Assert.IsNotNull(resumed);
        Assert.AreEqual(refuseFlow ? "partial" : "completed", resumed.Status);
        Assert.AreEqual(outcome.Actions[0], resumed.Actions[0]);
        Assert.AreEqual(refuseFlow ? null : "2.0", resumed.Actions[1].Publication);
        Assert.HasCount(1, fixture.PublicationKeys);
        Assert.HasCount(refuseFlow ? 1 : 2, fixture.FlowKeys);
        Assert.AreEqual(fixture.FlowKeys[0], fixture.FlowKeys[^1]);
        Assert.AreNotEqual(fixture.PublicationKeys[0], fixture.FlowKeys[0]);
    }

    [TestMethod]
    public async Task ResumingAfterAnUncertainFlowResponseRecoversTheSameActions()
    {
        var fixture = new Fixture();
        var review = await fixture.ReviewAsync();
        Assert.IsTrue(review.CanExecute);
        Assert.IsFalse(review.GloballyComplete);
        var command = new ReconciliationExecutionRequest(Guid.NewGuid(), fixture.Request, review.Digest);

        var uncertain = await fixture.Service().ExecuteAsync(command, default);
        Assert.AreEqual("retry-required", uncertain.Status);
        Assert.AreEqual("published", uncertain.Actions[0].Status);
        Assert.AreEqual("retry-required", uncertain.Actions[1].Status);

        var resumed = await fixture.Service().ResumeAsync(command.OperationId, default);
        Assert.IsNotNull(resumed);
        Assert.AreEqual("completed", resumed.Status);
        Assert.AreEqual("2.0", resumed.Actions[1].Publication);
        Assert.AreEqual(1, fixture.AgentCalls);
        Assert.AreEqual(2, fixture.FlowKeys.Count);
        Assert.AreEqual(fixture.FlowKeys[0], fixture.FlowKeys[1]);

        var conflict = await Assert.ThrowsExactlyAsync<ReconciliationPreviewException>(() => fixture.Service().ExecuteAsync(
            command with { ExpectedDigest = new string('A', 64) }, default));
        Assert.AreEqual("reconciliation_operation_identity_reused", conflict.Code);
    }

    [TestMethod]
    public async Task CancellingAnAdmittedAgentActionPreservesThePublicationAndStopsTheFlow()
    {
        var fixture = new Fixture();
        fixture.WaitForAgent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = await fixture.ReviewAsync();
        var command = new ReconciliationExecutionRequest(Guid.NewGuid(), fixture.Request, review.Digest);
        var execution = fixture.Service().ExecuteAsync(command, default);

        await fixture.AgentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var cancellation = await fixture.Service().CancelAsync(command.OperationId, default);
        Assert.IsNotNull(cancellation);
        Assert.AreEqual("cancelling", cancellation.Status);
        fixture.WaitForAgent.SetResult();

        var finished = await execution;
        Assert.AreEqual("cancelled", finished.Status);
        Assert.AreEqual("published", finished.Actions[0].Status);
        Assert.AreEqual("cancelled", finished.Actions[1].Status);
        Assert.IsEmpty(fixture.FlowKeys);
    }

    [TestMethod]
    public async Task ExpiredAttemptRefusalCannotEraseALaterConfirmedPublication()
    {
        var fixture = new Fixture { RejectSecondAgentAttempt = true };
        fixture.WaitForAgent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = await fixture.ReviewAsync();
        var command = new ReconciliationExecutionRequest(Guid.NewGuid(), fixture.Request, review.Digest);
        var execution = fixture.Service().ExecuteAsync(command, default);
        await fixture.AgentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var concurrent = await fixture.Service().ResumeAsync(command.OperationId, default);
        Assert.IsNotNull(concurrent);
        Assert.AreEqual("running", concurrent.Status);
        Assert.AreEqual(1, fixture.AgentCalls);

        fixture.Clock.Now += TimeSpan.FromMinutes(3);
        var uncertain = await fixture.Service().ResumeAsync(command.OperationId, default);
        Assert.IsNotNull(uncertain);
        Assert.AreEqual("retry-required", uncertain.Status);
        Assert.AreEqual("retry-required", uncertain.Actions[0].Status);
        Assert.IsEmpty(fixture.FlowKeys);

        fixture.WaitForAgent.SetResult();
        var published = await execution;
        Assert.AreEqual("published", published.Actions[0].Status);
        Assert.AreEqual("retry-required", published.Actions[1].Status);
        var completed = await fixture.Service().ResumeAsync(command.OperationId, default);
        Assert.IsNotNull(completed);
        Assert.AreEqual("completed", completed.Status);
        Assert.AreEqual(2, fixture.AgentCalls);
    }

    [TestMethod]
    public async Task RevokingWritePermissionStopsTheNextActionAndKeepsTheCommittedResultReadable()
    {
        var releaseAgent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture { CanWrite = false, WaitForAgent = releaseAgent };
        var service = fixture.Service();
        var review = await fixture.ReviewAsync();
        Assert.IsTrue(review.CanExecute);
        var command = new ReconciliationExecutionRequest(Guid.NewGuid(), fixture.Request, review.Digest);

        var beforeExecution = await Assert.ThrowsExactlyAsync<ReconciliationPreviewException>(() => service.ExecuteAsync(command, default));
        Assert.AreEqual("reconciliation_execution_forbidden", beforeExecution.Code);
        Assert.IsNull(await service.GetAsync(command.OperationId, default));

        fixture.CanWrite = true;
        var execution = service.ExecuteAsync(command, default);
        await fixture.AgentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.CanWrite = false;
        releaseAgent.SetResult();

        var afterAgent = await Assert.ThrowsExactlyAsync<ReconciliationPreviewException>(() => execution);
        Assert.AreEqual("reconciliation_execution_forbidden", afterAgent.Code);
        var result = await service.GetAsync(command.OperationId, default);
        Assert.IsNotNull(result);
        Assert.AreEqual("published", result.Actions[0].Status);
        Assert.AreEqual("2", result.Actions[0].Publication);
        Assert.AreEqual("pending", result.Actions[1].Status);
        Assert.IsEmpty(fixture.FlowKeys);

        var resume = await Assert.ThrowsExactlyAsync<ReconciliationPreviewException>(() => service.ResumeAsync(command.OperationId, default));
        var cancel = await Assert.ThrowsExactlyAsync<ReconciliationPreviewException>(() => service.CancelAsync(command.OperationId, default));
        Assert.AreEqual("reconciliation_execution_forbidden", resume.Code);
        Assert.AreEqual("reconciliation_execution_forbidden", cancel.Code);

        fixture.CanWrite = true;
        var resumed = await service.ResumeAsync(command.OperationId, default);
        Assert.IsNotNull(resumed);
        Assert.AreEqual("retry-required", resumed.Status);
        Assert.AreEqual(result.Actions[0], resumed.Actions[0]);
        Assert.AreEqual("retry-required", resumed.Actions[1].Status);
        Assert.AreEqual(1, fixture.AgentCalls);
        Assert.HasCount(1, fixture.FlowKeys);
    }

    [TestMethod]
    public async Task StaleReviewAndRevokedVisibilityAreRejected()
    {
        var fixture = new Fixture();
        var review = await fixture.ReviewAsync();
        var command = new ReconciliationExecutionRequest(Guid.NewGuid(), fixture.Request, review.Digest);
        fixture.AuthorizationKey = "changed";
        var stale = await Assert.ThrowsExactlyAsync<ReconciliationPreviewException>(() => fixture.Service().ExecuteAsync(command, default));
        Assert.AreEqual("reconciliation_review_stale", stale.Code);
        Assert.AreEqual(0, fixture.AgentCalls);
        Assert.IsNull(await fixture.Service().GetAsync(command.OperationId, default));

        var fresh = await fixture.ReviewAsync();
        await fixture.Service().ExecuteAsync(command with { ExpectedDigest = fresh.Digest }, default);
        fixture.Visible = false;
        var denied = await Assert.ThrowsExactlyAsync<ReconciliationPreviewException>(() => fixture.Service().GetAsync(command.OperationId, default));
        Assert.AreEqual("reconciliation_execution_forbidden", denied.Code);
        Assert.AreEqual(1, fixture.AgentCalls);
    }

    private sealed class Fixture : ISystemGraphImpactService, ISystemGraphQueryService, ISystemGraphAuthorization,
        IReconciliationExecutionFamilies, IReconciliationExecutionStore
    {
        private readonly ResourceScopeRef owner = ResourceScopeRef.Instance;
        private readonly Guid actor = Guid.NewGuid();
        private readonly Dictionary<ReconciliationExecutionKey, ReconciliationExecutionEntry> entries = [];
        private readonly SystemGraphNode previous;
        private readonly SystemGraphNode current;
        private readonly SystemGraphNode agent;
        private readonly SystemGraphNode revision;
        private readonly SystemGraphNode flow;
        private readonly SystemGraphNode version;
        private readonly SystemGraphRelation[] relations;
        private readonly string? publicationKind;

        public Fixture(string? publicationKind = null, bool includeFlow = false)
        {
            this.publicationKind = publicationKind;
            if (publicationKind == "AgentRevision")
            {
                previous = Node(Guid.NewGuid(), "toolset", "ToolSet", "publication", new(Publication: "1.0")) with { Id = "old-set" };
                current = previous with { Id = "new-set", Evidence = new(Publication: "2.0") };
                agent = Node(Guid.NewGuid(), "agent", "Agent", "definition", new(2, "draft"));
                revision = Node(Guid.NewGuid(), "agent--000001", "AgentRevision", "publication", new(Publication: "1"));
                flow = includeFlow ? Node(Guid.NewGuid(), "flow", "Flow", "definition", new(ETag: "flow-etag")) : agent;
                version = includeFlow ? flow with { Id = "flow-version", State = "publication", Evidence = new(Publication: "1.0") } : revision;
                relations = includeFlow
                    ? [new(agent.Id, revision.Id, "publication"), new(revision.Id, previous.Id, "exact-dependency", "definition.toolSets"),
                        new(flow.Id, version.Id, "publication"), new(version.Id, revision.Id, "exact-dependency", "definition.targets[0]")]
                    : [new(agent.Id, revision.Id, "publication"), new(revision.Id, previous.Id, "exact-dependency", "definition.toolSets")];
                Request = includeFlow
                    ? new(previous.Id, current.Id, [version.Id, revision.Id], TargetVersions: new Dictionary<string, string> { [version.Id] = "2.0" })
                    : new(previous.Id, current.Id, [revision.Id]);
                return;
            }
            if (publicationKind is not null)
            {
                current = Node(Guid.NewGuid(), "current-tool", "Tool", "definition", new(2, "current"));
                previous = publicationKind == "ToolSet"
                    ? Node(Guid.NewGuid(), "old-tool", "Tool", "definition", new(1, "old"))
                    : current with { Id = "old-tool-generation", State = "recorded-generation", Evidence = new(1) };
                flow = Node(Guid.NewGuid(), "draft", publicationKind, "definition", new(1, "draft"));
                version = flow with { Id = "old-version", State = "publication", Evidence = new(1, Publication: "1.0") };
                agent = flow;
                revision = version;
                var field = publicationKind == "ToolSet" ? "members[search].tool" : "source.tool";
                relations = [new(flow.Id, version.Id, "publication"), new(version.Id, previous.Id, "exact-dependency", field)];
                Request = new(previous.Id, current.Id, [version.Id], TargetVersions: new Dictionary<string, string> { [version.Id] = "2.0" });
                return;
            }
            current = Node(Guid.NewGuid(), "profile", "ModelProfile", "definition", new(2, "p2"));
            previous = current with { Id = "profile-old", State = "recorded-generation", Evidence = new(1) };
            agent = Node(Guid.NewGuid(), "agent", "Agent", "definition", new(1, "a1"));
            revision = Node(Guid.NewGuid(), "agent-revision", "AgentRevision", "publication", new(Publication: "1", Hash: "old-agent"));
            flow = Node(Guid.NewGuid(), "flow", "Flow", "definition", new(ETag: "flow-etag"));
            version = flow with { Id = "flow-version", State = "publication", Evidence = new(ETag: "v1", Publication: "1.0", Hash: "old-flow") };
            relations =
            [
                new(previous.Id, current.Id, "generation-of"),
                new(agent.Id, revision.Id, "publication"),
                new(revision.Id, previous.Id, "exact-dependency", "definition.modelProfile"),
                new(flow.Id, version.Id, "publication"),
                new(version.Id, revision.Id, "exact-dependency", "definition.target")
            ];
            Request = new(previous.Id, current.Id, [revision.Id, version.Id], TargetVersions: new Dictionary<string, string> { [version.Id] = "2.0" });
        }

        public ReconciliationPreviewRequest Request { get; }
        public bool Visible { get; set; } = true;
        public bool CanWrite { get; set; } = true;
        public string AuthorizationKey { get; set; } = "actor";
        public int AgentCalls { get; private set; }
        public List<Guid> FlowKeys { get; } = [];
        public List<Guid> PublicationKeys { get; } = [];
        public TaskCompletionSource AgentStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? WaitForAgent { get; set; }
        public bool RejectSecondAgentAttempt { get; init; }
        public bool RefuseToolSetFlow { get; init; }
        public TestClock Clock { get; } = new();

        private ReconciliationPreviewService Preview() => new(this, this, this, this);
        public ReconciliationExecutionService Service() => new(Preview(), this, this, Clock);
        public Task<ReconciliationPreview> ReviewAsync() => Preview().PreviewAsync(Request, default);

        private SystemGraphNode Node(Guid uid, string name, string kind, string state, SystemGraphEvidence evidence) =>
            new(SystemGraphIds.Definition(uid), new(uid, owner, ResourceNamespace.Default, kind, name), state, evidence);

        public Task<SystemGraphChangeResult> CompareAsync(SystemGraphChangeQuery query, CancellationToken cancellationToken)
        {
            if (publicationKind is not null)
            {
                var downstream = publicationKind == "AgentRevision" && version != revision;
                var previousImpact = new SystemGraphImpactResult(downstream ? [previous, revision, version] : [previous, version],
                    downstream
                        ? [new([previous.Id, revision.Id], [relations[1]], "recorded-dependency-review"),
                            new([previous.Id, revision.Id, version.Id], [relations[1], relations[3]], "recorded-dependency-review")]
                        : [new([previous.Id, version.Id], [relations[1]], "recorded-dependency-review")], "snapshot",
                    DateTimeOffset.UnixEpoch, false, false, false, []);
                var currentImpact = previousImpact with { Nodes = [current], Paths = [] };
                var assessment = publicationKind switch
                {
                    "ToolSet" => "different-identities",
                    "AgentRevision" => "publication-compatibility-unknown",
                    _ => "generation-drift"
                };
                return Task.FromResult(new SystemGraphChangeResult(assessment, previousImpact, currentImpact));
            }
            var path = new SystemGraphImpactPath([current.Id, previous.Id, revision.Id, version.Id], relations, "generation-drift");
            var result = new SystemGraphImpactResult([previous, current, agent, revision, flow, version], [path], "snapshot",
                DateTimeOffset.UnixEpoch, false, false, false, []);
            return Task.FromResult(new SystemGraphChangeResult("generation-drift", result, result));
        }

        public Task<SystemGraphPage> QueryAsync(SystemGraphQuery query, CancellationToken cancellationToken) => Task.FromResult(
            new SystemGraphPage(new[] { previous, current, agent, revision, flow, version }.DistinctBy(node => node.Id).ToArray(),
                relations, "snapshot", DateTimeOffset.UnixEpoch,
                "partial", false, false, null));

        public Task<SystemGraphReadContext> GetContextAsync(CancellationToken cancellationToken) => Task.FromResult(new SystemGraphReadContext(AuthorizationKey, [owner]));
        public Task<SystemGraphAccess> EvaluateAsync(SystemGraphIdentity identity, SystemGraphReadContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SystemGraphImpactResult> AnalyzeAsync(SystemGraphImpactQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<SystemGraphContributorCoverage>> GetCoverageAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ReconciliationExecutionKey> GetOperationKeyAsync(Guid operationId, CancellationToken cancellationToken) =>
            Task.FromResult(new ReconciliationExecutionKey(actor, owner.Value, operationId));
        public Task<bool> HasCurrentWritePermissionAsync(ReconciliationExecutionKey key, CancellationToken cancellationToken) =>
            Task.FromResult(CanWrite && key.ActorId == actor && key.Scope == owner.Value);
        public Task<ReviewedReconciliationCohort?> ReviewAsync(ReconciliationFirstCohort selection, CancellationToken cancellationToken) =>
            Task.FromResult<ReviewedReconciliationCohort?>(new(owner, selection, "agent-evidence", "flow-evidence"));
        public Task<bool> IsVisibleAsync(ReviewedReconciliationCohort cohort, CancellationToken cancellationToken) => Task.FromResult(Visible);

        public Task<ReviewedToolSetReconciliation?> ReviewToolSetAsync(ReconciliationToolSetSelection selection, CancellationToken cancellationToken) =>
            Task.FromResult<ReviewedToolSetReconciliation?>(new(owner, selection, "tool-set-evidence"));

        public Task<bool> IsToolSetVisibleAsync(ReviewedToolSetReconciliation review, CancellationToken cancellationToken) => Task.FromResult(Visible);

        public Task<ReconciliationFamilyOutcome> PublishToolSetAsync(ReviewedToolSetReconciliation review, Guid actionId, CancellationToken cancellationToken)
        {
            Assert.AreEqual("ToolSet", publicationKind);
            return PublishSelectedAsync(review.Selection.TargetVersion, actionId);
        }

        public Task<ReviewedToolRelayPublication?> ReviewToolRelayAsync(ReconciliationToolRelaySelection selection, CancellationToken cancellationToken) =>
            Task.FromResult<ReviewedToolRelayPublication?>(new(owner, selection, "relay-evidence"));

        public Task<bool> IsToolRelayVisibleAsync(ReviewedToolRelayPublication review, CancellationToken cancellationToken) => Task.FromResult(Visible);

        public Task<ReconciliationFamilyOutcome> PublishToolRelayAsync(ReviewedToolRelayPublication review, Guid actionId, CancellationToken cancellationToken)
        {
            Assert.AreEqual("ToolDefinition", publicationKind);
            return PublishSelectedAsync(review.Selection.TargetVersion, actionId);
        }

        public Task<ReviewedAgentToolSetAdoption?> ReviewAgentToolSetAsync(ReconciliationAgentToolSetSelection selection, CancellationToken cancellationToken) =>
            Task.FromResult<ReviewedAgentToolSetAdoption?>(new(owner, selection, "agent-tool-set-evidence",
                selection.Flow is null ? null : "tool-set-flow-evidence"));

        public Task<bool> IsAgentToolSetVisibleAsync(ReviewedAgentToolSetAdoption review, CancellationToken cancellationToken) => Task.FromResult(Visible);

        public Task<ReconciliationFamilyOutcome> AdoptAgentToolSetAsync(ReviewedAgentToolSetAdoption review, Guid actionId, CancellationToken cancellationToken)
        {
            Assert.AreEqual("AgentRevision", publicationKind);
            if (review.Selection.Flow is null) return PublishSelectedAsync("2", actionId);
            PublicationKeys.Add(actionId);
            return Task.FromResult(new ReconciliationFamilyOutcome("published", Publication: "2", ContinuationEvidence: "tool-set-agent-receipt"));
        }

        public Task<ReconciliationFamilyOutcome> PublishAgentToolSetFlowAsync(ReviewedAgentToolSetAdoption review, Guid agentActionId,
            Guid flowActionId, string adoptionReceipt, CancellationToken cancellationToken)
        {
            Assert.AreEqual("tool-set-agent-receipt", adoptionReceipt);
            Assert.AreEqual(PublicationKeys.Single(), agentActionId);
            Assert.AreEqual("tool-set-flow-evidence", review.FlowEvidence);
            Assert.AreEqual(version.Id, review.Selection.Flow?.Publication.Id);
            FlowKeys.Add(flowActionId);
            return Task.FromResult(RefuseToolSetFlow ? new ReconciliationFamilyOutcome("blocked", "flow-publication-refused")
                : FlowKeys.Count == 1 ? new("retry-required") : new("published", Publication: "2.0"));
        }

        private Task<ReconciliationFamilyOutcome> PublishSelectedAsync(string target, Guid actionId)
        {
            PublicationKeys.Add(actionId);
            return Task.FromResult(PublicationKeys.Count == 1 ? new ReconciliationFamilyOutcome("retry-required")
                : new("published", Publication: target));
        }

        public async Task<ReconciliationFamilyOutcome> AdoptAsync(ReviewedReconciliationCohort cohort, Guid actionId, CancellationToken cancellationToken)
        {
            AgentCalls++;
            if (RejectSecondAgentAttempt && AgentCalls == 2) return new("blocked", "review-stale");
            AgentStarted.TrySetResult();
            if (WaitForAgent is not null) await WaitForAgent.Task.WaitAsync(cancellationToken);
            return new("published", Publication: "2", ContinuationEvidence: "agent-result");
        }

        public Task<ReconciliationFamilyOutcome> PublishAsync(ReviewedReconciliationCohort cohort, Guid actionId,
            string adoptionReceipt, CancellationToken cancellationToken)
        {
            Assert.AreEqual("agent-result", adoptionReceipt);
            FlowKeys.Add(actionId);
            return Task.FromResult(FlowKeys.Count == 1 ? new ReconciliationFamilyOutcome("retry-required") : new("published", Publication: "2.0"));
        }

        public Task<ReconciliationExecutionEntry?> GetAsync(ReconciliationExecutionKey key, CancellationToken cancellationToken)
        {
            lock (entries) return Task.FromResult(entries.GetValueOrDefault(key));
        }

        public Task<ReconciliationExecutionEntry> GetOrCreateAsync(ReconciliationExecutionKey key, string planJson, string stateJson,
            CancellationToken cancellationToken)
        {
            lock (entries)
            {
                entries.TryAdd(key, new(key, 1, planJson, stateJson));
                return Task.FromResult(entries[key]);
            }
        }

        public Task<ReconciliationExecutionEntry?> TryUpdateAsync(ReconciliationExecutionKey key, long expectedVersion,
            string stateJson, CancellationToken cancellationToken)
        {
            lock (entries)
            {
                if (!entries.TryGetValue(key, out var current) || current.Version != expectedVersion)
                    return Task.FromResult<ReconciliationExecutionEntry?>(null);
                entries[key] = current with { Version = current.Version + 1, StateJson = stateJson };
                return Task.FromResult<ReconciliationExecutionEntry?>(entries[key]);
            }
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
