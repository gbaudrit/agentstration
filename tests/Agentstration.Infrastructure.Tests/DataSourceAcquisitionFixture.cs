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
using Agentstration.Security.Contracts;
using Agentstration.Storage.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

internal sealed class DataSourceAcquisitionFixture
{
    private readonly Mock<IAuthorizationService> authorization = new(MockBehavior.Loose);
    private readonly ResourceReferenceResolver references;
    private readonly DataSourceManagementService sources;
    private readonly StorageRevisionReference retainedStorage;
    private readonly TimeProvider clock = new FixedClock();

    public DataSourceAcquisitionFixture(CancellationToken cancellationToken = default)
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
        new(Store, Context, Context, authorization.Object, Mock.Of<IScopedAuthorizationService>(), null!, sources, compositions!, Flow.Object, clock, null!, recordPublications: Storage.Object);

    public DataSourceAcquisitionService Acquisitions(ISecurityAuditWriter? audit = null) =>
        new(Store, Context, Context, authorization.Object, Mock.Of<IScopedAuthorizationService>(), null!, audit!, sources, null!, null!, null!, Flow.Object, null!, clock, Datasets());

    public void AllowExecution() =>
        authorization.Setup(port => port.EnsurePermissionAsync(Caller, AuthorizationPermissions.RunsExecute, default)).Returns(Task.CompletedTask);

    public void VerifyNoContentReads() => Storage.Verify(port => port.ReadAsync(It.IsAny<StoragePublicationReference>(),
        It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never());

    public DataSourceAcquisitionResource AddHistoricalAcquisition(DataSourceResource source, bool exactContentVersion = false)
    {
        var definition = source.Definition.Dataset ?? new(retainedStorage, new(Write: true), null!);
        var publication = new StoragePublicationReference(new(retainedStorage, new(Owner, source.Address), definition.Rule),
            "record-set", "accepted-version", 14, "accepted-digest")
        { Records = new([new("record-1", 12, "record-digest")]) };
        var historical = Acquisition(source, "historical", DataSourceAcquisitionState.Succeeded) with
        {
            Publication = publication,
            Content = new(publication.Key, exactContentVersion ? publication.Version : "unavailable-version",
                publication.Length, publication.Sha256, "historical-content"),
            RecordContract = DataContracts.Declared(JsonSerializer.SerializeToElement(new { type = "object" }), "historical"),
            CompletedAt = clock.GetUtcNow(),
            PublicationSealedAt = clock.GetUtcNow()
        };
        Store.Add(historical);
        return historical;
    }

    public DataSourceAcquisitionResource Acquisition(DataSourceResource source, string name, DataSourceAcquisitionState state) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = DataSourceResourceKinds.DataSourceAcquisition,
        Metadata = new() { Name = name },
        ScopeRef = Workspace,
        Uid = Guid.NewGuid(),
        Generation = 2,
        DataSourceScopeRef = Owner,
        DataSourceUid = source.Uid,
        DataSourceName = source.Name,
        DataSourceNamespace = source.Namespace,
        DataSourceGeneration = source.Generation,
        Dataset = new(source.Definition.Dataset ?? new(retainedStorage, new(Write: true), null!),
            null!, null!, Object(), Object(), "datasets/retained/", null!)
        { DurablePublication = true },
        FlowRunId = name + "-flow",
        State = state,
        CorrelationId = name,
        RequestHash = "accepted-request",
        CreatedBy = Caller.PrincipalId,
        TenantId = Caller.TenantId,
        WorkspaceId = Caller.WorkspaceId,
        LogicalScopeRef = Owner,
        CreatedAt = clock.GetUtcNow()
    };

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
        AllowExecution();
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
    private static JsonElement Object() => JsonSerializer.SerializeToElement(new { });

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}
