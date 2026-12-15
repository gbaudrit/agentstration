using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Artifacts;
using Agentstration.Artifacts.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Artifacts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Tools.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests : ResourceManagementApiTestBase
{

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InstanceKnowledgePublishesLogicalToolsAndExecutesAgainstItsOperationalSnapshot(bool explicitNullSelectors)
    {
        await using var factory = Factory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(new KnowledgeToolsetProbeModel())));
        });
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var source = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            Source("tool-input", fixture, JsonSerializer.SerializeToElement(new { dataset = "instance-tool-content" })), default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        _ = await AcquireAsync(client, source.Value.Name);
        var knowledge = await factory.Services.GetRequiredService<KnowledgeSourceManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            Metadata = new() { Name = "instance-tools" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Instance Tools",
                Output = new(fixture.Storage, new(Write: true)),
                DataSources = [new() { Name = "input", DataSource = new(source.Value.Name, Owner) }],
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                RetrievalFlow = new() { Name = "knowledge-retrieval-builtin", ScopeRef = Owner }
            }
        }, default);
        _ = await factory.Services.GetRequiredService<KnowledgeProjectionService>().StartAsync(
            new(knowledge.Value.Name, ScopeRef: Owner), new(), default);
        using var response = await client.PostAsJsonAsync($"/api/knowledgesources/{knowledge.Value.Name}/tool-exposure?scopeRef=/instance",
            new PublishKnowledgeSourceToolExposureRequest());
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var exposure = (await response.Content.ReadFromJsonAsync<KnowledgeSourceToolExposureResource>())!;
        Assert.AreEqual(ResourceScopeRef.Workspace(fixture.Context.WorkspaceId), exposure.ScopeRef);
        Assert.AreEqual(Owner, exposure.ToolSet.ScopeRef);
        Assert.HasCount(5, exposure.Operations);
        Assert.IsTrue(exposure.Operations.All(value => value.Tool.ScopeRef == Owner));
        using var reloaded = await client.GetAsync($"/api/knowledgesources/{knowledge.Value.Name}/tool-exposure?scopeRef=/instance");
        Assert.AreEqual(HttpStatusCode.OK, reloaded.StatusCode);
        foreach (var operation in exposure.Operations)
        {
            var request = operation.Operation == KnowledgeSourceOperation.SearchRegex
                ? JsonSerializer.SerializeToElement(new { pattern = "instance-tool-content" }) : Empty;
            if (explicitNullSelectors)
            {
                request = operation.Operation switch
                {
                    KnowledgeSourceOperation.SearchRegex => JsonSerializer.Deserialize<JsonElement>("""{"snapshotId":null,"cursor":null,"preparationId":null,"pattern":"instance-tool-content"}"""),
                    KnowledgeSourceOperation.Read => JsonSerializer.Deserialize<JsonElement>("""{"snapshotId":null,"cursor":null,"preparationId":null,"documentId":null,"range":null}"""),
                    _ => JsonSerializer.Deserialize<JsonElement>("""{"snapshotId":null}""")
                };
            }
            using var executed = await client.PostAsJsonAsync($"/api/tools/{operation.Tool.Name}/run?scopeRef=/instance",
                new RunToolRequest(request, ToolRunMode.Execute));
            if (operation.Operation is KnowledgeSourceOperation.Read or KnowledgeSourceOperation.SearchRegex)
            {
                Assert.AreEqual(HttpStatusCode.Conflict, executed.StatusCode, await executed.Content.ReadAsStringAsync());
                var problem = await executed.Content.ReadFromJsonAsync<JsonElement>();
                StringAssert.EndsWith(problem.GetProperty("type").GetString(), "deferred_tool_admission_required");
                var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services,
                    $"instance-content-{operation.Operation.ToString().ToLowerInvariant()}", [operation.Tool], default);
                var input = "Invoke the assigned Tool.\n" + KnowledgeToolsetProbeModel.ContentProbePrefix + request.GetRawText();
                var run = await RunKnowledgeAgentAsync(factory, agent, input, Owner);
                StringAssert.Contains(run.Status.Response!, "instance-tool-content");
            }
            else
            {
                Assert.AreEqual(HttpStatusCode.OK, executed.StatusCode, await executed.Content.ReadAsStringAsync());
                var result = (await executed.Content.ReadFromJsonAsync<RunToolResponse>())!;
                Assert.AreEqual("completed", result.Status, JsonSerializer.Serialize(result));
                Assert.Contains(operation.Operation == KnowledgeSourceOperation.GetStatus ? "activeSnapshotId" : "contributions",
                    result.Output!.Value.GetRawText());
            }
            var substituted = request.Deserialize<Dictionary<string, object?>>()!;
            substituted["source"] = new { name = "substituted" };
            using var overrideSource = await client.PostAsJsonAsync($"/api/tools/{operation.Tool.Name}/run?scopeRef=/instance",
                new RunToolRequest(JsonSerializer.SerializeToElement(substituted), ToolRunMode.Execute));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, overrideSource.StatusCode);
        }

    }

    [TestMethod]
    public async Task NativeProjectionAndRetrievalHonorLowerStorageReadBounds()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var original = (await factory.Services.GetRequiredService<IResourceStore>().GetExactAsync<StorageResource>(fixture.Storage.Storage, default))!.Value;
        var bounded = await factory.Services.GetRequiredService<StorageManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            Metadata = new() { Name = "small-read-bound" },
            ScopeRef = Owner,
            Definition = original.Definition with
            {
                Envelope = JsonSerializer.SerializeToElement(new
                { list = true, stat = true, read = true, write = true, maximumReadBytes = 4 })
            }
        }, default);
        var reference = new StorageRevisionReference(new(Owner, bounded.Value.Namespace, bounded.Value.Kind, bounded.Value.Name),
            bounded.Value.Uid, bounded.Value.Generation, StorageDigests.Binding(bounded.Value.Definition));
        var definition = Source("bounded-content", fixture, JsonSerializer.SerializeToElement(new { dataset = "bounded-reading" }));
        var input = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(definition with
        { Definition = definition.Definition with { Dataset = definition.Definition.Dataset! with { Storage = reference } } }, default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        _ = await AcquireAsync(client, input.Value.Name);
        var knowledge = await factory.Services.GetRequiredService<KnowledgeSourceManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            Metadata = new() { Name = "bounded-knowledge" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Bounded Knowledge",
                Output = new(reference, new(Write: true)),
                DataSources = [new() { Name = "bounded", DataSource = new(input.Value.Name, Owner) }],
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                RetrievalFlow = new() { Name = "knowledge-retrieval-builtin", ScopeRef = Owner }
            }
        }, default);
        _ = await factory.Services.GetRequiredService<KnowledgeProjectionService>().StartAsync(new(knowledge.Value.Name, ScopeRef: Owner), new(), default);
        var snapshot = (await factory.Services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(new(knowledge.Value.Name, ScopeRef: Owner), default))!.Snapshot;
        Assert.AreEqual(4, snapshot.Artifacts[0].Content!.Target.Policy.MaximumReadBytes);
        var native = await factory.Services.GetRequiredService<KnowledgeAccessService>().ReadAsync(new(knowledge.Value.Name, ScopeRef: Owner),
            new() { SnapshotId = snapshot.Name }, default);
        Assert.AreEqual("ready", native.State);
        Assert.Contains("bounded-reading", native.Chunks.Single().Content);
        var retrieved = await factory.Services.GetRequiredService<KnowledgeRetrievalService>().SearchAsync(new(knowledge.Value.Name, ScopeRef: Owner), new() { Query = "bounded-reading" }, default);
        Assert.IsNotEmpty(retrieved.Items);
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(3600, false)]
    public async Task NativeKnowledgeProjectsTwoInputsThroughAwpIntoAnIndependentRetainedStorage(int maximumAgeSeconds, bool expectAlphaRefresh)
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var management = factory.Services.GetRequiredService<DataSourceManagementService>();
        var first = await management.CreateAsync(Source("knowledge-alpha", fixture, JsonSerializer.SerializeToElement(new { dataset = "alpha" })), default);
        var second = await management.CreateAsync(Source("knowledge-beta", fixture, JsonSerializer.SerializeToElement(new { dataset = "beta" })), default);
        var resources = factory.Services.GetRequiredService<IResourceStore>();
        var original = (await resources.GetExactAsync<StorageResource>(fixture.Storage.Storage, default))!.Value;
        var output = await factory.Services.GetRequiredService<StorageManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            Metadata = new() { Name = "knowledge-output" },
            ScopeRef = Owner,
            Definition = original.Definition with { DisplayName = "Independent Knowledge output" }
        }, default);
        var outputReference = new StorageRevisionReference(new(Owner, output.Value.Namespace, output.Value.Kind, output.Value.Name),
            output.Value.Uid, output.Value.Generation, StorageDigests.Binding(output.Value.Definition));
        var transformedBytes = Encoding.UTF8.GetBytes("{\"dataset\":\"normalized-alpha\"}");
        var transform = await PublishAsync(factory.Services, "knowledge-normalize", KnowledgeFlowContracts.ArtifactTransformation,
            JsonSerializer.SerializeToElement(new
            {
                artifacts = new[] { new { artifactId = "normalized-alpha", kind = "inline",
                disposition = "publishable", mediaType = "application/json", contentBase64 = Convert.ToBase64String(transformedBytes) } }
            }));
        var sources = factory.Services.GetRequiredService<KnowledgeSourceManagementService>();
        var created = await sources.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            Metadata = new() { Name = "native-retained" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Native retained Knowledge",
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                RetrievalFlow = new() { Name = "knowledge-retrieval-builtin", ScopeRef = Owner },
                Output = new(outputReference, new(Write: true)),
                DataSources = [new() { Name = "alpha", DataSource = new(first.Value.Name, Owner),
                    RefreshIfNecessary = true, MaximumAge = TimeSpan.FromSeconds(maximumAgeSeconds),
                    TransformationFlow = new() { Name = transform.Flow.Name, ScopeRef = Owner, Version = transform.Version, UseActiveVersion = false } },
                    new() { Name = "beta", DataSource = new(second.Value.Name, Owner),
                        RefreshIfNecessary = false, MaximumAge = TimeSpan.FromSeconds(maximumAgeSeconds) }]
            }
        }, default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var initialAcquisition = await AcquireAsync(client, first.Value.Name);
        var initialBeta = await AcquireAsync(client, second.Value.Name);
        Assert.IsNotNull(initialAcquisition.Manifest);
        var acquiredId = initialAcquisition.Manifest.Artifacts.Single().ArtifactId;
        var acquiredArtifact = await client.GetFromJsonAsync<FlowRunArtifactResource>($"/api/artifacts/flow-run-artifacts/{acquiredId}");
        Assert.IsNotNull(acquiredArtifact);
        Assert.AreEqual(first.Value.Name, acquiredArtifact.ProducerResource!.Value.Name);
        Assert.AreEqual(initialAcquisition.FlowRunId, acquiredArtifact.ProducerFlowRunId);
        Assert.AreEqual(initialAcquisition.Name, acquiredArtifact.ProducerExecutionId);
        Assert.IsNull(acquiredArtifact.SourceArtifactId);
        Assert.AreEqual(fixture.Storage.StorageUid, acquiredArtifact.Receipt.Materialization!.Target.Storage.StorageUid);
        Assert.AreEqual(initialAcquisition.Content!.Key, acquiredArtifact.Receipt.Materialization.Key);
        var durableStore = factory.Services.GetRequiredService<IArtifactDurableStore>();
        await Assert.ThrowsAsync<ArtifactValidationException>(() => durableStore.ReadAsync(new(Guid.NewGuid()),
            acquiredArtifact.Receipt.OpaqueReference, 0, 4, default));
        await Assert.ThrowsAsync<ArtifactValidationException>(() => durableStore.ResetAsync(new(fixture.Context.WorkspaceId),
            acquiredArtifact.Receipt.OpaqueReference, default));
        var substituted = ArtifactStorageReferences.Encode(acquiredArtifact.Receipt.Materialization with { Sha256 = new string('0', 64) });
        await Assert.ThrowsAsync<ArtifactValidationException>(() => durableStore.ReadAsync(new(fixture.Context.WorkspaceId), substituted, 0, 4, default));
        var projections = factory.Services.GetRequiredService<KnowledgeProjectionService>();
        var request = new StartKnowledgeProjectionRequest { IdempotencyKey = "native-integration" };
        var overlapping = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => projections.StartAsync(new(created.Value.Name, ScopeRef: Owner), request, default)));
        Assert.AreEqual(1, overlapping.Select(value => value.Value.Uid).Distinct().Count());
        var completed = overlapping[0];
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, completed.Value.State, completed.Value.ErrorMessage);
        Assert.HasCount(2, completed.Value.Inputs);
        var alpha = completed.Value.Inputs.Single(input => input.BindingName == "alpha");
        var beta = completed.Value.Inputs.Single(input => input.BindingName == "beta");
        Assert.AreEqual(first.Value.Uid, alpha.DataSourceUid);
        Assert.AreEqual(second.Value.Uid, beta.DataSourceUid);
        Assert.IsFalse(string.IsNullOrWhiteSpace(alpha.AcquisitionId));
        Assert.AreNotEqual(alpha.AcquisitionId, beta.AcquisitionId);
        Assert.IsNotNull(alpha.StorageInput);
        Assert.AreEqual(alpha.AcquiredArtifacts[0].Digest, alpha.StorageInput.Sha256);
        Assert.AreEqual(expectAlphaRefresh, alpha.AcquisitionId != initialAcquisition.Name);
        Assert.AreEqual(initialBeta.Name, beta.AcquisitionId);
        Assert.IsNotNull(alpha.TransformationFlowRunId);
        var snapshots = factory.Services.GetRequiredService<KnowledgeSnapshotService>();
        var activeView = (await snapshots.GetActiveAsync(new(created.Value.Name, ScopeRef: Owner), default))!;
        Assert.AreEqual(KnowledgeSnapshotLifecycleState.Active, activeView.LifecycleState);
        var published = activeView.Snapshot;
        var listedSnapshots = await client.GetFromJsonAsync<KnowledgeSnapshotView[]>(
            $"/api/knowledgesources/{created.Value.Name}/snapshots?scopeRef=/instance");
        Assert.AreEqual(KnowledgeSnapshotLifecycleState.Active, listedSnapshots!.Single().LifecycleState);
        Assert.AreEqual(KnowledgeSnapshotLifecycleState.Active,
            (await snapshots.GetAsync(new(published.Name, published.Namespace), default)).LifecycleState);
        Assert.HasCount(2, published.Artifacts);
        Assert.IsTrue(published.Artifacts.All(item => item.Content?.Target.Storage.StorageUid == output.Value.Uid));
        Assert.AreNotEqual(fixture.Storage.StorageUid, published.Artifacts[0].Content!.Target.Storage.StorageUid);
        Assert.IsNotNull(published.Artifacts[0].Content!.Binding);
        Assert.AreEqual(original.Definition.Type.TypeUid, published.Artifacts[0].Content!.Binding!.Type.TypeUid);
        Assert.AreEqual("storage.local.retained-json-record/v1", published.Artifacts[0].Content!.Binding!.PublicationContract);
        var catalog = await client.GetFromJsonAsync<FlowRunArtifactResource[]>("/api/artifacts/flow-run-artifacts");
        Assert.IsNotNull(catalog);
        foreach (var entry in published.Artifacts)
        {
            var record = catalog.Single(item => item.ArtifactId.ToString() == entry.ArtifactId);
            Assert.AreEqual(created.Value.Name, record.ProducerResource!.Value.Name);
            Assert.AreEqual(completed.Value.ProjectionFlowRunId, record.ProducerFlowRunId);
            Assert.AreEqual(completed.Value.Name, record.ProducerExecutionId);
            Assert.AreEqual(output.Value.Uid, record.Receipt.Materialization!.Target.Storage.StorageUid);
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(entry.Content),
                JsonSerializer.SerializeToElement(record.Receipt.Materialization.Publication)));
        }
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(fixture.Context))
        {
            var preview = await factory.Services.GetRequiredService<DurableArtifactContentReader>().ReadAsync(
                FlowRunArtifactId.Parse(published.Artifacts[0].ArtifactId), null, 0, 65536, "snapshot-artifact-preview", default);
            Assert.Contains("normalized-alpha", preview.Text);
        }
        var publications = factory.Services.GetRequiredService<IStoragePublicationGateway>();
        var bytes = await publications.ReadAsync(published.Artifacts[0].Content!, 0, 65536, default);
        var retainedJson = "[" + Encoding.UTF8.GetString(transformedBytes) + "]";
        Assert.AreEqual(retainedJson, Encoding.UTF8.GetString(bytes.Span));
        var retry = await projections.StartAsync(new(created.Value.Name, ScopeRef: Owner), request, default);
        Assert.AreEqual(completed.Value.Uid, retry.Value.Uid);
        var retrieved = await factory.Services.GetRequiredService<KnowledgeRetrievalService>().SearchAsync(
            new(created.Value.Name, ScopeRef: Owner), new() { Query = "normalized-alpha" }, default);
        Assert.AreEqual(published.Uid, retrieved.SnapshotUid);
        Assert.IsNotEmpty(retrieved.Items);
        var next = await projections.StartAsync(new(created.Value.Name, ScopeRef: Owner), new() { IdempotencyKey = "next-publication" }, default);
        Assert.AreNotEqual(published.Name, next.Value.SnapshotName);
        Assert.AreEqual(retainedJson, Encoding.UTF8.GetString((await publications.ReadAsync(published.Artifacts[0].Content!, 0, 65536, default)).Span));
        await Assert.ThrowsAsync<KnowledgeProjectionException>(() => projections.StartAsync(new(created.Value.Name, ScopeRef: Owner),
            request with { Parameters = JsonSerializer.SerializeToElement(new { changed = true }) }, default));
        var active = (await snapshots.GetActiveAsync(new(created.Value.Name, ScopeRef: Owner), default))!.Snapshot;
        Assert.AreEqual(next.Value.SnapshotName, active.Name);
        await Assert.ThrowsAsync<StorageException>(() => publications.PrepareRecordsAsync(published.Artifacts[0].Content!.Target,
            completed.Value.Name + ":normalized-alpha", [JsonSerializer.SerializeToElement(new { changed = true })], default));
        var shared = await sources.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            Metadata = new() { Name = "shared-input-view" },
            ScopeRef = Owner,
            Definition = created.Value.Definition with { DisplayName = "Another view", DataSources = [new() { Name = "shared", DataSource = new(first.Value.Name, Owner) }] }
        }, default);
        var alternate = await projections.StartAsync(new(shared.Value.Name, ScopeRef: Owner), new() { IdempotencyKey = "shared-view" }, default);
        Assert.AreNotEqual(next.Value.SnapshotName, alternate.Value.SnapshotName);
        Assert.AreEqual(next.Value.Inputs[0].AcquisitionId, alternate.Value.Inputs[0].AcquisitionId);
        await Assert.ThrowsAsync<KnowledgeSnapshotException>(() => snapshots.ResolveForRetrievalAsync(new(shared.Value.Name, ScopeRef: Owner), published.Name, default));
        var forged = published.Artifacts[0].Content! with { Version = new string('0', 64) };
        await Assert.ThrowsAsync<StorageException>(() => publications.ReadAsync(forged, 0, 100, default));
        var brokenFlow = await PublishAsync(factory.Services, "knowledge-empty-projection", KnowledgeFlowContracts.Projection,
            JsonSerializer.SerializeToElement(new { artifacts = Array.Empty<object>() }));
        var changed = await sources.PutExactAsync(Owner, new(created.Value.Name), created.Value.Definition with
        { ProjectionFlow = new() { Name = brokenFlow.Flow.Name, ScopeRef = Owner, Version = brokenFlow.Version, UseActiveVersion = false } }, created.ETag, default);
        await Assert.ThrowsAsync<KnowledgeProjectionException>(() => projections.StartAsync(new(created.Value.Name, ScopeRef: Owner), new() { IdempotencyKey = "failure" }, default));
        Assert.AreEqual(next.Value.SnapshotName, (await snapshots.GetActiveAsync(new(created.Value.Name, ScopeRef: Owner), default))!.Snapshot.Name);
        _ = await sources.SetEnabledAsync(new(created.Value.Name, ScopeRef: Owner), false, changed.ETag, default);
        await Assert.ThrowsAsync<KnowledgeRetrievalException>(() => factory.Services.GetRequiredService<KnowledgeRetrievalService>()
            .SearchAsync(new(created.Value.Name, ScopeRef: Owner), new() { Query = "alpha" }, default));
        var revisedInput = await management.PutAsync(first.Value.Namespace, first.Value.Name, Owner,
            first.Value.Definition with { DisplayName = "Revised input" }, first.ETag, default);
        Assert.AreEqual(first.Value.Generation, revisedInput.Value.Generation);
        var editedShared = await sources.PutExactAsync(Owner, new(shared.Value.Name),
            shared.Value.Definition with { DisplayName = "Cosmetic edit" }, shared.ETag, default);
        Assert.AreEqual(shared.Value.Generation, editedShared.Value.Generation);
        var explicitlyRebound = await sources.PutExactAsync(Owner, new(shared.Value.Name), editedShared.Value.Definition,
            editedShared.ETag, default, rebindDependencies: true);
        Assert.AreEqual(revisedInput.Value.Generation, explicitlyRebound.Value.Composition!.DataSources.Single().DataSourceGeneration);
        var renamed = await factory.Services.GetRequiredService<StorageManagementService>().PutExactAsync(Owner, output.Value.Namespace,
            output.Value.Name, output.Value.Definition with { DisplayName = "Edited Storage" }, output.ETag, default);
        Assert.AreEqual(output.Value.Uid, renamed.Value.Uid);
        Assert.AreEqual(output.Value.Generation, renamed.Value.Generation);
        var retained = published.Artifacts[0].Content!;
        Assert.AreEqual(retainedJson, Encoding.UTF8.GetString((await publications.ReadAsync(retained, 0, 65536, default)).Span));
        var wrongRevision = retained with
        {
            Target = retained.Target with { Storage = retained.Target.Storage with { Generation = renamed.Value.Generation + 1 } }
        };
        var stale = await Assert.ThrowsAsync<StorageException>(() => publications.ReadAsync(wrongRevision, 0, 100, default));
        Assert.AreEqual("storage_revision_stale", stale.Code);
        var restricted = await factory.Services.GetRequiredService<StorageManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            Metadata = new() { Name = "restricted-publications" },
            ScopeRef = Owner,
            Definition = original.Definition with { Envelope = JsonSerializer.SerializeToElement(new { list = true, stat = true, read = true, write = true, prefix = "allowed/", keyFrom = "allowed/z" }) }
        }, default);
        var restrictedRef = new StorageRevisionReference(new(Owner, restricted.Value.Namespace, restricted.Value.Kind, restricted.Value.Name),
            restricted.Value.Uid, restricted.Value.Generation, StorageDigests.Binding(restricted.Value.Definition));
        var rangeFailure = await Assert.ThrowsAsync<StorageException>(() => publications.PrepareAsync(
            new(restrictedRef, new(Owner, created.Value.Address), new(Write: true, Prefix: "allowed/")), "outside-key-range", transformedBytes, default));
        Assert.AreEqual("storage_publication_forbidden", rangeFailure.Code);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisabledNativeKnowledgeDraftRetainsValidationAndRequiresSupportedCompositionBeforeActivation(bool workspaceOwner)
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        var bootstrap = await GetBootstrapContextAsync(factory);
        var workspace = ResourceScopeRef.Workspace(bootstrap.WorkspaceId);
        var knowledgeOwner = workspaceOwner ? workspace : Owner;
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var sources = factory.Services.GetRequiredService<DataSourceManagementService>();
        var input = await sources.CreateAsync(Source("draft-input", fixture, JsonSerializer.SerializeToElement(new { dataset = "draft" })), default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, knowledgeOwner);
        var properties = new KnowledgeSourceProperties
        {
            DisplayName = "Prepared Knowledge",
            Enabled = false,
            ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner, Version = "1.0.0", UseActiveVersion = false },
            RetrievalFlow = new() { Name = "knowledge-retrieval-builtin", ScopeRef = Owner, Version = "1.0.0", UseActiveVersion = false },
            DataSources = [new() { Name = "dataset", DataSource = new(input.Value.Name, Owner) }]
        };
        var policies = factory.Services.GetRequiredService<IResourceAccessPolicyService>();
        async Task GrantUseAsync(Resource resource) => _ = await policies.PutAsync(new(new(resource.Uid,
            resource.ScopeRef!.Value, resource.Namespace, resource.Kind),
            [new(workspace, [ResourceAccessAction.Discover, ResourceAccessAction.Use], true)]), null, default);
        if (workspaceOwner)
        {
            using var denied = await client.PostAsJsonAsync("/api/knowledgesources", new CreateKnowledgeSourceRequest("denied-draft", properties, ScopeRef: knowledgeOwner));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, denied.StatusCode, await denied.Content.ReadAsStringAsync());
            Assert.Contains("data_source_not_found", await denied.Content.ReadAsStringAsync());
            await GrantUseAsync(input.Value);
        }
        using var created = await client.PostAsJsonAsync("/api/knowledgesources", new CreateKnowledgeSourceRequest("native-draft", properties, ScopeRef: knowledgeOwner));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var draft = (await created.Content.ReadFromJsonAsync<KnowledgeSourceResource>())!;
        Assert.IsFalse(draft.Definition.Enabled);
        var path = $"/api/knowledgesources/native-draft?scopeRef={Uri.EscapeDataString(knowledgeOwner.Value)}";
        var readiness = (await client.GetFromJsonAsync<KnowledgeSourceReadiness>($"/api/knowledgesources/native-draft/readiness?scopeRef={Uri.EscapeDataString(knowledgeOwner.Value)}"))!;
        Assert.IsFalse(readiness.Ready);

        using var editRequest = new HttpRequestMessage(HttpMethod.Put, path)
        { Content = JsonContent.Create(new PutKnowledgeSourceRequest(properties with { DisplayName = "Edited draft" })) };
        editRequest.Headers.IfMatch.Add(created.Headers.ETag!);
        using var edited = await client.SendAsync(editRequest);
        Assert.AreEqual(HttpStatusCode.OK, edited.StatusCode, await edited.Content.ReadAsStringAsync());
        var saved = (await edited.Content.ReadFromJsonAsync<KnowledgeSourceResource>())!;
        Assert.AreEqual("Edited draft", saved.Definition.DisplayName);
        using var enableRequest = new HttpRequestMessage(HttpMethod.Put,
            $"/api/knowledgesources/native-draft/enabled?scopeRef={Uri.EscapeDataString(knowledgeOwner.Value)}")
        { Content = JsonContent.Create(new SetKnowledgeSourceEnabledRequest(true)) };
        enableRequest.Headers.IfMatch.Add(edited.Headers.ETag!);
        using var enabled = await client.SendAsync(enableRequest);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, enabled.StatusCode, await enabled.Content.ReadAsStringAsync());
        Assert.Contains("knowledge_projection_dataset_input_unsupported", await enabled.Content.ReadAsStringAsync());
        using var enabledPutRequest = new HttpRequestMessage(HttpMethod.Put, path)
        { Content = JsonContent.Create(new PutKnowledgeSourceRequest(saved.Definition with { Enabled = true })) };
        enabledPutRequest.Headers.IfMatch.Add(edited.Headers.ETag!);
        using var enabledPut = await client.SendAsync(enabledPutRequest);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, enabledPut.StatusCode, await enabledPut.Content.ReadAsStringAsync());

        // An unsupported native input must not hide invalid or foreign references later in the graph.
        var invalidDefinitions = new[]
        {
            properties with { DataSources = [properties.DataSources[0], new() { Name = "foreign", DataSource = new("foreign", ResourceScopeRef.Workspace(Guid.NewGuid())) }] },
            properties with { DataSources = [properties.DataSources[0] with { TransformationFlow = new() { Name = "missing-transformation", ScopeRef = Owner } }] }
        };
        for (var index = 0; index < invalidDefinitions.Length; index++)
        {
            using var invalid = await client.PostAsJsonAsync("/api/knowledgesources", new CreateKnowledgeSourceRequest($"invalid-draft-{index}", invalidDefinitions[index], ScopeRef: knowledgeOwner));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, invalid.StatusCode, await invalid.Content.ReadAsStringAsync());
            Assert.DoesNotContain("knowledge_projection_dataset_input_unsupported", await invalid.Content.ReadAsStringAsync());
        }
        if (!workspaceOwner) await GrantUseAsync(saved);
        SelectConsoleContext(client, workspace);
        using var projection = await client.PostAsJsonAsync($"/api/knowledgesources/native-draft/projections?scopeRef={Uri.EscapeDataString(knowledgeOwner.Value)}", new StartKnowledgeProjectionRequest());
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, projection.StatusCode, await projection.Content.ReadAsStringAsync());
        Assert.Contains("knowledge_projection_source_disabled", await projection.Content.ReadAsStringAsync());
        Assert.IsEmpty((await client.GetFromJsonAsync<KnowledgeProjectionResource[]>($"/api/knowledgesources/native-draft/projections?scopeRef={Uri.EscapeDataString(knowledgeOwner.Value)}"))!);
        SelectConsoleContext(client, knowledgeOwner);

        // Replacing the unsupported input resolves a complete fresh graph before enabling.
        var legacy = await sources.CreateAsync(new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            Metadata = new() { Name = "supported-input" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Supported input",
                Profile = new("artifact-import-builtin", Owner),
                Configuration = JsonSerializer.SerializeToElement(new { artifactIds = Array.Empty<string>() })
            }
        }, default);
        if (workspaceOwner) await GrantUseAsync(legacy.Value);
        using var supportedRequest = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = JsonContent.Create(new PutKnowledgeSourceRequest(properties with
            { Enabled = true, DataSources = [properties.DataSources[0] with { DataSource = new(legacy.Value.Name, Owner) }] }))
        };
        supportedRequest.Headers.IfMatch.Add(edited.Headers.ETag!);
        using var supported = await client.SendAsync(supportedRequest);
        Assert.AreEqual(HttpStatusCode.OK, supported.StatusCode, await supported.Content.ReadAsStringAsync());
        var executable = (await supported.Content.ReadFromJsonAsync<KnowledgeSourceResource>())!;
        Assert.IsTrue(executable.Definition.Enabled);
        Assert.IsNotNull(executable.Composition);
        Assert.AreEqual(legacy.Value.Uid, executable.Composition.DataSources.Single().DataSourceUid);
        Assert.AreEqual(legacy.Value.Generation, executable.Composition.DataSources.Single().DataSourceGeneration);
    }

    [TestMethod]
    public async Task RealOperationAcquiresTwoIsolatedDatasetsIntoOneLocalStorageAndRetainsHistory()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var management = factory.Services.GetRequiredService<DataSourceManagementService>();
        var first = await management.CreateAsync(Source("first", fixture, JsonSerializer.SerializeToElement(new { dataset = "alpha" })), default);
        var second = await management.CreateAsync(Source("second", fixture, JsonSerializer.SerializeToElement(new { dataset = "beta" })), default);
        Assert.IsTrue((await management.GetReadinessAsync(first.Value.Namespace, first.Value.Name, Owner, default)).CanAcquire);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        using var targetsResponse = await client.GetAsync("/api/datasources/first/acquisition-targets?scopeRef=/instance");
        Assert.AreEqual(HttpStatusCode.OK, targetsResponse.StatusCode, await targetsResponse.Content.ReadAsStringAsync());
        Assert.IsEmpty((await targetsResponse.Content.ReadFromJsonAsync<DataSourceAcquisitionTargetView[]>())!);
        using var knowledge = await client.PostAsJsonAsync("/api/knowledgesources", new CreateKnowledgeSourceRequest("native-knowledge", new()
        {
            DisplayName = "Native Knowledge",
            Enabled = true,
            ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner, Version = "1.0.0", UseActiveVersion = false },
            RetrievalFlow = new() { Name = "knowledge-retrieval-builtin", ScopeRef = Owner, Version = "1.0.0", UseActiveVersion = false },
            DataSources = [new() { Name = "dataset", DataSource = new(first.Value.Name, Owner) }]
        }, ScopeRef: Owner));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, knowledge.StatusCode, await knowledge.Content.ReadAsStringAsync());
        var problem = await knowledge.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("https://agentstration.dev/problems/knowledge_projection_dataset_input_unsupported", problem.GetProperty("type").GetString());
        var one = await AcquireAsync(client, first.Value.Name);
        var two = await AcquireAsync(client, second.Value.Name);
        Assert.AreNotEqual(one.Content!.Key, two.Content!.Key);
        Assert.AreEqual(one.Dataset!.Definition.Storage, two.Dataset!.Definition.Storage);
        Assert.AreEqual(one.Dataset.Definition.Acquisition.Operation, two.Dataset.Definition.Acquisition.Operation);
        Assert.AreNotEqual(one.Dataset.Partition, two.Dataset.Partition);
        var nested = Source("nested", fixture, JsonSerializer.SerializeToElement(new { dataset = "nested" }));
        await Assert.ThrowsAsync<DataSourceValidationException>(() => management.CreateAsync(nested with
        { Definition = nested.Definition with { Dataset = nested.Definition.Dataset! with { Rule = nested.Definition.Dataset.Rule with { Prefix = one.Dataset.Partition } } } }, default));
        Assert.IsNull(one.Composition);
        Assert.AreEqual(fixture.Operation.Uid, one.Dataset.Operation.Uid);
        Assert.AreEqual("alpha", await ReadDatasetAsync(client, one.Name));
        Assert.AreEqual("beta", await ReadDatasetAsync(client, two.Name));
        var history = await client.GetFromJsonAsync<DataSourceAcquisitionResource[]>("/api/datasources/first/acquisitions?scopeRef=/instance");
        Assert.HasCount(1, history!);
        Assert.AreEqual(one.Content.Version, history![0].Content!.Version);

        // Shared placement does not confer the other dataset's content authority.
        var gateway = factory.Services.GetRequiredService<IStorageContentGateway>();
        var target = DataSourceDatasetCompositionService.Target(one, Owner);
        await Assert.ThrowsAsync<Agentstration.Storage.StorageException>(() => gateway.ReadAsync(
            target, two.Content.Reference, 0, 100, default));
        using var overrideCall = await client.PostAsJsonAsync("/api/datasources/first/acquisitions?scopeRef=/instance",
            new StartDataSourceAcquisitionRequest { Parameters = JsonSerializer.SerializeToElement(new { dataset = "beta", store = "other" }) });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, overrideCall.StatusCode);

        var disabled = await factory.Services.GetRequiredService<ConnectedServiceOperationService>().SetEnabledAsync(
            fixture.OperationReference.Operation, false, fixture.Operation.ETag, default);
        using var refused = await client.PostAsJsonAsync("/api/datasources/first/acquisitions?scopeRef=/instance", new StartDataSourceAcquisitionRequest());
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.IsFalse(disabled.Value.Enabled);
        // Disabling acquisition never deletes an already acquired dataset or requires executing the origin to read it.
        Assert.AreEqual("alpha", await ReadDatasetAsync(client, one.Name));
        Assert.AreEqual(DataSourceAcquisitionState.Succeeded,
            (await factory.Services.GetRequiredService<DataSourceAcquisitionService>().GetAsync(ResourceNamespace.Default, one.Name, default)).Value.State);
        var bootstrap = await GetBootstrapContextAsync(factory);
        SelectConsoleContext(client, ResourceScopeRef.Workspace(bootstrap.WorkspaceId));
        using var foreign = await client.GetAsync($"/api/datasourceacquisitions/{one.Name}/content");
        Assert.AreEqual(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [TestMethod]
    public async Task RetainedContentCorruptionReturnsConflict()
    {
        const long offset = 2;
        const int maximumBytes = 4;
        var publications = new Mock<IStoragePublicationGateway>(MockBehavior.Loose);
        await using var root = Factory();
        await using var factory = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Replace(ServiceDescriptor.Singleton<IStoragePublicationGateway>(publications.Object))));
        var bootstrap = await GetBootstrapContextAsync(factory);
        var acquisition = await SeedRetainedAcquisitionAsync(factory.Services, bootstrap);
        var receipt = acquisition.Publication!;
        publications.Setup(port => port.ReadAsync(It.Is<StoragePublicationReference>(value =>
                value.Key == receipt.Key && value.Version == receipt.Version && value.Target.Storage == receipt.Target.Storage),
            offset, maximumBytes, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StorageException("storage_publication_integrity", "The JSON record differs from its retained evidence.", 409));
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);

        using var response = await client.GetAsync($"/api/datasourceacquisitions/{acquisition.Name}/content?offset={offset}&maximumBytes={maximumBytes}");

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("https://agentstration.dev/problems/storage_publication_integrity", problem.GetProperty("type").GetString());
    }

    [TestMethod]
    public async Task HistoricalContentVersionMismatchReturnsUnprocessableEntity()
    {
        await using var factory = Factory();
        var bootstrap = await GetBootstrapContextAsync(factory);
        var historical = await SeedRetainedAcquisitionAsync(factory.Services, bootstrap, "unavailable-version");
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);

        using var missing = await client.GetAsync($"/api/datasourceacquisitions/{historical.Name}/content");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, missing.StatusCode, await missing.Content.ReadAsStringAsync());
        Assert.AreEqual("application/problem+json", missing.Content.Headers.ContentType?.MediaType);
        var problem = await missing.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("https://agentstration.dev/problems/data_source_content_version_unavailable", problem.GetProperty("type").GetString());
    }

    private static async Task<DataSourceAcquisitionResource> SeedRetainedAcquisitionAsync(IServiceProvider services,
        RequestContext bootstrap, string? contentVersion = null)
    {
        var workspace = await services.GetRequiredService<IOperationalTopologyProvisioner>().GetInstanceOperationsWorkspaceAsync(default);
        var context = new RequestContext(bootstrap.PrincipalId, workspace.TenantId, workspace.Id);
        var workspaceScope = ResourceScopeRef.Workspace(workspace.Id);
        var scopes = services.GetRequiredService<IRequestContextScopeFactory>();
        using var scope = scopes.PushInstance(context);
        var resources = services.GetRequiredService<IResourceStore>();
        var storage = new StorageRevisionReference(new(Owner, ResourceNamespace.Default, StorageResourceKinds.Storage, "historical-storage"),
            Guid.NewGuid(), 1, "historical-storage-binding");
        var operation = new ConnectedServiceOperationRevisionReference(new(Owner, ResourceNamespace.Default,
            ConnectedServiceResourceKinds.ConnectedServiceOperation, "historical-operation"), Guid.NewGuid(), 1, "historical-operation-digest");
        var dataset = new DataSourceDatasetProperties(storage, new(Write: true), new(operation, Empty));
        var source = (await resources.PutExactAsync(Owner, new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            Metadata = new() { Name = "historical-source" },
            ScopeRef = Owner,
            Generation = 1,
            Definition = new() { DisplayName = "Historical source", Dataset = dataset }
        }, null, true, default)).Value;
        var partition = DataSourceDatasetCompositionService.Partition(source);
        var publication = new StoragePublicationReference(new(storage, new(Owner, source.Address), dataset.Rule with { Prefix = partition }),
            "historical-key", "accepted-version", 14, "historical-digest")
        { Records = new([new("record-1", 12, "record-digest")]) };
        var objectSchema = JsonSerializer.SerializeToElement(new { type = "object" });
        var historical = new DataSourceAcquisitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceAcquisition,
            Metadata = new() { Name = "historical-acquisition" },
            ScopeRef = workspaceScope,
            Generation = 2,
            DataSourceScopeRef = Owner,
            DataSourceUid = source.Uid,
            DataSourceName = source.Name,
            DataSourceNamespace = source.Namespace,
            DataSourceGeneration = source.Generation,
            Dataset = new(dataset, null!, null!, objectSchema, objectSchema, partition, null!) { DurablePublication = true },
            Publication = publication,
            Content = new(publication.Key, contentVersion ?? publication.Version, publication.Length, publication.Sha256, "historical-reference"),
            RecordContract = Agentstration.Schemas.DataContracts.Declared(objectSchema, "historical"),
            FlowRunId = "historical-flow",
            State = DataSourceAcquisitionState.Succeeded,
            CorrelationId = "historical",
            RequestHash = "accepted-request",
            CreatedBy = context.PrincipalId,
            TenantId = context.TenantId,
            WorkspaceId = context.WorkspaceId,
            LogicalScopeRef = Owner,
            CreatedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = DateTimeOffset.UnixEpoch,
            PublicationSealedAt = DateTimeOffset.UnixEpoch
        };
        using var workspaceContext = scopes.Push(context);
        return (await resources.PutExactAsync(workspaceScope, historical, null, true, default)).Value;
    }

    [TestMethod]
    public async Task EmptyInputIsValidAndConcurrentIdempotentStartsHaveOneDurableIdentity()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services, emptyInput: true);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var source = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(Source("empty", fixture, Empty), default);
        var service = factory.Services.GetRequiredService<DataSourceAcquisitionService>();
        var starts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => service.StartAsync(
            source.Value.Namespace, source.Value.Name, Owner, Empty, null, "same-request", default)));
        Assert.AreEqual(1, starts.Select(item => item.Value.Uid).Distinct().Count());
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var completed = await WaitAsync(client, starts[0].Value.Name);
        Assert.AreEqual(DataSourceAcquisitionState.Succeeded, completed.State, completed.ErrorMessage);
        using var content = await client.GetAsync($"/api/datasourceacquisitions/{completed.Name}/content");
        Assert.AreEqual(HttpStatusCode.OK, content.StatusCode, await content.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task PendingAcquisitionCancellationPersistsTheCancelledFlowAndAcquisition()
    {
        await using var factory = Factory();
        var services = factory.Services;
        var fixture = await PrepareAsync(services, discoverOperation: false);
        var scopes = services.GetRequiredService<IRequestContextScopeFactory>();
        using var scope = scopes.PushInstance(fixture.Context);
        var source = (await services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            Source("cancel", fixture, JsonSerializer.SerializeToElement(new { dataset = "cancelled" })), default)).Value;
        var acquisitions = services.GetRequiredService<DataSourceAcquisitionService>();
        var accepted = (await acquisitions.StartAsync(source.Namespace, source.Name, Owner, Empty, null, null, default)).Value;
        var workspace = accepted.ScopeRef!.Value;
        var flows = services.GetRequiredService<IFlowRepository>();
        var pending = (await flows.GetRunExactAsync(workspace, accepted.FlowRunId, default))!.Value;
        Assert.AreEqual(FlowRunStatus.Pending, pending.Status);

        await acquisitions.CancelAsync(accepted.Namespace, accepted.Name, default);

        var flow = (await flows.GetRunExactAsync(workspace, accepted.FlowRunId, default))!.Value;
        Assert.AreEqual(FlowRunStatus.Cancelled, flow.Status);
        using var workspaceContext = scopes.Push(fixture.Context);
        var stored = (await services.GetRequiredService<IResourceStore>().GetExactAsync<DataSourceAcquisitionResource>(
            new(workspace, accepted.Namespace, accepted.Kind, accepted.Name), default))!.Value;
        Assert.AreEqual(DataSourceAcquisitionState.Cancelled, stored.State);
        Assert.IsNotNull(stored.CompletedAt);
        Assert.IsNull(stored.Content);
        Assert.IsNull(stored.Publication);
    }

    [TestMethod]
    public async Task ActualHostRestartRecoversAcceptedAcquisitionAndPreservesExactDatasetContentAndIdentities()
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-dataset-restart-" + Guid.NewGuid().ToString("N"));
        Fixture fixture;
        DataSourceResource source;
        DataSourceAcquisitionResource accepted;
        var origin = new ExecutionOriginEvidence(new(InitiatorKind.Trigger, Guid.NewGuid()),
            new(InitiatorKind.Trigger, Guid.NewGuid()), [new(LogicalContextKind.Work, Guid.NewGuid())]);
        KnowledgeProjectionResource retainedProjection = null!;
        KnowledgeSnapshotResource retainedSnapshot = null!;
        KnowledgeSourceResource retainedKnowledge = null!;
        try
        {
            await using (var first = Factory().WithWebHostBuilder(builder => builder.UseEnvironment("Development").UseSetting("Agentstration:Authentication:Mode", "Development")
                .UseSetting("Data:Directory", directory).UseSetting("ConnectionStrings:Identity", "Data Source=" + Path.Combine(directory, "identity.db"))
                .UseSetting("Agentstration:Authentication:DataProtectionKeysPath", Path.Combine(directory, "keys"))
                .UseSetting("Data:ControlPlanePath", Path.Combine(directory, "control-plane.db"))
                .UseSetting("Data:WorkPlanePath", Path.Combine(directory, "work-plane.db")).UseSetting("Data:FlowPath", Path.Combine(directory, "flow-plane.db"))
                .UseSetting("Data:RuntimePath", Path.Combine(directory, "runtime-plane.db"))))
            {
                await using (var worker = await AwpTestWorker.StartAsync(first)) fixture = await PrepareAsync(first.Services);
                using var scope = first.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context with { VerifiedOrigin = origin });
                source = (await first.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(
                    Source("restart", fixture, JsonSerializer.SerializeToElement(new { dataset = "retained" })), default)).Value;
                accepted = (await first.Services.GetRequiredService<DataSourceAcquisitionService>().StartAsync(
                    source.Namespace, source.Name, Owner, Empty, null, "restart-request", default)).Value;
                Assert.AreEqual(DataSourceAcquisitionState.Pending, accepted.State);
            }
            await using (var second = Factory().WithWebHostBuilder(builder => builder.UseEnvironment("Development").UseSetting("Agentstration:Authentication:Mode", "Development")
                .UseSetting("Data:Directory", directory).UseSetting("ConnectionStrings:Identity", "Data Source=" + Path.Combine(directory, "identity.db"))
                .UseSetting("Agentstration:Authentication:DataProtectionKeysPath", Path.Combine(directory, "keys"))
                .UseSetting("Data:ControlPlanePath", Path.Combine(directory, "control-plane.db"))
                .UseSetting("Data:WorkPlanePath", Path.Combine(directory, "work-plane.db")).UseSetting("Data:FlowPath", Path.Combine(directory, "flow-plane.db"))
                .UseSetting("Data:RuntimePath", Path.Combine(directory, "runtime-plane.db"))).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                {
                    services.AddSingleton(provider => new SealedOutputInterruption(ActivatorUtilities.CreateInstance<KnowledgeOutputPublisher>(provider)));
                    services.Replace(ServiceDescriptor.Singleton<IKnowledgeOutputPublisher>(provider => provider.GetRequiredService<SealedOutputInterruption>()));
                })))
            {
                await using var worker = await AwpTestWorker.StartAsync(second);
                var scopes = second.Services.GetRequiredService<IRequestContextScopeFactory>();
                using (scopes.PushSystem()) await second.Services.GetRequiredService<DataSourceAcquisitionService>().RecoverPendingAsync(default);
                using var caller = scopes.PushInstance(fixture.Context with { VerifiedOrigin = origin });
                DataSourceAcquisitionResource completed = accepted;
                for (var count = 0; count < 300; count++)
                {
                    completed = (await second.Services.GetRequiredService<DataSourceAcquisitionService>().GetAsync(source.Namespace, accepted.Name, default)).Value;
                    if (completed.State == DataSourceAcquisitionState.Succeeded) break;
                    Assert.IsNull(completed.ErrorCode, completed.ErrorMessage);
                    await Task.Delay(20);
                }
                Assert.AreEqual(DataSourceAcquisitionState.Succeeded, completed.State);
                Assert.AreEqual(accepted.Uid, completed.Uid);
                Assert.AreEqual(accepted.FlowRunId, completed.FlowRunId);
                Assert.IsTrue(ExecutionOriginEvidence.SameInvocation(origin, completed.VerifiedOrigin));
                Assert.IsFalse(JsonSerializer.SerializeToElement(completed, JsonSerializerOptions.Web).TryGetProperty("verifiedOrigin", out _));
                var acquisitionFlow = (await second.Services.GetRequiredService<IFlowRepository>()
                    .GetRunExactAsync(completed.ScopeRef!.Value, completed.FlowRunId, default))!.Value;
                Assert.AreEqual(origin.Identity, acquisitionFlow.VerifiedOrigin?.Identity);
                Assert.AreEqual(origin.Occurrence, acquisitionFlow.VerifiedOrigin?.Occurrence);
                Assert.AreEqual(source.Uid, completed.DataSourceUid);
                Assert.AreEqual(fixture.Storage.StorageUid, completed.Dataset!.Definition.Storage!.StorageUid);
                Assert.AreEqual(fixture.Operation.Uid, completed.Dataset.Operation.Uid);
                retainedKnowledge = (await second.Services.GetRequiredService<KnowledgeSourceManagementService>().CreateAsync(new()
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = KnowledgeResourceKinds.KnowledgeSource,
                    Metadata = new() { Name = "restart-knowledge" },
                    ScopeRef = Owner,
                    Definition = new()
                    {
                        DisplayName = "Restart Knowledge",
                        Output = new(fixture.Storage, new(Write: true)),
                        DataSources = [new() { Name = "retained", DataSource = new(source.Name, Owner) }],
                        ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                        RetrievalFlow = new() { Name = "knowledge-retrieval-builtin", ScopeRef = Owner }
                    }
                }, default)).Value;
                var interrupted = await Assert.ThrowsAsync<KnowledgeProjectionException>(() => second.Services.GetRequiredService<KnowledgeProjectionService>().StartAsync(
                    new(retainedKnowledge.Name, ScopeRef: Owner), new() { IdempotencyKey = "restart-publication" }, default));
                Assert.AreEqual("knowledge_projection_publication_pending", interrupted.Code);
                Assert.IsNull(await second.Services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(new(retainedKnowledge.Name, ScopeRef: Owner), default));
                retainedProjection = (await second.Services.GetRequiredService<KnowledgeProjectionService>().StartAsync(
                    new(retainedKnowledge.Name, ScopeRef: Owner), new() { IdempotencyKey = "restart-publication" }, default)).Value;
                retainedSnapshot = (await second.Services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(
                    new(retainedKnowledge.Name, ScopeRef: Owner), default))!.Snapshot;
                Assert.IsTrue(JsonElement.DeepEquals(
                    JsonSerializer.SerializeToElement(second.Services.GetRequiredService<SealedOutputInterruption>().SealedContent![0].Content),
                    JsonSerializer.SerializeToElement(retainedSnapshot.Artifacts[0].Content)));
                // Inject an interrupted final activation/completion, then replace the actual host.
                using (scopes.Push(fixture.Context))
                {
                    var store = second.Services.GetRequiredService<IResourceStore>();
                    var persisted = (await store.GetExactAsync<KnowledgeProjectionResource>(new(retainedProjection.ScopeRef!.Value,
                        retainedProjection.Namespace, retainedProjection.Kind, retainedProjection.Name), default))!;
                    _ = await store.PutExactAsync(persisted.Value.ScopeRef!.Value, persisted.Value with
                    { Generation = persisted.Value.Generation + 1, State = KnowledgeProjectionState.Running }, persisted.ETag, false, default);
                    var observed = (await store.GetExactAsync<KnowledgeSnapshotObservedResource>(new(retainedProjection.ScopeRef.Value,
                        retainedKnowledge.Namespace, KnowledgeResourceKinds.KnowledgeSnapshotObservedState, "snapshot-state-" + retainedKnowledge.Uid.ToString("N")), default))!;
                    _ = await store.PutExactAsync(observed.Value.ScopeRef!.Value, observed.Value with
                    { Generation = observed.Value.Generation + 1, ActiveSnapshotName = null, ActiveSnapshotUid = null }, observed.ETag, false, default);
                }
                var content = await second.Services.GetRequiredService<DataSourceDatasetAcquisitionService>().ReadAsync(completed, 0, 65536, default);
                Assert.Contains("retained", Encoding.UTF8.GetString(Convert.FromBase64String(content.ContentBase64)));

            }
            // A second restart recovers publication, then retrieves without another origin execution.
            await using (var third = Factory().WithWebHostBuilder(builder => builder.UseEnvironment("Development").UseSetting("Agentstration:Authentication:Mode", "Development")
                .UseSetting("Data:Directory", directory).UseSetting("ConnectionStrings:Identity", "Data Source=" + Path.Combine(directory, "identity.db"))
                .UseSetting("Agentstration:Authentication:DataProtectionKeysPath", Path.Combine(directory, "keys"))
                .UseSetting("Data:ControlPlanePath", Path.Combine(directory, "control-plane.db"))
                .UseSetting("Data:WorkPlanePath", Path.Combine(directory, "work-plane.db")).UseSetting("Data:FlowPath", Path.Combine(directory, "flow-plane.db"))
                .UseSetting("Data:RuntimePath", Path.Combine(directory, "runtime-plane.db"))))
            {
                _ = await GetBootstrapContextAsync(third);
                var scopes = third.Services.GetRequiredService<IRequestContextScopeFactory>();
                await using var worker = await AwpTestWorker.StartAsync(third);
                using (scopes.PushSystem()) await third.Services.GetRequiredService<KnowledgeProjectionService>().RecoverPendingAsync(default);
                using var caller = scopes.PushInstance(fixture.Context);
                var projections = third.Services.GetRequiredService<KnowledgeProjectionService>();
                var recovered = await projections.GetAsync(retainedProjection.Name, retainedProjection.Namespace, default);
                // The hosted recovery worker can already own the projection gate,
                // so an explicit recovery pass may return before that worker finishes.
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    while (recovered.Value.State == KnowledgeProjectionState.Running)
                    {
                        await Task.Delay(20, timeout.Token);
                        recovered = await projections.GetAsync(retainedProjection.Name, retainedProjection.Namespace, timeout.Token);
                    }
                }
                Assert.AreEqual(KnowledgeProjectionState.Succeeded, recovered.Value.State, recovered.Value.ErrorMessage);
                Assert.AreEqual(retainedProjection.Uid, recovered.Value.Uid);
                Assert.IsTrue(ExecutionOriginEvidence.SameInvocation(origin, recovered.Value.VerifiedOrigin));
                Assert.IsFalse(JsonSerializer.SerializeToElement(recovered.Value, JsonSerializerOptions.Web).TryGetProperty("verifiedOrigin", out _));
                var projectionFlow = (await third.Services.GetRequiredService<IFlowRepository>()
                    .GetRunExactAsync(recovered.Value.ScopeRef!.Value, recovered.Value.ProjectionFlowRunId, default))!.Value;
                Assert.AreEqual(origin.Identity, projectionFlow.VerifiedOrigin?.Identity);
                Assert.AreEqual(origin.Occurrence, projectionFlow.VerifiedOrigin?.Occurrence);
                var active = (await third.Services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(new(retainedKnowledge.Name, ScopeRef: Owner), default))!.Snapshot;
                Assert.AreEqual(retainedSnapshot.Uid, active.Uid);
                Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(retainedSnapshot.Artifacts[0].Content),
                    JsonSerializer.SerializeToElement(active.Artifacts[0].Content)));
                var retrieved = await third.Services.GetRequiredService<KnowledgeRetrievalService>().SearchAsync(new(retainedKnowledge.Name, ScopeRef: Owner), new() { Query = "retained" }, default);
                Assert.IsNotEmpty(retrieved.Items);
                var acquisitions = third.Services.GetRequiredService<DataSourceAcquisitionService>();
                var history = await acquisitions.ListAsync(source.Namespace, source.Name, Owner, default);
                Assert.HasCount(1, history);
                Assert.AreEqual(accepted.Uid, history[0].Uid);
                var content = await third.Services.GetRequiredService<DataSourceDatasetAcquisitionService>().ReadAsync(history[0], 0, 65536, default);
                Assert.Contains("retained", Encoding.UTF8.GetString(Convert.FromBase64String(content.ContentBase64)));
                // Recover missing catalog metadata from the exact current-format publication evidence.
                var resourceStore = third.Services.GetRequiredService<IResourceStore>();
                var snapshotBefore = JsonSerializer.Serialize(active);
                var contentBefore = history[0].Content;
                var acquisitionArtifactId = history[0].Manifest!.Artifacts.Single().ArtifactId;
                using (scopes.Push(fixture.Context))
                {
                    var acquisitionRecord = (await resourceStore.GetExactAsync<DataSourceAcquisitionResource>(new(history[0].ScopeRef!.Value,
                        history[0].Namespace, history[0].Kind, history[0].Name), default))!;
                    _ = await resourceStore.PutExactAsync(acquisitionRecord.Value.ScopeRef!.Value, acquisitionRecord.Value with
                    { Generation = acquisitionRecord.Value.Generation + 1, Manifest = null }, acquisitionRecord.ETag, false, default);
                    foreach (var id in new[] { acquisitionArtifactId, active.Artifacts[0].ArtifactId })
                        await resourceStore.DeleteExactAsync(new(history[0].ScopeRef!.Value, ResourceNamespace.Default,
                            ArtifactResourceKinds.FlowRunArtifact, id), null, default);
                }
                await third.Services.GetRequiredService<StoredArtifactReconciliationService>().ReconcileAsync(default);
                await third.Services.GetRequiredService<StoredArtifactReconciliationService>().ReconcileAsync(default);
                var reconciled = await acquisitions.ListAsync(source.Namespace, source.Name, Owner, default);
                Assert.HasCount(1, reconciled);
                Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(contentBefore),
                    JsonSerializer.SerializeToElement(reconciled[0].Content)));
                Assert.AreEqual(acquisitionArtifactId, reconciled[0].Manifest!.Artifacts.Single().ArtifactId);
                Assert.AreEqual(history[0].CompletedAt, reconciled[0].CompletedAt);
                var after = (await third.Services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(
                    new(retainedKnowledge.Name, ScopeRef: Owner), default))!.Snapshot;
                Assert.AreEqual(snapshotBefore, JsonSerializer.Serialize(after));
                using (scopes.Push(fixture.Context))
                {
                    var catalog = await third.Services.GetRequiredService<ArtifactManagementService>().ListFlowRunArtifactsAsync(default);
                    Assert.AreEqual(1, catalog.Count(item => item.Value.ArtifactId.ToString() == acquisitionArtifactId));
                    Assert.AreEqual(1, catalog.Count(item => item.Value.ArtifactId.ToString() == active.Artifacts[0].ArtifactId));
                    var rebuilt = catalog.Single(item => item.Value.ArtifactId.ToString() == active.Artifacts[0].ArtifactId).Value;
                    Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(active.Artifacts[0].RecordContract),
                        JsonSerializer.SerializeToElement(rebuilt.Receipt.Materialization!.RecordContract)));
                    Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(active.Artifacts[0].DataContract),
                        JsonSerializer.SerializeToElement(rebuilt.Receipt.DataContract)));
                    Assert.AreEqual(active.Artifacts[0].Provenance["publication"], rebuilt.Receipt.Provenance["publication"]);
                }

            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
