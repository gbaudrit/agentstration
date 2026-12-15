using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class DataSourceAcquisitionObservationTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeHistoryFiltersBySourceIdentityWithoutFinalizingOrRepairing(bool filterBySource)
    {
        var fixture = new Fixture();
        using var request = fixture.Context.Push(fixture.Caller);
        var running = fixture.Acquisition("running", DataSourceAcquisitionState.Running);
        var legacy = fixture.Acquisition("legacy", DataSourceAcquisitionState.Succeeded);
        var previousSource = fixture.Acquisition("old-source-uid", DataSourceAcquisitionState.Succeeded) with { DataSourceUid = Guid.NewGuid() };
        var differentScope = fixture.Acquisition("different-owner", DataSourceAcquisitionState.Succeeded) with { DataSourceScopeRef = ResourceScopeRef.Instance };
        foreach (var row in new[] { running, legacy, previousSource, differentScope }) fixture.Store.Add(row);

        var history = await fixture.Service.ListAsync(fixture.Source.Namespace, filterBySource ? fixture.Source.Name : null,
            filterBySource ? fixture.Source.ScopeRef : null, default);

        var expected = filterBySource ? new[] { running, legacy } : new[] { running, legacy, previousSource, differentScope };
        CollectionAssert.AreEquivalent(expected, history.ToArray());
        Assert.IsNull(history.Single(row => row.Uid == running.Uid).Publication);
        Assert.IsNull(history.Single(row => row.Uid == legacy.Uid).Manifest);
        Assert.AreEqual(0, fixture.Store.Writes);
        fixture.Flow.Verify(port => port.GetAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
        fixture.Flow.Verify(port => port.ObserveAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [TestMethod]
    [DataRow(DataSourceAcquisitionState.Running, "Active", "publication-seal")]
    [DataRow(DataSourceAcquisitionState.Succeeded, "Succeeded", "publication-register")]
    public async Task DurableObservationReportsProgressWithoutRecordingTheFlowOutcome(
        DataSourceAcquisitionState flowState, string progressState, string step)
    {
        var fixture = new Fixture();
        using var request = fixture.Context.Push(fixture.Caller);
        var acquisition = fixture.Acquisition("durable", DataSourceAcquisitionState.Running, durable: true);
        fixture.Store.Add(acquisition);
        var now = DateTimeOffset.UnixEpoch;
        var progress = new DataSourceAcquisitionProgress(step, progressState, 1, now, now);
        fixture.Flow.Setup(port => port.ObserveAsync(acquisition.WorkspaceId, acquisition.FlowRunId, acquisition.TenantId, acquisition.CreatedBy, default))
            .ReturnsAsync(new DataSourceFlowRunSnapshot(acquisition.FlowRunId, flowState, null, null, null, now) { Progress = progress });

        var detail = await fixture.Service.GetAsync(acquisition.Namespace, acquisition.Name, default);
        var history = await fixture.Service.ListAsync(acquisition.Namespace, fixture.Source.Name, fixture.Source.ScopeRef, default);

        Assert.AreEqual(progress, detail.Value.Progress);
        Assert.AreEqual(detail.Value, history.Single());
        Assert.AreEqual(DataSourceAcquisitionState.Running, detail.Value.State);
        Assert.IsNull(detail.Value.CompletedAt);
        Assert.AreEqual(acquisition.Generation, detail.Value.Generation);
        Assert.AreEqual(0, fixture.Store.Writes);
    }

    [TestMethod]
    public async Task SynchronizationCommitsTheOriginalSealedOutcomeOnlyOnce()
    {
        var fixture = new Fixture();
        using var request = fixture.Context.Push(fixture.Caller);
        var acquired = fixture.Acquisition("completed", DataSourceAcquisitionState.Running, durable: true);
        var completedAt = acquired.CreatedAt.AddMinutes(2);
        acquired = acquired with { PublicationSealedAt = completedAt.AddTicks(-1), Manifest = new() };
        fixture.Store.Add(acquired);
        var address = new ScopedResourceAddress(acquired.ScopeRef!.Value, acquired.Namespace, acquired.Kind, acquired.Name);
        var stored = (await fixture.Store.GetExactAsync<DataSourceAcquisitionResource>(address, default))!;
        var progress = new DataSourceAcquisitionProgress("publication-register", "Succeeded", 1, null, completedAt, completedAt);
        fixture.Flow.Setup(port => port.ObserveAsync(acquired.WorkspaceId, acquired.FlowRunId, acquired.TenantId, acquired.CreatedBy, default))
            .ReturnsAsync(new DataSourceFlowRunSnapshot(acquired.FlowRunId, DataSourceAcquisitionState.Succeeded, null, null, null, completedAt)
            { Progress = progress });

        var recovered = await fixture.Datasets.SynchronizeAsync(stored, default);
        var replayed = await fixture.Datasets.SynchronizeAsync(recovered, default);

        Assert.AreEqual(DataSourceAcquisitionState.Succeeded, recovered.Value.State);
        Assert.AreEqual(completedAt, recovered.Value.CompletedAt);
        Assert.AreEqual(progress, recovered.Value.Progress);
        Assert.AreEqual(acquired.FlowRunId, recovered.Value.FlowRunId);
        Assert.AreEqual(acquired.Manifest, recovered.Value.Manifest);
        Assert.AreEqual(acquired.Generation + 1, recovered.Value.Generation);
        Assert.AreEqual(recovered, replayed);
        Assert.AreEqual(1, fixture.Store.Writes);
    }

    [TestMethod]
    public async Task StorePromotionRecoversAfterSuccessWithTheOriginalReceiptAndFreshnessWindow()
    {
        var fixture = new Fixture();
        var value = fixture.Acquisition("structured", DataSourceAcquisitionState.Running, durable: true);
        var scope = value.ScopeRef!.Value;
        var source = new ScopedResourceAddress(scope, value.Namespace, DataSourceResourceKinds.DataSource, value.DataSourceName);
        var destination = new StoreReference(new(scope, value.Namespace, StoreResourceKinds.Store, "target"), Guid.NewGuid(), Guid.NewGuid());
        var plan = new AcceptedStructuredIngestion(destination, Guid.NewGuid(), null!, default, "1", source, null)
        { ProducerRevision = new(source, value.DataSourceUid, value.DataSourceGeneration) };
        var sealedAt = value.CreatedAt.AddMinutes(1);
        var completed = sealedAt.AddMinutes(15);
        value = value with
        {
            VerifiedOrigin = ExecutionOriginEvidence.User(value.CreatedBy, value.FlowRunId, LogicalContextKind.FlowRun),
            Dataset = value.Dataset! with { StructuredIngestion = plan },
            StructuredReceipt = new("id", "digest", "model", 1, "source", "input", "logical", "mapping", "application/json", null, []),
            PublicationSealedAt = sealedAt,
            Manifest = new(),
            Publication = new(null!, "key", "version", 1, "hash")
            {
                Store = new(destination.Address, destination.Uid, destination.ModelRevisionUid, plan.EntitySetUid,
                    "id", "digest", "model", "mapping", null, [])
            }
        };
        fixture.Store.Add(value);
        var receipt = new StoreProducerPublication(value.Uid, "id", "digest", value.CreatedAt, sealedAt);
        fixture.Ingestion.SetupSequence(port => port.RecordPublicationAsync(plan, receipt, default))
            .ThrowsAsync(new StoreException("unavailable", "Store unavailable.")).Returns(Task.CompletedTask);
        var progress = new DataSourceAcquisitionProgress("publication-register", "Succeeded", 1, null, completed, completed);
        await fixture.Outcomes.ApplyAsync(value.WorkspaceId, value.FlowRunId, DataSourceAcquisitionState.Succeeded,
            completed, null, null, progress, null, default);
        var address = new ScopedResourceAddress(scope, value.Namespace, value.Kind, value.Name);
        var pending = (await fixture.Store.GetExactAsync<DataSourceAcquisitionResource>(address, default))!.Value;
        Assert.AreEqual(DataSourceAcquisitionState.Succeeded, pending.State);
        Assert.IsTrue(pending.ProducerPublicationPending);
        using (fixture.Context.PushSystem())
        {
            await fixture.Service.RecoverPendingAsync(default);
            await fixture.Service.RecoverPendingAsync(default);
        }
        var result = (await fixture.Store.GetExactAsync<DataSourceAcquisitionResource>(address, default))!.Value;
        Assert.IsFalse(result.ProducerPublicationPending);
        Assert.AreEqual(completed, result.CompletedAt);
        fixture.Ingestion.Verify(port => port.RecordPublicationAsync(plan, receipt, default), Times.Exactly(2));
        fixture.Ingestion.VerifyNoOtherCalls();
        fixture.Flow.VerifyNoOtherCalls();
        var policy = new StoreProducerFreshnessPolicy(TimeSpan.FromMinutes(10), true, TimeSpan.FromMinutes(15));
        var binding = new StoreProducerBinding(Guid.NewGuid(), new(plan.ProducerRevision!, new(), policy), receipt);
        var boundary = value.CreatedAt + policy.MaximumAge;
        Assert.AreEqual(StoreProducerFreshness.Fresh, StoreProducerPolicy.Observe(binding, boundary).State);
        Assert.AreEqual(StoreProducerFreshness.Stale, StoreProducerPolicy.Observe(binding, boundary.AddTicks(1)).State);
        Assert.IsFalse(StoreProducerPolicy.Observe(binding, completed).CanServeStale);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExpiredOrRevokedDelegationBlocksMaintenanceWithoutReversingTheOutcome(bool revoked)
    {
        var fixture = new Fixture();
        var value = fixture.Acquisition("delegated", DataSourceAcquisitionState.Running, durable: true);
        var delegation = new ExecutionDelegationEvidence(Guid.NewGuid(), value.WorkspaceId, [AuthorizationPermissions.RunsExecute]);
        var origin = ExecutionOriginEvidence.User(value.CreatedBy, value.FlowRunId, LogicalContextKind.FlowRun) with { Delegation = delegation };
        fixture.Store.Add(value with { VerifiedOrigin = origin, Manifest = new(), PublicationSealedAt = value.CreatedAt });
        var history = new Mock<IDataSourceHistoryMaintenance>();
        var tokens = new Mock<IPersonalAccessTokenStore>();
        var token = new PersonalAccessToken(delegation.TokenUid, value.CreatedBy, value.WorkspaceId, "acquisition", "test",
            delegation.PermissionCeiling, DateTimeOffset.UnixEpoch, revoked ? DateTimeOffset.MaxValue : DateTimeOffset.UnixEpoch.AddDays(1),
            null, revoked ? DateTimeOffset.UnixEpoch.AddDays(1) : null);
        tokens.Setup(port => port.GetCredentialAsync(delegation.TokenUid, default)).ReturnsAsync(new PersonalAccessTokenCredential(token, []));
        var authorization = new PermissionAuthorizationService(null!, null!, tokens.Object, TimeProvider.System);
        var outcomes = new DataSourceFlowOutcomeService(fixture.Store, fixture.Context, authorization, fixture.Ingestion.Object, history.Object);
        await outcomes.ApplyAsync(value.WorkspaceId, value.FlowRunId, DataSourceAcquisitionState.Succeeded, value.CreatedAt, null, null,
            new("publication-register", "Succeeded", 1, null, value.CreatedAt, value.CreatedAt), null, default);
        tokens.Verify(port => port.GetCredentialAsync(delegation.TokenUid, default), Times.Once);
        history.VerifyNoOtherCalls();
        var address = new ScopedResourceAddress(value.ScopeRef!.Value, value.Namespace, value.Kind, value.Name);
        Assert.AreEqual(DataSourceAcquisitionState.Succeeded,
            (await fixture.Store.GetExactAsync<DataSourceAcquisitionResource>(address, default))!.Value.State);
    }

    [TestMethod]
    public async Task RetryRefusesMissingOriginBeforeCreatingAnAcquisition()
    {
        var fixture = new Fixture();
        using var request = fixture.Context.Push(fixture.Caller);
        var value = fixture.Acquisition("cancelled", DataSourceAcquisitionState.Cancelled, durable: true);
        fixture.Store.Add(value);
        var error = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() =>
            fixture.Service.RetryAsync(value.Namespace, value.Name, null, default));
        Assert.AreEqual("data_source_acquisition_retry_denied", error.Code);
        Assert.AreEqual(0, fixture.Store.Writes);
        fixture.Flow.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task RetryRevalidatesTheOriginalDelegationEvenForAnUnrestrictedOperator()
    {
        var fixture = new Fixture();
        using var request = fixture.Context.Push(fixture.Caller);
        var value = fixture.Acquisition("cancelled", DataSourceAcquisitionState.Cancelled, durable: true);
        var delegation = new ExecutionDelegationEvidence(Guid.NewGuid(), value.WorkspaceId, [AuthorizationPermissions.RunsExecute]);
        var origin = ExecutionOriginEvidence.User(value.CreatedBy, value.FlowRunId, LogicalContextKind.FlowRun) with { Delegation = delegation };
        fixture.Store.Add(value with { VerifiedOrigin = origin });
        fixture.Authorization.Setup(port => port.EnsurePermissionAsync(
            It.Is<RequestContext>(context => context.VerifiedOrigin == origin && context.Restriction != null
                && context.Restriction.PersonalAccessTokenId == delegation.TokenUid), AuthorizationPermissions.RunsExecute, default))
            .ThrowsAsync(new AuthorizationDeniedException(AuthorizationPermissions.RunsExecute));

        await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() =>
            fixture.Service.RetryAsync(value.Namespace, value.Name, null, default));

        Assert.AreEqual(0, fixture.Store.Writes);
        fixture.Flow.VerifyNoOtherCalls();
    }

    private sealed class Fixture
    {
        public Fixture()
        {
            var owner = ResourceScopeRef.Workspace(Caller.WorkspaceId);
            Source = new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSource,
                Metadata = new() { Name = "datasets" },
                ScopeRef = owner,
                Uid = Guid.NewGuid(),
                Generation = 1,
                Definition = new() { DisplayName = "Datasets" }
            };
            Store = new(Context);
            Store.Add(Source);
            var authorization = Authorization;
            authorization.Setup(port => port.EnsurePermissionAsync(Caller, AuthorizationPermissions.RunsRead, default)).Returns(Task.CompletedTask);
            var sources = new DataSourceManagementService(Store, null!, null!, null!, null!, null!, Context, null!);
            Datasets = new DataSourceDatasetAcquisitionService(Store, Context, Context, authorization.Object, sources, null!,
                Flow.Object, TimeProvider.System, null!);
            Outcomes = new(Store, Context, authorization.Object, Ingestion.Object);
            Service = new(Store, null!, Context, Context, authorization.Object, null!, sources, null!, null!, null!, Flow.Object, null!, TimeProvider.System, Datasets, Outcomes);
        }

        public CurrentRequestContext Context { get; } = new();
        public RequestContext Caller { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        public DataSourceResource Source { get; }
        public MemoryResourceStore Store { get; }
        public Mock<IDataSourceAcquisitionFlowGateway> Flow { get; } = new(MockBehavior.Loose);
        public Mock<IAuthorizationService> Authorization { get; } = new();
        public Mock<IStructuredIngestion> Ingestion { get; } = new(MockBehavior.Strict);
        public DataSourceFlowOutcomeService Outcomes { get; }
        public DataSourceAcquisitionService Service { get; }
        public DataSourceDatasetAcquisitionService Datasets { get; }

        public DataSourceAcquisitionResource Acquisition(string name, DataSourceAcquisitionState state, bool durable = false) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceAcquisition,
            Metadata = new() { Name = name },
            ScopeRef = Source.ScopeRef,
            Uid = Guid.NewGuid(),
            Generation = 7,
            DataSourceScopeRef = Source.ScopeRef!.Value,
            DataSourceUid = Source.Uid,
            DataSourceName = Source.Name,
            DataSourceNamespace = Source.Namespace,
            DataSourceGeneration = Source.Generation,
            Dataset = new(null!, null!, null!, default, default, "datasets", null!) { DurablePublication = durable },
            FlowRunId = "run-" + name,
            State = state,
            CorrelationId = name,
            RequestHash = name,
            CreatedBy = Caller.PrincipalId,
            TenantId = Caller.TenantId,
            WorkspaceId = Caller.WorkspaceId,
            LogicalScopeRef = Source.ScopeRef,
            CreatedAt = DateTimeOffset.UnixEpoch
        };
    }
}
