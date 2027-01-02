using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Infrastructure.Storage;
using Agentstration.JsonSchemaToEdm;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [DataRow("none")]
    [DataRow("input")]
    [DataRow("output")]
    [DataRow("existing-store")]
    [DataRow("existing-mapping")]
    public async Task BootstrapProjectionLifecycleUsesThePlannedStoreDependencies(string materialized)
    {
        var fixture = new Fixture();
        var scope = ResourceScopeRef.Instance;
        var ns = ResourceNamespace.Default;
        var flow = new ResolvedKnowledgeFlowBinding("projection-flow", ns, "1.0.0", false, null, null, KnowledgeFlowContracts.Projection);
        var flows = new Mock<IKnowledgeFlowResolver>();
        flows.Setup(resolver => resolver.ResolveAsync(scope, ns, It.IsAny<KnowledgeFlowTarget>(), default)).ReturnsAsync(flow);
        var handler = new ProjectionBootstrapResourceHandler(null!, fixture.Store, flows.Object, null!, null!);
        var plan = new BootstrapPlanningContext();
        var operation = new BootstrapResourceOperationContext("projection", ".", BootstrapProfileScope.Instance);
        var mapping = new
        {
            materialization = new { name = "published-mapping", version = "1.0.0" },
            store = new { name = "retained-store" },
            modelVersion = "1.0.0"
        };
        var source = new Dictionary<string, object>
        {
            ["displayName"] = "Planned input",
            ["dataset"] = new { rule = new { }, acquisition = new { operation = new { resourceRef = new { name = "feed" } }, parameters = new { } } }
        };
        if (materialized == "input") source["materializationBinding"] = mapping;
        Register(DataSourceResourceKinds.DataSource, "planned-input", source);
        var model = new SchemaBindingSnapshot("/target", "csdl-json", null, JsonSerializer.SerializeToElement(new { }), "model");
        const string entitySet = "Records";
        if (materialized == "existing-store")
            fixture.Store.Add(new StoreResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = scope,
                Kind = StoreResourceKinds.Store,
                Metadata = new() { Name = "retained-store" },
                ModelRevisions = [new(Guid.NewGuid(), "1.0.0", model, [new(Guid.NewGuid(), entitySet)], DateTimeOffset.UnixEpoch)]
            });
        else
            Register(StoreResourceKinds.Store, "retained-store", new { mapping.materialization, mapping.modelVersion });

        if (materialized == "existing-mapping")
            fixture.Store.Add(new DataMaterializationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = scope,
                Kind = DataMaterializationKinds.DataMaterialization,
                Metadata = new() { Name = "published-mapping" },
                DisplayName = "Mapping",
                Versions = [new("1.0.0", "fingerprint", model, model, null!,
                    new("", entitySet, [], new("Id", KeySupplyKind.GeneratedGuid, null)), "1", "fixture", "1",
                    null!, [], DateTimeOffset.UnixEpoch, "authoring")]
            });
        else
            Register(DataMaterializationKinds.DataMaterialization + ":Published:1.0.0", "published-mapping",
                new DataMaterializationBootstrapResourceHandler.TargetEvidence(model, entitySet));
        var definition = new Dictionary<string, object>
        {
            ["displayName"] = "Projection",
            ["projectionFlow"] = new { name = flow.Name, version = flow.Version, useActiveVersion = false },
            ["dataSources"] = new[] { new { name = "input", dataSource = new { name = "planned-input" } } },
            ["lifecycle"] = new { timeToLive = "01:00:00" }
        };
        if (materialized is "output" or "existing-store" or "existing-mapping")
            definition["materializationBinding"] = mapping;
        var document = BootstrapDocument(ProjectionKinds.Projection, "projection", definition);

        if (materialized == "none")
        {
            var failure = await Assert.ThrowsExactlyAsync<KnowledgeSourceValidationException>(() => handler.PlanAsync(document, operation, plan, default));
            Assert.AreEqual("knowledge_output_storage_required", failure.Code);
            Assert.IsFalse(plan.Contains(document.Kind, document.Metadata.Name, ns.Value));
        }
        else
        {
            var result = await handler.PlanAsync(document, operation, plan, default);
            Assert.AreEqual(BootstrapResourceDisposition.Create, result.Disposition);
            Assert.IsTrue(plan.Contains(document.Kind, document.Metadata.Name, ns.Value));
        }

        void Register(string kind, string name, object value) => plan.Register(kind, name, ns.Value, BootstrapDocument(kind, name, value));

        static BootstrapResourceDocument BootstrapDocument(string kind, string name, object value) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = kind,
            Metadata = new() { Name = name },
            Definition = JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web)
        };
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task APreparedDirectContributionRequiresTheExactToolProviderAndDataSourceInTheConsumingWorkspace()
    {
        var fixture = new Fixture();
        using var request = fixture.Push();
        var owner = ResourceScopeRef.Instance;
        var consumer = ResourceScopeRef.Workspace(fixture.Caller.WorkspaceId);
        var provider = new ToolProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolProvider,
            ScopeRef = owner,
            Generation = 1,
            Metadata = new() { Name = "context-provider" },
            Definition = new() { DisplayName = "Provider", ProviderType = ToolProviderType.Mcp, Mcp = new() { Internal = true } }
        };
        var tool = new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.Tool,
            ScopeRef = owner,
            Generation = 1,
            Metadata = new() { Name = "context-query" },
            Definition = new() { DisplayName = "Query", Provider = new(provider.Name, owner, provider.Namespace) }
        };
        var source = new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            ScopeRef = owner,
            Generation = 1,
            Metadata = new() { Name = "context-data" },
            Definition = new() { DisplayName = "Source" }
        };
        fixture.Store.Add(provider);
        fixture.Store.Add(tool);
        fixture.Store.Add(source);
        var policy = new Mock<IResourceAccessPolicyService>();
        Guid? revoked = null;
        policy.Setup(service => service.EvaluateAsync(It.IsAny<ResourceAccessIdentity>(), consumer, ResourceAccessAction.Use, default))
            .ReturnsAsync((ResourceAccessIdentity target, ResourceScopeRef _, ResourceAccessAction _, CancellationToken _) =>
                new ResourceAccessDecision(target.Uid != revoked, ResourceAccessDecisionReasons.SameScope));
        var admission = new RuntimeKnowledgeAdmission(null!, null!, null!, null!, null!, null!, null!, null!, null!,
            fixture.Clock, null!, null!, null!, null!, null!, fixture.Store, fixture.Context, policy.Object, null!, null!, null!);
        var contract = KnowledgeUnitOperationTools.Contract(tool, provider, "reviewed-definition", JsonSerializer.SerializeToElement(new { }), null, null);
        var admitted = RuntimeKnowledgeAdmission.Admit("context_query", new("query"), contract,
            new(new(owner, source.Namespace, source.Kind, source.Name), source.Uid),
            consumer, "run", "invocation", "agent", Guid.NewGuid(), targetGeneration: source.Generation);

        foreach (var target in new[] { tool.Uid, provider.Uid, source.Uid })
        {
            revoked = target;
            var denied = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() => admission.ReauthorizeToolAsync(admitted, consumer, default));
            Assert.AreEqual("knowledge_target_denied", denied.Code);
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task SharedAcquisitionDoesNotExposeAnotherCallersEnrichedProjection()
    {
        var fixture = new Fixture(structured: true);
        using var request = fixture.Push();
        var (_, initial) = CreateAutonomousProjection(fixture, new HistoryClock());
        var scope = ResourceScopeRef.Workspace(fixture.Caller.WorkspaceId);
        var shared = Input("documentation", "common-acquisition", scope);
        var inputs = new Mock<IKnowledgeProjectionInputResolver>(MockBehavior.Strict);
        inputs.Setup(resolver => resolver.AuthorizeDeliveryAsync(scope, shared, default)).Returns(Task.CompletedTask);
        var projections = new KnowledgeProjectionService(fixture.Store, null!, fixture.Context, fixture.Context,
            fixture.Authorization, fixture.Sources, null!, inputs.Object, null!, null!, fixture.Resolver, new Audit(), fixture.Clock, null!);
        var other = new RequestContext(Guid.NewGuid(), fixture.Caller.TenantId, fixture.Caller.WorkspaceId);
        var personal = Save(fixture.Caller, "personal");
        var common = Save(other, "common");

        await VerifyAsync(personal, common);
        using (fixture.Context.Push(other))
            await VerifyAsync(common, personal);
        inputs.Verify(resolver => resolver.AuthorizeDeliveryAsync(scope, shared, default), Times.Exactly(2));

        KnowledgeProjectionResource Save(RequestContext caller, string name)
        {
            var artifact = new KnowledgeProjectionArtifact
            {
                ArtifactId = name,
                Kind = KnowledgeArtifactKind.Inline,
                Disposition = KnowledgeArtifactDisposition.Publishable,
                ContentBase64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(name))
            };
            var run = initial with
            {
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = name },
                CreatedBy = caller.PrincipalId,
                ProjectionFlowRunId = "flow-" + name,
                Inputs = [shared],
                SnapshotName = null,
                DestinationEvidence = null,
                Manifest = new() { Artifacts = [artifact] }
            };
            fixture.Store.Add(run);
            return run;
        }

        async Task VerifyAsync(KnowledgeProjectionResource visible, KnowledgeProjectionResource hidden)
        {
            var result = (await projections.GetAsync(visible.Name, visible.Namespace, default)).Value;
            Assert.AreEqual(shared.AcquisitionUid, result.Inputs.Single().AcquisitionUid);
            Assert.AreEqual(visible.Name, result.Manifest!.Artifacts.Single().ArtifactId);
            var failure = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
                projections.GetAsync(hidden.Name, hidden.Namespace, default));
            Assert.AreEqual("projection_access_denied", failure.Code);
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task EachProjectionFlowUsesTheInputEvidenceForItsOwnPayload()
    {
        var fixture = new Fixture(structured: true);
        using var request = fixture.Push();
        var (_, run) = CreateAutonomousProjection(fixture, new HistoryClock());
        var scope = ResourceScopeRef.Workspace(fixture.Caller.WorkspaceId);
        var retained = Input("retained", "first-acquisition", scope);
        var transformed = Input("optional", "second-acquisition", scope);
        AddInput(retained, enabled: true);
        AddInput(transformed, enabled: true);
        var partition = KnowledgeProjectionService.HistoryAddress(run)!.Value;
        var snapshot = fixture.Snapshot with
        {
            Metadata = new() { Name = run.SnapshotName! },
            ProjectionUid = run.Uid,
            KnowledgeSourceUid = run.KnowledgeSourceUid,
            PublicationPartition = partition
        };
        var history = fixture.Observed with
        {
            Metadata = new() { Name = partition.Name },
            KnowledgeSourceUid = run.KnowledgeSourceUid,
            ActiveSnapshotUid = snapshot.Uid
        };
        fixture.Store.Add(snapshot);
        fixture.Store.Add(history);
        fixture.Store.Add(run with
        {
            Inputs = [retained],
            OrchestrationFlowRunId = "orchestration",
            TransformationInputAccess = new Dictionary<string, ProjectionInputAccessEvidence>
            {
                ["transform-optional"] = ProjectionInputAccessEvidence.From(transformed)
            }
        });
        var policy = new Mock<IResourceAccessPolicyService>();
        policy.Setup(service => service.EvaluateAsync(It.IsAny<ResourceAccessIdentity>(), scope, ResourceAccessAction.Use, default))
            .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
        var access = new ProjectionFlowPayloadAccess(fixture.Store, fixture.Context, policy.Object);
        var reader = new FlowRunScope(fixture.Caller.TenantId, new(fixture.Caller.WorkspaceId), fixture.Caller.PrincipalId);

        Assert.IsTrue(await access.CanReadAsync(run.Address, "transform-optional", reader, default));
        AddInput(transformed, enabled: false);
        Assert.IsFalse(await access.CanReadAsync(run.Address, "transform-optional", reader, default));
        Assert.IsFalse(await access.CanReadAsync(run.Address, "orchestration", reader, default));
        Assert.IsTrue(await access.CanReadAsync(run.Address, run.ProjectionFlowRunId, reader, default));
        AddInput(transformed, enabled: true);
        fixture.Store.Add(history with { ActiveSnapshotUid = null, RetiringSnapshots = [snapshot.Uid] });
        Assert.IsFalse(await access.CanReadAsync(run.Address, "orchestration", reader, default));
        Assert.IsFalse(await access.CanReadAsync(run.Address, "transform-optional", reader, default));
        fixture.Store.Add(history with
        {
            ActiveSnapshotUid = null,
            RetiredSnapshots = new Dictionary<Guid, DateTimeOffset>
            { [snapshot.Uid] = DateTimeOffset.UnixEpoch }
        });
        Assert.IsFalse(await access.CanReadAsync(run.Address, run.ProjectionFlowRunId, reader, default));

        void AddInput(KnowledgeProjectionInputEvidence input, bool enabled)
        {
            fixture.Store.Add(new DataSourceResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSource,
                Metadata = new() { Name = input.DataSourceName, Namespace = input.DataSourceNamespace },
                ScopeRef = scope,
                Uid = input.DataSourceUid,
                Generation = input.DataSourceGeneration,
                Definition = new() { DisplayName = input.BindingName, Enabled = enabled }
            });
            fixture.Store.Add(new DataSourceAcquisitionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceAcquisition,
                Metadata = new() { Name = input.AcquisitionId, Namespace = input.DataSourceNamespace },
                ScopeRef = scope,
                Uid = input.AcquisitionUid,
                DataSourceUid = input.DataSourceUid,
                DataSourceScopeRef = scope,
                DataSourceName = input.DataSourceName,
                DataSourceNamespace = input.DataSourceNamespace,
                DataSourceGeneration = input.DataSourceGeneration,
                FlowRunId = input.AcquisitionFlowRunId,
                State = DataSourceAcquisitionState.Succeeded,
                RequestHash = "sample",
                CorrelationId = "sample",
                CreatedBy = fixture.Caller.PrincipalId,
                TenantId = fixture.Caller.TenantId,
                WorkspaceId = fixture.Caller.WorkspaceId,
                CreatedAt = input.AcquiredAt
            });
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task StructuredSnapshotReadsAndActivationUseItsPublicationPartition()
    {
        var fixture = new Fixture(structured: true);
        using var request = fixture.Push();
        var clock = new HistoryClock();
        var (definition, initial) = CreateAutonomousProjection(fixture, clock);
        var scope = ResourceScopeRef.Workspace(fixture.Caller.WorkspaceId);
        var plan = StructuredPlan(initial);
        fixture.Store.Add(definition with
        {
            Definition = definition.Definition with { StructuredOutput = new(plan.Destination, plan.EntitySetUid) }
        });
        var partition = KnowledgeProjectionService.HistoryAddress(initial with { StructuredOutput = plan })!.Value;
        var first = fixture.Snapshot with
        {
            Metadata = new() { Name = "partition-first" },
            KnowledgeSourceUid = definition.Uid,
            PublicationPartition = partition,
            Artifacts = []
        };
        var latest = first with { Metadata = new() { Name = "partition-latest" }, Uid = Guid.NewGuid(), PublishedAt = first.PublishedAt.AddMinutes(1) };
        fixture.Store.Add(first);
        fixture.Store.Add(latest);
        fixture.Store.Add(fixture.Observed with
        {
            Metadata = new() { Name = partition.Name },
            KnowledgeSourceUid = definition.Uid,
            ActiveSnapshotName = latest.Name,
            ActiveSnapshotUid = latest.Uid
        });
        var id = new ProjectionId(definition.Name, ScopeRef: scope);

        Assert.AreEqual(latest.Uid, (await fixture.Snapshots.GetActiveAsync(id, default))?.Snapshot.Uid);
        Assert.AreEqual(KnowledgeSnapshotLifecycleState.Superseded, (await fixture.Snapshots.GetAsync(new(first.Name), default)).LifecycleState);
        await fixture.Snapshots.SelectActiveAsync(id, first.Name, default);
        Assert.AreEqual(first.Uid, (await fixture.Snapshots.GetActiveAsync(id, default))?.Snapshot.Uid);

        using var other = fixture.Context.Push(fixture.Caller with { PrincipalId = Guid.NewGuid() });
        Assert.IsNull(await fixture.Snapshots.GetActiveAsync(id, default));
        Assert.IsEmpty(await fixture.Snapshots.ListAsync(id, default));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void EditorialChangesAndOmittedAcquisitionParametersKeepTheExecutionDefinition()
    {
        var original = new ProjectionDefinition
        {
            DisplayName = "Feed",
            DataSources = [new() { Name = "feed", DataSource = new("feed") }]
        };
        var editorial = KnowledgeDefinitionSemantics.Normalize(original) with { Description = "Updated description" };
        var changed = original with
        {
            DataSources = [original.DataSources[0] with { AcquisitionParameters = JsonSerializer.SerializeToElement(new { region = "north" }) }]
        };

        Assert.IsTrue(KnowledgeDefinitionSemantics.ExecutionEquals(original, editorial));
        Assert.IsFalse(KnowledgeDefinitionSemantics.ExecutionEquals(original, changed));
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(KnowledgeProjectionState.Running, true)]
    [DataRow(KnowledgeProjectionState.Failed, true)]
    [DataRow(KnowledgeProjectionState.Running, false)]
    [DataRow(KnowledgeProjectionState.Failed, false)]
    public async Task ProjectionStatusReadsAuthorizeEveryRetainedInput(KnowledgeProjectionState state, bool autonomous)
    {
        var fixture = new Fixture(structured: true);
        using var requestScope = fixture.Push();
        var scope = ResourceScopeRef.Workspace(fixture.Caller.WorkspaceId);
        var (_, initial) = CreateAutonomousProjection(fixture, new HistoryClock());
        var input = Input("inventory", "part-a", scope);
        var projection = initial with
        {
            State = state,
            Inputs = [input],
            SnapshotName = null,
            Manifest = null,
            Projection = autonomous ? initial.Projection : null
        };
        fixture.Store.Add(projection);
        var inputs = new Mock<IKnowledgeProjectionInputResolver>(MockBehavior.Strict);
        inputs.Setup(resolver => resolver.AuthorizeDeliveryAsync(scope, input, default)).Returns(Task.CompletedTask);
        var projections = new KnowledgeProjectionService(fixture.Store, null!, fixture.Context, fixture.Context,
            fixture.Authorization, fixture.Sources, null!, inputs.Object, null!, null!, fixture.Resolver, new Audit(), fixture.Clock, null!);

        var delivered = await projections.GetAsync(projection.Name, projection.Namespace, default);

        Assert.AreEqual(state, delivered.Value.State);
        Assert.AreEqual(input, delivered.Value.Inputs.Single());
        inputs.Verify(resolver => resolver.AuthorizeDeliveryAsync(scope, input, default), Times.Once);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task FailedRetentionAfterSealCannotPublishAPartialProjection()
    {
        var fixture = new Fixture(structured: true);
        using var requestScope = fixture.Push();
        var clock = new HistoryClock();
        var (_, projection) = CreateAutonomousProjection(fixture, clock);
        var plan = StructuredPlan(projection);
        var ingestion = new Mock<IStructuredIngestion>();
        var receipt = new StructuredIngestionReceipt("first", "digest", "model", 1, "source", "input", "logical",
            "mapping", "application/json", null, []);
        ingestion.Setup(api => api.PrepareAsync(plan, It.IsAny<string>(), "application/json", It.IsAny<Stream>(),
            It.IsAny<DateTimeOffset>(), default)).ReturnsAsync((AcceptedStructuredIngestion _, string id, string _, Stream _, DateTimeOffset _,
                CancellationToken _) => receipt with { PublicationId = id });
        ingestion.Setup(api => api.RetainAsync(plan, It.IsAny<StructuredIngestionReceipt>(), default))
            .ThrowsAsync(new StoreException("retention_refused", "Publication unavailable."));
        var queries = new Mock<IStorePublicationQuery>();
        queries.Setup(api => api.DescribeRecordSchemaAsync(plan.Destination, plan.EntitySetUid, default))
            .ReturnsAsync(JsonSerializer.SerializeToElement(new { type = "object" }));
        var state = new Mock<IRuntimeExecutionStateStore>();
        state.Setup(store => store.TryCreateAsync(It.IsAny<RuntimeExecutionState>(), default)).ReturnsAsync(true);
        var publisher = new KnowledgeOutputPublisher(fixture.Publications, fixture.Store, null!, fixture.Authorization,
            fixture.Context, fixture.Context, null!, state.Object, clock, ingestion: ingestion.Object, queries: queries.Object);
        var inline = new KnowledgeProjectionArtifact
        {
            ArtifactId = "part-a",
            Kind = KnowledgeArtifactKind.Inline,
            Disposition = KnowledgeArtifactDisposition.Publishable,
            MediaType = "application/json",
            ContentBase64 = Convert.ToBase64String("{}"u8)
        };
        var manifest = new KnowledgeProjectionManifest { Artifacts = [inline, inline with { ArtifactId = "part-b" }] };

        var error = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            publisher.PublishAsync(fixture.Source, projection with { StructuredOutput = plan }, manifest, null, default));

        Assert.AreEqual("retention_refused", error.Code);
        ingestion.Verify(api => api.SealAsync(plan, It.IsAny<StructuredIngestionReceipt>(), default), Times.Once);
        ingestion.Verify(api => api.RecordPublicationAsync(plan, It.IsAny<StoreProducerPublication>(), default), Times.Never);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task ProducerRecoveryUsesExactReceiptsAndOldestInputAfterSuccess(bool multiple, bool packManaged)
    {
        var fixture = new Fixture(structured: true);
        using var requestScope = fixture.Push();
        var clock = new HistoryClock();
        var (definition, initial) = CreateAutonomousProjection(fixture, clock);
        var plan = StructuredPlan(initial);
        var scope = plan.Destination.Address.ScopeRef;
        var acquired = clock.Now.AddHours(-2);
        var projection = initial with
        {
            StructuredOutput = plan,
            ProducerPublicationPending = true,
            Inputs = [Input("new", "new", scope) with { AcquiredAt = clock.Now }, Input("old", "old", scope) with { AcquiredAt = acquired }]
        };
        var current = (await fixture.Store.GetExactAsync<StoreResource>(plan.Destination.Address, default))!.Value;
        var producer = new StoreProducerBinding(Guid.NewGuid(), new(plan.ProducerRevision!, new(plan.EntitySetUid),
            new(TimeSpan.FromMinutes(15), true)));
        var management = packManaged ? ResourceGovernance.Pack("fixture/deployment/profile", "fixture/pack", "1.0.0") : current.Governance;
        fixture.Store.Add(current with
        {
            Status = new() { ProvisioningState = ProvisioningState.Succeeded },
            Producers = [producer],
            Governance = management
        });
        var first = fixture.Snapshot.Artifacts.Single();
        var reference = first.Content!;
        var second = first with
        {
            ArtifactId = "second",
            Content = reference with { Store = reference.Store! with { PublicationId = "physical-second", PublicationDigest = "second-digest" } }
        };
        var completed = fixture.Snapshot with
        {
            Metadata = new() { Name = projection.SnapshotName! },
            Uid = Guid.NewGuid(),
            ProjectionUid = projection.Uid,
            ProjectionId = projection.Name,
            PublishedAt = clock.Now,
            KnowledgeSourceUid = definition.Uid,
            PublicationPartition = KnowledgeProjectionService.HistoryAddress(projection),
            Artifacts = multiple ? [first, second] : [first]
        };
        fixture.Store.Add(completed);
        fixture.Store.Add(fixture.Observed with
        {
            Metadata = new() { Name = KnowledgeProjectionService.HistoryAddress(projection)!.Value.Name },
            ActiveSnapshotUid = completed.Uid,
            KnowledgeSourceUid = definition.Uid
        });
        fixture.Store.Add(projection);
        var identities = new Mock<IResourceIdentityCatalog>();
        identities.Setup(api => api.GetIdentityByUidAsync(definition.Uid, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourceIdentitySnapshot(definition.Uid, scope, definition.Namespace, definition.Kind,
                definition.Name, definition.Generation, null, "etag"));
        var access = new Mock<IResourceAccessPolicyService>();
        access.Setup(api => api.EvaluateAsync(new(definition.Uid, scope, definition.Namespace, definition.Kind, definition.Generation),
            scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
        var scopes = new Mock<IResourceScopeOperations>();
        scopes.Setup(api => api.DefaultScopeRef(StoreResourceKinds.Store)).Returns(scope);
        var stores = new StoreService(fixture.Store, scopes.Object, null!, null!, access.Object, null!, [], clock);
        var governance = new Mock<IResourceGovernanceContext>(MockBehavior.Strict);
        var authorityScope = new Mock<IDisposable>();
        if (packManaged)
            governance.Setup(context => context.PushExact(management, plan.Destination.Address)).Returns(authorityScope.Object);
        var ingestion = new StructuredContentIngestion(stores, null!, null!, null!, null!, null!, null!, scopes.Object,
            fixture.Context, fixture.Authorization, new(), new(), identities.Object, access.Object, fixture.Store, governance.Object);
        var projections = new KnowledgeProjectionService(fixture.Store, scopes.Object, fixture.Context, fixture.Context,
            fixture.Authorization, fixture.Sources, null!, Mock.Of<IKnowledgeProjectionInputResolver>(),
            null!, null!, fixture.Resolver, new Audit(), clock, null!, ingestion: ingestion);

        fixture.Authorization.Denied.Add(AuthorizationPermissions.RunsExecute);
        await projections.RecoverPendingAsync(default);
        Assert.IsNull((await GetStoreAsync()).Producers.Single().Publication);
        fixture.Authorization.Denied.Clear();
        await projections.RecoverPendingAsync(default);
        var writes = fixture.Store.Writes;
        await projections.RecoverPendingAsync(default);
        Assert.AreEqual(writes, fixture.Store.Writes, "A completed update must not be replayed.");
        var store = await GetStoreAsync();
        var binding = store.Producers.Single();
        var published = binding.Publication;
        Assert.IsNotNull(published);
        Assert.AreEqual(reference.Store!.PublicationId, published.Reference);
        Assert.AreEqual(reference.Store.PublicationDigest, published.Digest);
        Assert.AreEqual(acquired, published.AcquiredAt);
        Assert.AreEqual(StoreProducerFreshness.Stale, StoreProducerPolicy.Observe(binding, clock.Now).State);
        Assert.IsFalse((await projections.GetAsync(projection.Name, projection.Namespace, default)).Value.ProducerPublicationPending);
        Assert.AreEqual(multiple, published.References("physical-second", "second-digest"));
        Assert.AreEqual(current.Definition, store.Definition);
        Assert.AreEqual(management, store.Governance);
        if (packManaged)
        {
            governance.Verify(context => context.PushExact(management, plan.Destination.Address), Times.Once);
            authorityScope.Verify(lease => lease.Dispose(), Times.Once);
        }
        governance.VerifyNoOtherCalls();
        if (multiple)
        {
            var revision = new StoreModelRevision(plan.Destination.ModelRevisionUid, null!, plan.LogicalSource,
                [new(plan.EntitySetUid, "items")], clock.Now);
            var profile = new StoreProfileSnapshot(current.Definition.Storage, null!, default, null!, plan.LogicalSource, default);
            var tools = new StoreReadToolExecution(null!, null!, null!, null!);
            var failure = await Assert.ThrowsExactlyAsync<ToolResolutionException>(() =>
                tools.InvokeAsync(StoreReadTool.QueryDefinition.Name, store with { ModelRevisions = [revision] }, profile,
                    new(scope, store.Address), JsonSerializer.SerializeToElement(new { storeUid = store.Uid }), Guid.NewGuid(), default));
            Assert.AreEqual("store_tool_publication_unavailable", failure.Code);
        }

        async Task<StoreResource> GetStoreAsync() =>
            (await fixture.Store.GetExactAsync<StoreResource>(plan.Destination.Address, default))!.Value;
    }

    private static AcceptedStructuredIngestion StructuredPlan(KnowledgeProjectionResource projection)
    {
        var target = projection.DestinationEvidence!;
        var source = projection.Projection!;
        var schema = new SchemaBindingSnapshot("/logicalSource", "json-schema", null,
            JsonSerializer.SerializeToElement(new { type = "object" }), "schema");
        return new(new(target.Address, target.StoreUid, target.ModelRevisionUid), target.EntitySetUid, schema,
            JsonSerializer.SerializeToElement(new { sourcePointer = "" }), "1", source.Address, null)
        {
            ProducerRevision = new(source.Address, source.Uid, source.Generation)
        };
    }
}
