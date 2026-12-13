using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Flows;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class DataSourceHistoricalVersionTests
{
    [TestMethod]
    public async Task BoundedHistoricalReadReturnsTheRequestedBytesAndOffset()
    {
        const long offset = 2;
        const int maximumBytes = 4;
        var expected = "abcd"u8.ToArray();
        using var cancellation = new CancellationTokenSource();
        var fixture = new Fixture(cancellation.Token);
        using var request = fixture.Context.PushInstance(fixture.Caller);
        var historical = fixture.AddHistoricalAcquisition(fixture.Source, exactContentVersion: true);
        fixture.Storage.Setup(port => port.ReadAsync(historical.Publication!, offset, maximumBytes, cancellation.Token))
            .ReturnsAsync((ReadOnlyMemory<byte>)expected);

        var result = await fixture.Datasets().ReadAsync(historical, offset, maximumBytes, cancellation.Token);

        Assert.AreEqual(historical.Content, result.Item);
        Assert.AreEqual(offset, result.Offset);
        Assert.IsFalse(result.EndOfObject);
        CollectionAssert.AreEqual(expected, Convert.FromBase64String(result.ContentBase64));
    }

    [TestMethod]
    public async Task ReadRejectsAMismatchedHistoricalVersionBeforeOpeningStorage()
    {
        var fixture = new Fixture();
        using var request = fixture.Context.PushInstance(fixture.Caller);
        var historical = fixture.AddHistoricalAcquisition(fixture.Source);

        var error = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => fixture.Datasets().ReadAsync(historical, 0, 1, default));

        Assert.AreEqual("data_source_content_version_unavailable", error.Code);
        fixture.VerifyNoContentReads();
    }

    [TestMethod]
    public async Task HistoryReturnsTheExactRecordWhenItsContentVersionIsUnavailable()
    {
        var fixture = new Fixture();
        using var request = fixture.Context.PushInstance(fixture.Caller);
        var historical = fixture.AddHistoricalAcquisition(fixture.Source);
        var acquisitions = fixture.History();

        var listed = await acquisitions.ListAsync(fixture.Source.Namespace, fixture.Source.Name, fixture.Owner, default);

        Assert.AreEqual(historical, listed.Single());
        Assert.AreEqual(0, fixture.Store.Writes);
        fixture.VerifyNoContentReads();
    }

    [TestMethod]
    public async Task UnavailableHistoricalVersionDoesNotBlockAdmissionOfANewAcquisition()
    {
        var fixture = new Fixture();
        using var request = fixture.Context.PushInstance(fixture.Caller);
        var (source, compositions) = fixture.PrepareAdmission();
        var historical = fixture.AddHistoricalAcquisition(source);
        DataSourceFlowRunRequest? dispatched = null;
        fixture.Flow.Setup(port => port.GetAsync(fixture.Caller.WorkspaceId,
                It.Is<string>(run => run != historical.FlowRunId), fixture.Caller.TenantId, fixture.Caller.PrincipalId, default))
            .ReturnsAsync((DataSourceFlowRunSnapshot?)null);
        fixture.Flow.Setup(port => port.StartAsync(It.Is<DataSourceFlowRunRequest>(run => run.WorkspaceId == fixture.Caller.WorkspaceId
                && run.TenantId == fixture.Caller.TenantId && run.PrincipalId == fixture.Caller.PrincipalId && run.LogicalScopeRef == fixture.Owner), default))
            .Callback<DataSourceFlowRunRequest, CancellationToken>((run, _) => dispatched = run)
            .ReturnsAsync((DataSourceFlowRunRequest run, CancellationToken _) => new DataSourceFlowRunSnapshot(
                run.RunId, DataSourceAcquisitionState.Pending, null, null, null, null));

        var accepted = await fixture.Datasets(compositions).StartAsync(source, Object(), "fresh-request", null, default);

        Assert.AreNotEqual(historical.Uid, accepted.Value.Uid);
        Assert.AreNotEqual(historical.FlowRunId, accepted.Value.FlowRunId);
        Assert.AreEqual(DataSourceAcquisitionState.Pending, accepted.Value.State);
        Assert.IsNotNull(dispatched);
        Assert.AreEqual(accepted.Value.FlowRunId, dispatched.RunId);
        Assert.AreEqual(accepted.Value.Name, dispatched.Input.GetProperty("acquisitionId").GetString());
        Assert.AreEqual(source.Uid, accepted.Value.DataSourceUid);
        Assert.IsTrue(accepted.Value.Dataset!.DurablePublication);
        var historicalAddress = new ScopedResourceAddress(fixture.Workspace, historical.Namespace, historical.Kind, historical.Name);
        var retained = await fixture.Store.GetExactAsync<DataSourceAcquisitionResource>(historicalAddress, default);
        Assert.AreEqual(historical, retained!.Value);
        Assert.AreEqual(1, fixture.Store.Writes);
        fixture.VerifyNoContentReads();
    }

    private static JsonElement Object() => JsonSerializer.SerializeToElement(new { });

    private sealed class Fixture
    {
        private readonly Mock<IAuthorizationService> authorization = new(MockBehavior.Loose);
        private readonly ResourceReferenceResolver references;
        private readonly DataSourceManagementService sources;
        private readonly StorageRevisionReference retainedStorage;
        private readonly TimeProvider clock = new FixedClock();

        public Fixture(CancellationToken cancellationToken = default)
        {
            var scope = new Mock<IResourceScopeResolver>(MockBehavior.Loose);
            scope.Setup(port => port.ResolveAsync(Owner, cancellationToken))
                .ReturnsAsync(new ResolvedResourceScope(new(1, Owner, ResourceScopeKind.Instance, "Instance", null), []));
            authorization.Setup(port => port.EnsurePermissionAsync(Caller, AuthorizationPermissions.RunsRead, cancellationToken)).Returns(Task.CompletedTask);
            Store = new(Context);
            references = new(Store, scope.Object);
            sources = new(Store, references, null!, null!, null!, null!, Context, null!);
            Source = new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSource,
                Metadata = new() { Name = "datasets" },
                ScopeRef = Owner,
                Uid = Guid.NewGuid(),
                Generation = 1,
                Definition = new() { DisplayName = "Datasets" }
            };
            Store.Add(Source);
            retainedStorage = new(new(Owner, Source.Namespace, StorageResourceKinds.Storage, "retained"), Guid.NewGuid(), 1, "storage-binding");
        }

        public CurrentRequestContext Context { get; } = new();
        public RequestContext Caller { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        public ResourceScopeRef Owner => ResourceScopeRef.Instance;
        public ResourceScopeRef Workspace => ResourceScopeRef.Workspace(Caller.WorkspaceId);
        public DataSourceResource Source { get; }
        public MemoryResourceStore Store { get; }
        public Mock<IStoragePublicationGateway> Storage { get; } = new(MockBehavior.Loose);
        public Mock<IDataSourceAcquisitionFlowGateway> Flow { get; } = new(MockBehavior.Loose);

        public DataSourceDatasetAcquisitionService Datasets(DataSourceDatasetCompositionService? compositions = null) =>
            new(Store, Context, Context, authorization.Object, sources, compositions!, Flow.Object, clock, null!, recordPublications: Storage.Object);

        public DataSourceAcquisitionService History() =>
            new(Store, null!, Context, Context, authorization.Object, null!, sources, null!, null!, null!, Flow.Object, null!, clock, Datasets());

        public void VerifyNoContentReads() => Storage.Verify(port => port.ReadAsync(It.IsAny<StoragePublicationReference>(),
            It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never());

        public DataSourceAcquisitionResource AddHistoricalAcquisition(DataSourceResource source, bool exactContentVersion = false)
        {
            var definition = source.Definition.Dataset ?? new(retainedStorage, new(Write: true), null!);
            var publication = new StoragePublicationReference(new(retainedStorage, new(Owner, source.Address), definition.Rule),
                "record-set", "accepted-version", 14, "accepted-digest")
            { Records = new([new("record-1", 12, "record-digest")]) };
            var historical = new DataSourceAcquisitionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceAcquisition,
                Metadata = new() { Name = "historical" },
                ScopeRef = Workspace,
                Uid = Guid.NewGuid(),
                Generation = 2,
                DataSourceScopeRef = Owner,
                DataSourceUid = source.Uid,
                DataSourceName = source.Name,
                DataSourceNamespace = source.Namespace,
                DataSourceGeneration = source.Generation,
                Dataset = new(definition, null!, null!, Object(), Object(), "datasets/retained/", null!) { DurablePublication = true },
                Publication = publication,
                Content = new(publication.Key, exactContentVersion ? publication.Version : "unavailable-version",
                    publication.Length, publication.Sha256, "historical-content"),
                RecordContract = DataContracts.Declared(JsonSerializer.SerializeToElement(new { type = "object" }), "historical"),
                FlowRunId = "historical-flow",
                State = DataSourceAcquisitionState.Succeeded,
                CorrelationId = "historical",
                RequestHash = "accepted-request",
                CreatedBy = Caller.PrincipalId,
                TenantId = Caller.TenantId,
                WorkspaceId = Caller.WorkspaceId,
                LogicalScopeRef = Owner,
                CreatedAt = clock.GetUtcNow(),
                CompletedAt = clock.GetUtcNow(),
                PublicationSealedAt = clock.GetUtcNow()
            };
            Store.Add(historical);
            return historical;
        }

        public (DataSourceResource Source, DataSourceDatasetCompositionService Compositions) PrepareAdmission()
        {
            var input = JsonSerializer.SerializeToElement(new { type = "object" });
            var output = Object();
            var child = new FlowGraphDefinition
            {
                EntryStep = "input",
                InputSchema = input,
                Steps = [new InputFlowStepDefinition { Name = "input", Schema = input }, new OutputFlowStepDefinition { Name = "output" }],
                Transitions = [new("done", "input", "completed", "output")]
            };
            const string operation = "historical-operation";
            var childUid = Guid.NewGuid();
            var operationFixture = new DatasetOperationFixture(Store, Context, Owner, clock, new()
            {
                Flow = new(operation, Owner),
                FlowUid = childUid,
                Version = "1.0.0",
                DefinitionHash = FlowDefinitionHash.Compute(child),
                Contract = DataSourceDatasetCompositionService.FlowContract
            });
            var catalog = new Mock<IFlowRepository>(MockBehavior.Loose);
            Publish(new(operation), "1.0.0", childUid, DataSourceDatasetCompositionService.FlowContract, child);
            Publish(new("data-source-orchestration-builtin"), "2.0.0", Guid.NewGuid(), "datasource.orchestration/v1", new()
            {
                EntryStep = "input",
                InputSchema = input,
                OutputSchema = output,
                Steps =
                [
                    new InputFlowStepDefinition { Name = "input", Schema = input },
                    new FlowCompositionPointStepDefinition { Name = "acquisition", Point = "acquisition", AllowEmpty = false,
                        InputSchema = input, OutputSchema = output, InputMapping = JsonSerializer.SerializeToElement("${input}") },
                    new OutputFlowStepDefinition { Name = "output", Schema = output, OutputMapping = JsonSerializer.SerializeToElement("${steps.acquisition.output}") }
                ],
                Transitions = [new("read", "input", "completed", "acquisition"), new("done", "acquisition", "completed", "output")]
            });
            var flows = new FlowService(catalog.Object, clock, [], null!);
            var operations = new DataSourceAcquisitionCompositionResolver(flows, Store, references, operationFixture.Access.Object, Context, Context);
            var dataset = new DataSourceDatasetProperties(retainedStorage, new(Write: true), operationFixture.Acquisition);
            var source = Source with { Definition = Source.Definition with { Dataset = dataset } };
            Store.Add(source);
            authorization.Setup(port => port.EnsurePermissionAsync(Caller, AuthorizationPermissions.RunsExecute, default)).Returns(Task.CompletedTask);
            var consumer = new StorageResolutionContext(Owner, source.Address);
            var resolver = new Mock<IStorageResolver>(MockBehavior.Loose);
            resolver.Setup(port => port.ResolveAsync(retainedStorage, consumer, default)).ReturnsAsync(new ProtectedStorageContext(
                retainedStorage, null!, null, null, Object(), Object(), [],
                new() { List = true, Read = true, Write = true }, new(100, 65536, 65536)));
            var target = new StorageContentRequest(retainedStorage, consumer,
                dataset.Rule with { Prefix = DataSourceDatasetCompositionService.Partition(source) });
            Storage.Setup(port => port.ValidateAsync(target, default)).Returns(Task.CompletedTask);

            return (source, new(operationFixture.Operations, resolver.Object, operations, new SourceFlowCompositionResolver(flows), publications: Storage.Object));

            void Publish(FlowId id, string version, Guid uid, string contract, FlowGraphDefinition graph)
            {
                var now = clock.GetUtcNow();
                var metadata = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = contract };
                var definition = new DirectFlowDefinition(new(FlowTargetKind.Agent, "unused"));
                var flow = new FlowResource(Owner, id, id.Value, null, version, true, version, definition, metadata, now, now, Graph: graph) { Uid = uid };
                var published = new FlowVersion(Owner, id, version, null, definition, metadata, now, graph, FlowDefinitionHash.Compute(graph));
                catalog.Setup(port => port.GetExactAsync(Owner, id, default)).ReturnsAsync(new StoredFlow(flow, "flow", now));
                catalog.Setup(port => port.GetVersionExactAsync(Owner, id, version, default)).ReturnsAsync(new StoredFlowVersion(published, "version", now));
                operationFixture.Access.Setup(port => port.EvaluateAsync(new(uid, Owner, id.Namespace, FlowResourceKinds.Flow, null, version),
                    Owner, ResourceAccessAction.Use, default)).ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
            }
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}
