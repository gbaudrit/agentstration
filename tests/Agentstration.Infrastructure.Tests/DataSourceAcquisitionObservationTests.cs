using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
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
            var authorization = new Mock<IAuthorizationService>(MockBehavior.Loose);
            authorization.Setup(port => port.EnsurePermissionAsync(Caller, AuthorizationPermissions.RunsRead, default)).Returns(Task.CompletedTask);
            var sources = new DataSourceManagementService(Store, null!, null!, null!, null!, null!, Context, null!);
            Datasets = new DataSourceDatasetAcquisitionService(Store, Context, Context, authorization.Object, Mock.Of<IScopedAuthorizationService>(), null!, sources, null!,
                Flow.Object, TimeProvider.System, null!);
            Service = new(Store, Context, Context, authorization.Object, Mock.Of<IScopedAuthorizationService>(), null!, null!, sources, null!, null!, null!, Flow.Object, null!, TimeProvider.System, Datasets);
        }

        public CurrentRequestContext Context { get; } = new();
        public RequestContext Caller { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        public DataSourceResource Source { get; }
        public MemoryResourceStore Store { get; }
        public Mock<IDataSourceAcquisitionFlowGateway> Flow { get; } = new(MockBehavior.Loose);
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
