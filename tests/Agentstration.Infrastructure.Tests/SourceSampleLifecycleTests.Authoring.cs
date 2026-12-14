using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Functions;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Builtins;
using Agentstration.Functions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Infrastructure.Schemas;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Security.Contracts;
using Agentstration.Storage.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class SourceSampleLifecycleTests
{
    [TestMethod]
    public async Task RawReplayKeepsTheCapturedValueAndFingerprintWithoutReacquiring()
    {
        var fixture = new Fixture(instance: true);
        var authoring = new Authoring(fixture, "json-select-builtin", _ => new JsonSelectFunction());
        using var request = fixture.Context.PushInstance(fixture.Owner);
        var raw = await authoring.Samples.AcquireAsync(new(fixture.Acquisition), default);
        fixture.ReturnResponse(raw, """{"dataset":"raw-input"}""");
        await authoring.Samples.ProcessNextAsync(default);
        var replay = new ReplaySourceSampleRequest(ResourceNamespace.Default, [authoring.Call("""{"path":"/dataset"}""")]);

        var first = await authoring.Samples.ReplayAsync(raw.Id, replay, default);
        var second = await authoring.Samples.ReplayAsync(raw.Id, replay, default);

        Assert.AreEqual(SourceSampleState.Ready, (await authoring.Samples.GetAsync(raw.Id, default)).State);
        Assert.IsNull(first.ErrorCode);
        Assert.IsNull(second.ErrorCode);
        Assert.AreEqual("raw-input", first.Values[0].GetProperty("dataset").GetString());
        Assert.AreEqual("raw-input", first.Values[1].GetString());
        Assert.AreEqual(first.Fingerprint, second.Fingerprint);
        Assert.IsTrue(JsonElement.DeepEquals(first.Values[1], second.Values[1]));
        Assert.AreEqual(0, fixture.Resources.Writes);
        fixture.VerifySingleAcquisition();
    }

    [TestMethod]
    public async Task PreparingDirectInputProjectsTheOriginalSampleWithoutAProductionAcquisition()
    {
        var fixture = new Fixture(instance: true);
        var authoring = new Authoring(fixture, "json-project-builtin", execution => new JsonProjectContentFunction(null!, null!, null!, null!, execution));
        authoring.PublishDatasetComposition();
        using var request = fixture.Context.PushInstance(fixture.Owner);
        var source = authoring.AddSource(authoring.Call("""{"properties":[{"name":"prepared","path":"/dataset"}]}"""));
        var raw = await authoring.Samples.AcquireAsync(new(fixture.Acquisition), default);
        fixture.ReturnResponse(raw, """{"dataset":"raw"}""");
        await authoring.Samples.ProcessNextAsync(default);

        var prepared = await authoring.Samples.PrepareDataSourceAsync(new(new(source.Name, fixture.Scope), raw.Id), default);

        Assert.IsFalse(prepared.IsRawOperationResponse);
        Assert.AreEqual(raw.Id, prepared.PreparedInput!.RawSampleId);
        Assert.AreEqual(source.Uid, prepared.PreparedInput.SourceUid);
        var bytes = Convert.FromBase64String(prepared.Value!.Value.GetProperty("artifacts")[0].GetProperty("contentBase64").GetString()!);
        Assert.IsTrue(JsonElement.DeepEquals(Json("""[{"prepared":"raw"}]"""), JsonSerializer.Deserialize<JsonElement>(bytes)));
        Assert.AreEqual(0, fixture.Resources.Writes);
        fixture.VerifySingleAcquisition();
    }

    [TestMethod]
    public async Task CompositionRejectsASelectParameterWithItsUnderlyingDiagnostic()
    {
        var fixture = new Fixture(instance: true);
        var authoring = new Authoring(fixture, "json-select-builtin", _ => new JsonSelectFunction());
        authoring.PublishDatasetComposition();
        using var request = fixture.Context.PushInstance(fixture.Owner);
        var source = authoring.AddSource(authoring.Call("""{"path":"/dataset"}"""));
        var invalid = source with
        {
            Definition = source.Definition with
            {
                Dataset = source.Definition.Dataset! with
                {
                    Transformations = [],
                    Compositions = new Dictionary<string, IReadOnlyList<FlowCompositionCall>>
                    { ["transformations"] = [authoring.Call("""{"path":42}""")] }
                }
            }
        };

        var error = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            authoring.Compositions.ResolveAsync(invalid, fixture.Scope, default));

        Assert.AreEqual("data_source_composition_invalid", error.Code);
        Assert.AreEqual("flow_composition_value_invalid", error.CompositionErrorCode);
    }

    [TestMethod]
    public async Task PreviewReplaysAnExactConsumedSampleWithoutWritingProductionResources()
    {
        var fixture = new Fixture(instance: true);
        var publications = new Mock<IStoragePublicationGateway>(MockBehavior.Loose);
        var authoring = new Authoring(fixture, "json-select-builtin", _ => new JsonSelectFunction(), publications.Object);
        authoring.PublishKnowledgeProjection();
        using var request = fixture.Context.PushInstance(fixture.Owner);
        var scope = fixture.Scope;
        var workspace = ResourceScopeRef.Workspace(fixture.Owner.WorkspaceId);
        var storage = new StorageRevisionReference(new(scope, ResourceNamespace.Default, StorageResourceKinds.Storage, "preview-storage"), Guid.NewGuid(), 1, "binding");
        var source = authoring.AddSource(authoring.Call("""{"path":""}"""), storage);
        byte[] content = """[{"leftValue":"preview-left"}]"""u8.ToArray();
        var digest = StorageRecordSets.Digest(content);
        var target = new StorageContentRequest(storage, new(scope, source.Address), new(Read: true));
        var publication = new StoragePublicationReference(target, "exact-preview", "version-1", content.Length, digest)
        { Records = new([new("member-0", content.Length, digest)]) };
        publications.Setup(port => port.ReadAsync(publication, It.IsAny<long>(), It.IsAny<int>(), default))
            .ReturnsAsync((StoragePublicationReference _, long offset, int length, CancellationToken _) =>
                content.AsMemory((int)offset, length));
        var acquisition = new DataSourceAcquisitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceAcquisition,
            Metadata = new() { Name = "exact-acquisition" },
            Uid = Guid.NewGuid(),
            Generation = 3,
            ScopeRef = workspace,
            DataSourceScopeRef = scope,
            DataSourceUid = source.Uid,
            DataSourceName = source.Name,
            DataSourceNamespace = source.Namespace,
            DataSourceGeneration = source.Generation,
            Dataset = new(source.Definition.Dataset!, null!, null!, default, default, "datasets/preview/", null!),
            State = DataSourceAcquisitionState.Succeeded,
            FlowRunId = "exact-flow",
            CorrelationId = "exact-preview",
            RequestHash = "accepted-request",
            CreatedBy = fixture.Owner.PrincipalId,
            TenantId = fixture.Owner.TenantId,
            WorkspaceId = fixture.Owner.WorkspaceId,
            CreatedAt = fixture.Clock.Now,
            CompletedAt = fixture.Clock.Now,
            RecordContract = DataContracts.Declared(Json("""{"type":"object","properties":{"leftValue":{"type":"string"}}}"""), "acquired")!,
            Publication = publication,
            Content = new(publication.Key, publication.Version, publication.Length, publication.Sha256, "stored-preview")
        };
        fixture.Resources.Add(acquisition);
        var reference = new ResourceReference(source.Name, scope, source.Namespace);
        var previewRequest = new PrepareKnowledgePreviewRequest(source.Namespace, new()
        {
            DisplayName = "Preview only",
            ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = scope },
            DataSources = [new() { Name = "namedLeft", DataSource = reference, Transformations = [authoring.Call("""{"path":""}""")] }]
        }, new Dictionary<string, string>());
        var consumed = await authoring.Samples.PrepareConsumedAsync(new(reference, acquisition.Name, acquisition.Namespace), default);
        previewRequest = previewRequest with { BindingSamples = new Dictionary<string, string> { ["namedLeft"] = consumed.Id } };

        var prepared = await authoring.Preview.PrepareAsync(previewRequest, default);
        var replay = await authoring.Samples.ReplayAsync(prepared.Sample.Id, new(source.Namespace, []), default);

        Assert.IsFalse(consumed.IsRawOperationResponse);
        Assert.AreEqual(acquisition.Uid, consumed.ConsumedInput!.AcquisitionUid);
        Assert.AreEqual(digest, consumed.ConsumedInput.Sha256);
        Assert.AreEqual(consumed.Id, prepared.Sample.InputSamples!.Single().Value);
        Assert.IsEmpty(prepared.Issues);
        Assert.IsNull(replay.ErrorCode);
        var retained = prepared.Sample.Value!.Value.GetProperty("artifacts").EnumerateArray().Single();
        Assert.IsTrue(JsonElement.DeepEquals(consumed.Value!.Value.GetProperty("artifacts")[0], retained));
        Assert.AreEqual("preview-left", JsonSerializer.Deserialize<JsonElement>(Convert.FromBase64String(
            retained.GetProperty("contentBase64").GetString()!))[0].GetProperty("leftValue").GetString());
        Assert.AreEqual(0, fixture.Resources.Writes);
        Assert.IsEmpty(await fixture.Resources.ListExactAsync<KnowledgeSnapshotResource>(workspace, KnowledgeResourceKinds.KnowledgeSnapshot, 0, 100, default));
        var original = (await fixture.Resources.ListExactAsync<DataSourceAcquisitionResource>(workspace, acquisition.Kind, 0, 100, default)).Single().Value;
        Assert.AreEqual(acquisition.Uid, original.Uid);
        Assert.AreEqual(acquisition.CompletedAt, original.CompletedAt);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisabledKnowledgeDraftIsEditableButStillValidatesItsCompleteGraph(bool workspaceOwner)
    {
        var fixture = new Fixture(instance: true);
        var workspace = ResourceScopeRef.Workspace(fixture.Owner.WorkspaceId);
        var owner = workspaceOwner ? workspace : ResourceScopeRef.Instance;
        var authoring = new Authoring(fixture);
        authoring.PublishKnowledgeProjection();
        using var request = workspaceOwner ? fixture.Context.Push(fixture.Owner) : fixture.Context.PushInstance(fixture.Owner);
        var source = authoring.AddSource();
        if (workspaceOwner)
            fixture.Access.Setup(port => port.EvaluateAsync(new(source.Uid, fixture.Scope, source.Namespace, source.Kind, source.Generation),
                workspace, ResourceAccessAction.Use, It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
        var sources = authoring.KnowledgeSources();
        var draft = new KnowledgeSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            ScopeRef = owner,
            Metadata = new() { Name = "native-draft" },
            Definition = new()
            {
                DisplayName = "Prepared Knowledge",
                Enabled = false,
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = fixture.Scope },
                DataSources = [new() { Name = "dataset", DataSource = new(source.Name, fixture.Scope) }]
            }
        };
        var id = new KnowledgeSourceId(draft.Name, ScopeRef: owner);

        var created = await sources.CreateAsync(draft, default);
        var readiness = await sources.GetReadinessAsync(id, default);
        var edited = await sources.PutAsync(id, draft.Definition with { DisplayName = "Edited draft" }, created.ETag, default);
        var enable = await Assert.ThrowsExactlyAsync<KnowledgeSourceValidationException>(() => sources.SetEnabledAsync(id, true, edited.ETag, default));
        var putEnabled = await Assert.ThrowsExactlyAsync<KnowledgeSourceValidationException>(() =>
            sources.PutAsync(id, edited.Value.Definition with { Enabled = true }, edited.ETag, default));
        var foreign = draft.Definition with
        {
            DataSources = [draft.Definition.DataSources[0], new() { Name = "foreign", DataSource = new("foreign", ResourceScopeRef.Workspace(Guid.NewGuid())) }]
        };
        await Assert.ThrowsExactlyAsync<ResourceReferenceOutsideScopeException>(() => sources.CreateAsync(
            draft with { Metadata = new() { Name = "foreign-draft" }, Definition = foreign }, default));
        var missing = draft.Definition with
        {
            DataSources = [draft.Definition.DataSources[0] with { TransformationFlow = new() { Name = "missing-transformation", ScopeRef = fixture.Scope } }]
        };
        var missingFlow = await Assert.ThrowsExactlyAsync<KnowledgeSourceValidationException>(() => sources.CreateAsync(
            draft with { Metadata = new() { Name = "missing-flow-draft" }, Definition = missing }, default));

        Assert.IsFalse(created.Value.Definition.Enabled);
        Assert.IsNull(created.Value.Composition);
        Assert.AreEqual(source.Name, created.Value.Definition.DataSources.Single().DataSource.Name);
        Assert.AreEqual("False", created.Value.Status!.Conditions.Single(condition => condition.Type == "Ready").Status);
        Assert.IsFalse(readiness.Ready);
        Assert.IsFalse(readiness.Enabled);
        Assert.AreEqual("Edited draft", edited.Value.Definition.DisplayName);
        Assert.IsNull(edited.Value.Composition);
        Assert.AreEqual("knowledge_projection_dataset_input_unsupported", enable.Code);
        Assert.AreEqual(enable.Code, putEnabled.Code);
        Assert.AreEqual("knowledge_source_flow_unavailable", missingFlow.Code);
        var retained = (await fixture.Resources.ListExactAsync<KnowledgeSourceResource>(owner, draft.Kind, 0, 100, default)).Single().Value;
        Assert.AreEqual(edited.Value, retained);
        Assert.AreEqual(2, fixture.Resources.Writes);
    }

    private sealed class Authoring
    {
        private readonly Fixture fixture;
        private readonly string? functionName;
        private readonly Mock<IFlowRepository> flowRepository = new(MockBehavior.Loose);
        private readonly IResourceScopeResolver scopeResolver;
        private readonly ResourceReferenceResolver references;
        private readonly DataSourceManagementService sources;
        private readonly DataSourceDatasetAcquisitionService datasets;
        private readonly KnowledgeFlowResolver knowledgeFlows;

        public Authoring(Fixture fixture, string? functionName = null,
            Func<NativeFunctionExecutionContext, INativeTransformationFunction>? createEngine = null, IStoragePublicationGateway? publications = null)
        {
            this.fixture = fixture;
            this.functionName = functionName;
            var scope = fixture.Scope;
            var execution = new NativeFunctionExecutionContext();
            var engine = createEngine?.Invoke(execution);
            if (engine is not null) RegisterFunction(engine, functionName!);
            var bindings = new ManagementSchemaBindingResolver(null!, null!, fixture.Formats);
            var functions = new TransformationFunctionService(fixture.Resources, null!, fixture.Access.Object,
                new NativeFunctionRegistry(engine is null ? [] : [engine]), execution, bindings, fixture.Formats);
            var scopes = new Mock<IResourceScopeResolver>(MockBehavior.Loose);
            var instance = new ResourceScope(1, scope, scope.Kind, "Instance", null);
            var workspace = ResourceScopeRef.Workspace(fixture.Owner.WorkspaceId);
            scopes.Setup(port => port.ResolveAsync(scope, It.IsAny<CancellationToken>())).ReturnsAsync(new ResolvedResourceScope(instance, []));
            scopes.Setup(port => port.ResolveAsync(workspace, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResolvedResourceScope(new(2, workspace, workspace.Kind, "Workspace", instance.Id), [instance]));
            scopeResolver = scopes.Object;
            var flows = new FlowService(flowRepository.Object, fixture.Clock, [], bindings,
                scopeHierarchies: [new ResourceFlowScopeHierarchy(scopeResolver)], functions: functions);
            references = new(fixture.Resources, scopeResolver);
            var operationFlows = new DataSourceAcquisitionCompositionResolver(flows, fixture.Resources, references,
                fixture.Access.Object, fixture.Context, fixture.Context);
            Compositions = new(fixture.Operations, null!, operationFlows, new SourceFlowCompositionResolver(flows), bindings);
            sources = new(fixture.Resources, references, fixture.Access.Object, null!, null!, operationFlows,
                fixture.Context, null!, Compositions);
            var sequences = new SourceSequenceService(flows, functions, bindings);
            datasets = new(fixture.Resources, fixture.Context, fixture.Context,
                fixture.Authorization.Object, fixture.ScopedAuthorization, null!, sources, Compositions, null!, fixture.Clock, null!, recordPublications: publications);
            fixture.Authorization.Setup(port => port.EnsurePermissionAsync(fixture.Owner, AuthorizationPermissions.RunsRead, It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Samples = new(fixture.Store, fixture.Executor.Object, fixture.Operations, fixture.Context, fixture.Context,
                fixture.Authorization.Object, fixture.ScopedAuthorization, fixture.Formats, sequences, fixture.Clock, sources, datasets, fixture.Resources, bindings, Compositions);
            knowledgeFlows = new(flows);
            Preview = new(Samples, sequences, knowledgeFlows, fixture.Context, fixture.Authorization.Object);
        }

        public void PublishDatasetComposition()
        {
            var value = Json("""{"type":"object"}""");
            var result = Json("{}");
            var operation = new FlowId("sample-acquisition");
            var operationUid = Guid.NewGuid();
            var operationGraph = InputOutputGraph();
            var operationHash = FlowDefinitionHash.Compute(operationGraph);
            var descriptor = fixture.OperationType.Definition.Versions.Single();
            var acquisition = descriptor.Acquisition!;
            fixture.Resources.Add(fixture.OperationType with
            {
                Definition = fixture.OperationType.Definition with
                {
                    Versions = [descriptor with
                    { Acquisition = acquisition with { Flow = acquisition.Flow with { FlowUid = operationUid, DefinitionHash = operationHash } } }]
                }
            });
            Publish(operation, operationUid, DataSourceDatasetCompositionService.FlowContract, operationGraph);
            Publish(new("data-source-orchestration-builtin"), Guid.NewGuid(), "datasource.orchestration/v1", new()
            {
                EntryStep = "input",
                InputSchema = value,
                OutputSchema = result,
                Steps =
                [
                    new InputFlowStepDefinition { Name = "input", Schema = value },
                    new FlowCompositionPointStepDefinition { Name = "acquisition", Point = "acquisition", AllowEmpty = false,
                        InputSchema = value, OutputSchema = result, InputMapping = Json("\"${input}\"") },
                    new FlowCompositionPointStepDefinition { Name = "transformations", Point = "transformations", AllowEmpty = true,
                        InputSchema = result, OutputSchema = result, InputMapping = Json("\"${steps.acquisition.output}\"") },
                    new OutputFlowStepDefinition { Name = "output", Schema = result, OutputMapping = Json("\"${steps.transformations.output}\"") }
                ],
                Transitions = [new("read", "input", "completed", "acquisition"), new("map", "acquisition", "completed", "transformations"),
                    new("done", "transformations", "completed", "output")]
            });
        }

        public void PublishKnowledgeProjection() => Publish(new("knowledge-projection-builtin"), Guid.NewGuid(), KnowledgeFlowContracts.Projection,
            InputOutputGraph() with { OutputSchema = KnowledgeBuiltinSchemas.ArtifactManifestOutput });

        private static FlowGraphDefinition InputOutputGraph()
        {
            var schema = Json("""{"type":"object"}""");
            return new()
            {
                EntryStep = "input",
                InputSchema = schema,
                Steps = [new InputFlowStepDefinition { Name = "input", Schema = schema }, new OutputFlowStepDefinition { Name = "output" }],
                Transitions = [new("done", "input", "completed", "output")]
            };
        }

        private void RegisterFunction(INativeTransformationFunction engine, string functionName)
        {
            var scope = fixture.Scope;
            var ns = ResourceNamespace.Default;
            var kind = new FunctionKindResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = FunctionResourceKinds.FunctionKind,
                ScopeRef = scope,
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = "native" },
                Definition = new("Native", [new("1.0.0", "native", TransformationFunctionService.NativeDefinitionSchema)])
            };
            var function = new TransformationFunctionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = FunctionResourceKinds.TransformationFunction,
                ScopeRef = scope,
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = functionName },
                Definition = new(functionName, [new("1.0.0", new(kind.Name, "1.0.0", scope, ns, kind.Uid),
                    JsonSerializer.SerializeToElement(new { implementation = new { id = engine.Descriptor.Id, version = engine.Descriptor.Version } }))])
            };
            foreach (var resource in new Resource[] { kind, function })
            {
                fixture.Resources.Add(resource);
                fixture.GrantUse(resource);
            }
        }

        private void Publish(FlowId id, Guid uid, string contract, FlowGraphDefinition graph)
        {
            var scope = fixture.Scope;
            var now = fixture.Clock.Now;
            var definition = new DirectFlowDefinition(new(FlowTargetKind.Agent, "unused"));
            var metadata = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = contract };
            var version = new FlowVersion(scope, id, "1.0.0", null, definition, metadata, now, graph, FlowDefinitionHash.Compute(graph));
            var flow = new FlowResource(scope, id, id.Value, null, version.Version, true, version.Version, definition, metadata, now, now, Graph: graph)
            { Uid = uid };
            flowRepository.Setup(port => port.GetExactAsync(scope, id, It.IsAny<CancellationToken>())).ReturnsAsync(new StoredFlow(flow, "flow", now));
            flowRepository.Setup(port => port.GetVersionExactAsync(scope, id, version.Version, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StoredFlowVersion(version, "flow-version", now));
            fixture.Access.Setup(port => port.EvaluateAsync(new(uid, scope, id.Namespace, FlowResourceKinds.Flow, null, version.Version),
                scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
        }

        public SourceSampleService Samples { get; }
        public KnowledgePreviewService Preview { get; }
        public DataSourceDatasetCompositionService Compositions { get; }

        public KnowledgeSourceManagementService KnowledgeSources()
        {
            fixture.Authorization.Setup(port => port.EnsurePermissionAsync(fixture.Owner, AuthorizationPermissions.ResourcesWrite, It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var scopeWrites = new ResourceScopeOperationService(fixture.Context, fixture.Context, fixture.Authorization.Object, null!, null!, scopeResolver);
            var inputs = new KnowledgeProjectionInputResolver(references, sources, null!, null!, datasets, fixture.Context, fixture.Context, fixture.Clock);
            var audit = new Mock<ISecurityAuditWriter>(MockBehavior.Loose);
            audit.Setup(port => port.WriteAsync(It.IsAny<SecurityAuditWrite>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            return new(fixture.Resources, scopeWrites, knowledgeFlows, fixture.Access.Object, fixture.Context, audit.Object, fixture.Clock, inputs);
        }

        public FlowCompositionCall Call(string parameters) => new() { Function = new(functionName!, "1.0.0", fixture.Scope), Parameters = Json(parameters) };

        public DataSourceResource AddSource(FlowCompositionCall? call = null, StorageRevisionReference? storage = null)
        {
            var source = new DataSourceResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSource,
                Metadata = new() { Name = "authoring-input" },
                ScopeRef = fixture.Scope,
                Uid = Guid.NewGuid(),
                Generation = 1,
                Definition = new()
                {
                    DisplayName = "Authoring input",
                    Dataset = new(storage, new(Read: true), fixture.Acquisition)
                    { Lifecycle = new() { AllowDirect = storage is null }, Transformations = call is null ? [] : [call] }
                }
            };
            fixture.Resources.Add(source);
            return source;
        }
    }
}
