using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Flows;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools.Contracts;
using Agentstration.Tools.Mcp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task AcquisitionQueriesAndToolsDistinguishLatestAndExactStorePublications()
    {
        StructuredStorageFixture.RequirePostgreSql();
        await using var factory = Factory().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" }))
            .ConfigureServices(UsePagedStoreQueries));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient(); SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
        var logical = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""{"type":"object","properties":{"dataset":{"type":"string"}}}"""));
        var design = await storage.AdoptAsync(factory.Services, Owner, "queryable-dataset", logical, ["dataset"], pinProfileModel: true);
        var desired = Source("queryable-dataset", fixture, JsonSerializer.SerializeToElement(new { dataset = "alpha" }));
        desired = desired with
        {
            Definition = desired.Definition with
            {
                Dataset = desired.Definition.Dataset! with
                {
                    Storage = null,
                    Structured = design,
                    Lifecycle = new() { KeepHistory = true, HistoryRetention = TimeSpan.FromDays(1) }
                }
            }
        };
        var management = factory.Services.GetRequiredService<DataSourceManagementService>();
        var source = await management.CreateAsync(desired, default);
        var a = await AcquireAsync(client, source.Value.Name);
        var prefix = $"/api/datasourceacquisitions/{a.Name}/documents";
        var description = (await client.GetFromJsonAsync<DataSourceDocumentDescription>(prefix + "/capabilities"))!;
        Assert.AreEqual(a.Uid, description.AcquisitionUid);
        Assert.AreEqual(a.Publication!.Store!.PublicationId, description.PublicationId);
        var profile = description.Selection.Contract.Profile;
        using var queried = await client.PostAsJsonAsync(prefix + "/query", new DataSourceDocumentQueryRequest { Profile = profile, Query = Empty });
        Assert.AreEqual(HttpStatusCode.OK, queried.StatusCode, await queried.Content.ReadAsStringAsync());
        var result = (await queried.Content.ReadFromJsonAsync<DataSourceDocumentQueryResult>())!;
        Assert.AreEqual("alpha", result.Page.Documents.Single().Value.GetProperty("dataset").GetString());
        Assert.AreEqual(a.Name, result.AcquisitionId);

        async Task<ResourceReference> Publish(string mode)
        {
            using var response = await client.PostAsJsonAsync(prefix + "/tools", new PublishDataSourceDocumentToolRequest("1.0.0", profile, mode));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<ResourceReference>())!;
        }
        var dynamicTool = await Publish(DataSourceDocumentSelectionModes.Latest);
        var fixedTool = await Publish(DataSourceDocumentSelectionModes.Exact);
        // The production fixture stores one envelope document. Simulate a paginated peer to exercise
        // acquisition selection independently from the provider's one-document pagination behavior.
        var paged = (PagedAcquisitionGateway)factory.Services.GetRequiredService<IStorePublicationQuery>();
        paged.PaginateNext = true;
        var access = factory.Services.GetRequiredService<DataSourceDocumentAccessService>();
        var dynamicSelection = description.Selection with { Mode = DataSourceDocumentSelectionModes.Latest, AcquisitionId = null, AcquisitionUid = null };
        var firstPage = await access.QueryAsync(dynamicSelection, new() { Profile = profile, Query = Empty, PageSize = 1 }, default);
        Assert.IsNotNull(firstPage.NextCursor);
        Assert.IsNull(firstPage.Page.Cursor, "The peer cursor must not escape the application envelope.");
        var leased = (await factory.Services.GetRequiredService<DataSourceAcquisitionService>().GetAsync(a.Namespace, a.Name, default)).Value;
        Assert.IsTrue(leased.ProjectionLeases.Values.Any(expiry => expiry == firstPage.CursorExpiresAt));
        var invalidCursor = await Assert.ThrowsAsync<DataSourceValidationException>(() => access.QueryAsync(dynamicSelection,
            new() { Profile = profile, Cursor = "tampered" }, default));
        Assert.AreEqual("data_source_document_cursor_invalid", invalidCursor.Code);
        var changedQuery = await Assert.ThrowsAsync<DataSourceValidationException>(() => access.QueryAsync(dynamicSelection,
            new() { Profile = profile, Cursor = firstPage.NextCursor, Query = Empty }, default));
        Assert.AreEqual("data_source_document_cursor_parameters", changedQuery.Code);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context with
        { Restriction = new(Guid.NewGuid(), fixture.Context.WorkspaceId, new HashSet<string> { AuthorizationPermissions.RunsRead }) }))
        {
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => access.QueryAsync(dynamicSelection,
                new() { Profile = profile, Cursor = firstPage.NextCursor }, default));
        }
        var changed = await management.PutAsync(source.Value.Namespace, source.Value.Name, Owner,
            source.Value.Definition with
            {
                Dataset = source.Value.Definition.Dataset! with
                { Acquisition = source.Value.Definition.Dataset.Acquisition with { Parameters = JsonSerializer.SerializeToElement(new { dataset = "beta" }) } }
            }, source.ETag, default);
        var b = await AcquireAsync(client, source.Value.Name);
        Assert.AreNotEqual(a.Uid, b.Uid);
        var destination = design.Destination.Address;
        var store = await factory.Services.GetRequiredService<StoreService>().GetAsync(destination.ScopeRef,
            destination.Namespace, destination.Name, default);
        var producer = store.Value.Producers.Single();
        Assert.AreEqual(source.Value.Uid, producer.Configuration.Producer.Uid);
        Assert.AreEqual(changed.Value.Generation, producer.Configuration.Producer.Generation);
        Assert.AreEqual(b.Uid, producer.Publication?.ExecutionUid);
        await VerifyBoundStoreQueryAsync(factory.Services, store.Value, destination, Empty, "beta");
        var secondPage = await access.QueryAsync(dynamicSelection, new() { Profile = profile, Cursor = firstPage.NextCursor }, default);
        Assert.AreEqual(a.Uid, secondPage.AcquisitionUid, "Continuation must remain on A after B becomes latest.");
        Assert.AreEqual("alpha", secondPage.Page.Documents.Single().Value.GetProperty("dataset").GetString());
        Assert.IsNull(secondPage.NextCursor);
        var released = (await factory.Services.GetRequiredService<DataSourceAcquisitionService>().GetAsync(a.Namespace, a.Name, default)).Value;
        Assert.HasCount(0, released.ProjectionLeases);
        var replayed = await Assert.ThrowsAsync<DataSourceValidationException>(() => access.QueryAsync(dynamicSelection,
            new() { Profile = profile, Cursor = firstPage.NextCursor }, default));
        Assert.AreEqual("data_source_document_cursor_expired", replayed.Code);
        async Task<DataSourceDocumentQueryResult> Run(ResourceReference tool, object request)
        {
            using var response = await client.PostAsJsonAsync($"/api/tools/{tool.Name}/run?scopeRef=/instance",
                new RunToolRequest(JsonSerializer.SerializeToElement(new { request }), ToolRunMode.Execute));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var run = (await response.Content.ReadFromJsonAsync<RunToolResponse>())!;
            Assert.AreEqual("completed", run.Status, JsonSerializer.Serialize(run));
            return run.Output!.Value.Deserialize<DataSourceDocumentQueryResult>(JsonSerializerOptions.Web)!;
        }
        var latest = await Run(dynamicTool, new { query = Empty });
        Assert.AreEqual(b.Uid, latest.AcquisitionUid);
        Assert.AreEqual("beta", latest.Page.Documents.Single().Value.GetProperty("dataset").GetString());
        var filteredLegacy = await Run(dynamicTool, new { query = new Dictionary<string, string> { ["$filter"] = "dataset eq 'beta'" } });
        Assert.HasCount(1, filteredLegacy.Page.Documents, "Existing direct Tools must retain nonempty query arguments.");
        var exact = await Run(fixedTool, new { query = Empty });
        Assert.AreEqual(a.Uid, exact.AcquisitionUid);
        Assert.AreEqual("alpha", exact.Page.Documents.Single().Value.GetProperty("dataset").GetString());
        var specified = await Run(dynamicTool, new { query = Empty, acquisitionId = a.Name });
        Assert.AreEqual(a.Uid, specified.AcquisitionUid);
        using var overrideFixed = await client.PostAsJsonAsync($"/api/tools/{fixedTool.Name}/run?scopeRef=/instance",
            new RunToolRequest(JsonSerializer.SerializeToElement(new { request = new { query = Empty, acquisitionId = b.Name } }), ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, overrideFixed.StatusCode);
        using var physicalOverride = await client.PostAsJsonAsync(prefix + "/query", new
        { profile, query = Empty, target = storage.Reference });
        Assert.AreEqual(HttpStatusCode.BadRequest, physicalOverride.StatusCode);
        using var wrongProfile = await client.PostAsJsonAsync(prefix + "/query", new DataSourceDocumentQueryRequest
        { Profile = profile with { Version = "unavailable" }, Query = Empty });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, wrongProfile.StatusCode);
        SelectConsoleContext(client, ResourceScopeRef.Workspace((await GetBootstrapContextAsync(factory)).WorkspaceId));
        using var foreign = await client.GetAsync(prefix + "/capabilities");
        Assert.AreEqual(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.IsNotNull(changed);
    }
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedRegistrationAfterPostgreSqlSealCannotReplaceTheBoundStorePublication(bool previousSuccess)
    {
        StructuredStorageFixture.RequirePostgreSql();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" }))
            .ConfigureServices(UsePagedStoreQueries));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var fixture = await PrepareAsync(services);
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, true, legacyCollections: false);
        var logical = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""{"type":"object","properties":{"dataset":{"type":"string"}}}"""));
        var design = await storage.AdoptAsync(services, Owner, "registered-dataset", logical, ["dataset"], pinProfileModel: true);
        var mappings = services.GetRequiredService<DataMaterializationService>();
        var draft = new DataMaterializationPreviewRequest(new(logical, new("", [new("dataset")])), Owner, design.Destination.Address.Namespace);
        var preview = await mappings.PreviewAsync(draft, default);
        Assert.IsNotNull(preview.Fingerprint);
        var mapping = await mappings.PublishAsync(new("registered-dataset-mapping", "Registered dataset mapping", "1.0.0", draft, preview.Fingerprint), default);
        design = new(design.Destination, design.EntitySetUid) { Materialization = mapping };
        var desired = Source("registered-dataset", fixture, JsonSerializer.SerializeToElement(new { dataset = "alpha" }));
        var source = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
        {
            Definition = desired.Definition with
            { Dataset = desired.Definition.Dataset! with { Storage = null, Structured = design } }
        }, default);
        var address = design.Destination.Address;
        var stores = services.GetRequiredService<StoreService>();
        var acquisitions = services.GetRequiredService<DataSourceAcquisitionService>();
        StoreProducerPublication? previous = null;
        if (previousSuccess)
        {
            var store = await stores.GetAsync(Owner, address.Namespace, address.Name, default);
            var binding = Guid.NewGuid();
            var producer = new StoreProducerReference(new(Owner, source.Value.Namespace, source.Value.Kind, source.Value.Name),
                source.Value.Uid, source.Value.Generation);
            await services.GetRequiredService<StoreProducerRegistry>().ConfigureAsync(address, binding,
                new(producer, new(), new(TimeSpan.FromHours(1), true), mapping), store.ETag, default);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var status = await services.GetRequiredService<StoreProducerRefreshService>().RefreshAsync(address, binding, timeout.Token);
            Assert.AreEqual(StoreProducerFreshness.Fresh, status.State, status.Binding.Failure);
            previous = status.Binding.Publication;
            Assert.IsNotNull(previous);
            var succeeded = (await acquisitions.ListAsync(source.Value.Namespace, source.Value.Name, Owner, default)).Single();
            Assert.AreEqual(succeeded.Uid, previous.ExecutionUid);
            Assert.AreEqual(succeeded.CreatedAt, previous.AcquiredAt);
            Assert.AreEqual(succeeded.PublicationSealedAt, previous.PublishedAt);
        }
        var gateway = (PagedAcquisitionGateway)services.GetRequiredService<IStorePublicationQuery>();
        gateway.RefuseRegistration = true;
        var accepted = await acquisitions.StartAsync(source.Value.Namespace, source.Value.Name, Owner, Empty, null, null, default);
        var failed = await WaitAsync(client, accepted.Value.Name, DataSourceAcquisitionState.Failed);
        Assert.AreEqual("registration-failed", failed.ErrorCode);
        Assert.IsNotNull(failed.PublicationSealedAt);
        Assert.IsNull(failed.Manifest);
        var after = await stores.GetAsync(Owner, address.Namespace, address.Name, default);
        var current = after.Value.Producers.Single().Publication;
        Assert.AreEqual(previous?.ExecutionUid, current?.ExecutionUid);
        Assert.AreEqual(previous?.Reference, current?.Reference);
        Assert.AreEqual(previous?.AcquiredAt, current?.AcquiredAt);
        if (previousSuccess) await VerifyBoundStoreQueryAsync(services, after.Value, address, Empty, "alpha");
        else
        {
            var unavailable = await Assert.ThrowsExactlyAsync<ToolResolutionException>(() =>
                VerifyBoundStoreQueryAsync(services, after.Value, address, Empty, "alpha"));
            Assert.AreEqual("store_tool_publication_unavailable", unavailable.Code);
        }

        gateway.RefuseRegistration = false;
        var resumed = await acquisitions.RetryAsync(failed.Namespace, failed.Name, null, default);
        Assert.AreEqual(failed.Uid, resumed.Value.Uid);
        var published = await WaitAsync(client, failed.Name);
        var head = (await stores.GetAsync(Owner, address.Namespace, address.Name, default)).Value.Producers.Single().Publication;
        Assert.AreEqual(published.Uid, head?.ExecutionUid);
        Assert.AreEqual(failed.CreatedAt, head?.AcquiredAt);
        Assert.AreEqual(failed.PublicationSealedAt, head?.PublishedAt);
    }

    [TestMethod]
    public async Task RefreshingProjectionPublishesExactPostgreSqlReceiptForBoundStoreQuery()
    {
        StructuredStorageFixture.RequirePostgreSql();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" }))
            .ConfigureServices(services => services.AddHostedService<KnowledgeProjectionWorker>()));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var fixture = await PrepareAsync(services);
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, true, legacyCollections: false);
        var logical = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""
            {"type":"array","items":{"type":"object","properties":{"dataset":{"type":"string"}}}}
            """));
        var design = await storage.AdoptAsync(services, Owner, "projection-dataset", logical, ["dataset"], pinProfileModel: true);
        var address = design.Destination.Address;
        var mappings = services.GetRequiredService<DataMaterializationService>();
        var draft = new DataMaterializationPreviewRequest(new(logical, new("", [new("dataset")])), Owner, address.Namespace);
        var preview = await mappings.PreviewAsync(draft, default);
        Assert.IsNotNull(preview.Fingerprint);
        var mapping = await mappings.PublishAsync(new("projection-mapping", "Projection mapping", "1.0.0", draft, preview.Fingerprint), default);
        var source = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            Source("projection-input", fixture, JsonSerializer.SerializeToElement(new { dataset = "projected" })), default);
        var acquired = await AcquireAsync(client, source.Value.Name);
        var transform = await PublishAsync(services, "projection-with-parameters", KnowledgeFlowContracts.Projection,
            JsonSerializer.SerializeToElement(new
            {
                artifacts = new[]
                {
                    new
                    {
                        artifactId = "filtered-result", kind = "inline", disposition = "publishable", mediaType = "application/json",
                        contentBase64 = "${input.parameters.filteredResult}"
                    }
                }
            }));
        var parameters = JsonSerializer.SerializeToElement(new
        {
            region = "north",
            filteredResult = Convert.ToBase64String("""[{"dataset":"selected"}]"""u8)
        });
        var projection = await services.GetRequiredService<ProjectionManagementService>().CreateAsync(new("queryable-projection", new()
        {
            DisplayName = "Queryable projection",
            ProjectionParameters = parameters,
            StructuredOutput = new(design.Destination, design.EntitySetUid) { Materialization = mapping },
            ProjectionFlow = new() { Name = transform.Flow.Name, ScopeRef = Owner },
            DataSources = [new() { Name = "input", DataSource = new(source.Value.Name, Owner) }]
        }, Owner), default);
        var exact = ProjectionManagementService.Reference(projection.Value);
        var stores = services.GetRequiredService<StoreService>();
        var store = await stores.GetAsync(Owner, address.Namespace, address.Name, default);
        var binding = Guid.NewGuid();
        await services.GetRequiredService<StoreProducerRegistry>().ConfigureAsync(address, binding,
            new(new(exact.Address, exact.Uid, exact.Generation), new(design.EntitySetUid), new(TimeSpan.FromHours(1), true), mapping),
            store.ETag, default);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var result = await services.GetRequiredService<StoreProducerRefreshService>().RefreshAsync(address, binding, deadline.Token);
        using (services.GetRequiredService<IRequestContextScopeFactory>().Push(fixture.Context))
        {
            var resources = services.GetRequiredService<IResourceStore>();
            var scope = ResourceScopeRef.Workspace(fixture.Context.WorkspaceId);
            var runs = await resources.ListExactAsync<KnowledgeProjectionResource>(scope,
                KnowledgeResourceKinds.KnowledgeProjection, 0, 10, default);
            var run = runs.Single(item => item.Value.Projection == exact).Value;
            Assert.AreEqual(KnowledgeProjectionState.Succeeded, run.State, $"{run.ErrorCode} {run.ErrorMessage}");
            Assert.IsTrue(JsonElement.DeepEquals(projection.Value.Definition.ProjectionParameters, run.Parameters));
            Assert.IsFalse(run.ProducerPublicationPending);
            Assert.AreEqual(StoreProducerFreshness.Fresh, result.State, result.Binding.Failure);
            Assert.IsNotNull(result.Binding.Publication);
            Assert.AreEqual(run.Uid, result.Binding.Publication.ExecutionUid);
            Assert.AreEqual(acquired.CompletedAt, result.Binding.Publication.AcquiredAt);
            var snapshot = await resources.GetExactAsync<KnowledgeSnapshotResource>(
                new(scope, run.Namespace, KnowledgeResourceKinds.KnowledgeSnapshot, run.SnapshotName!), default);
            var receipt = snapshot!.Value.Artifacts.Single().Content!.Store!;
            Assert.AreEqual(receipt.PublicationId, result.Binding.Publication.Reference);
            Assert.AreEqual(receipt.PublicationDigest, result.Binding.Publication.Digest);
        }
        var current = await stores.GetAsync(Owner, address.Namespace, address.Name, default);
        await VerifyBoundStoreQueryAsync(services, current.Value, address, Empty, "selected");
    }

    [TestMethod]
    public async Task DynamicAcquisitionToolsRejectChangedParentVersionsEvenWhenDefinitionsAreIdentical()
    {
        StructuredStorageFixture.RequirePostgreSql();
        await using var factory = Factory().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient(); SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
        var schema = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""{"type":"object","properties":{"dataset":{"type":"string"}}}"""));
        var designRequest = new StructuredModelPreviewRequest(schema, new("", [new("dataset")]), "Record", "Records");
        var authoring = factory.Services.GetRequiredService<IStructuredModelAuthoring>();
        var model = await authoring.PreviewAsync(designRequest, default);
        var parent = await authoring.CreateSchemaAsync(new("query-contract", "Query contract", ResourceNamespace.Default,
            designRequest, model.Fingerprint, Owner), default);
        var schemas = factory.Services.GetRequiredService<SchemaManagementService>();
        var versionA = await schemas.PublishAsync(Owner, ResourceNamespace.Default, parent.Value.Name, "A", default);
        var versionB = await schemas.PublishAsync(Owner, ResourceNamespace.Default, parent.Value.Name, "B", default);
        Assert.AreEqual(versionA.Value.DefinitionHash, versionB.Value.DefinitionHash);
        SchemaBinding Binding(string version) => new() { Reference = new() { Name = parent.Value.Name, ScopeRef = Owner, Version = version } };
        var designA = await storage.AdoptAsync(factory.Services, Owner, "query-space-a", schema, ["dataset"], sharedModel: Binding("A"));
        var designB = await storage.AdoptAsync(factory.Services, Owner, "query-space-b", schema, ["dataset"], sharedModel: Binding("B"));
        var management = factory.Services.GetRequiredService<DataSourceManagementService>();
        var desired = Source("versioned-query", fixture, JsonSerializer.SerializeToElement(new { dataset = "original" }));
        desired = desired with
        {
            Definition = desired.Definition with
            {
                Dataset = desired.Definition.Dataset! with
                {
                    Storage = null,
                    Structured = designA,
                    Lifecycle = new() { KeepHistory = true, HistoryRetention = TimeSpan.FromDays(1) }
                }
            }
        };
        var source = await management.CreateAsync(desired, default);
        var a = await AcquireAsync(client, source.Value.Name);
        var access = factory.Services.GetRequiredService<DataSourceDocumentAccessService>();
        var exact = (await access.DescribeAsync(ResourceNamespace.Default, a.Name, default)).Selection;
        var latest = exact with { Mode = DataSourceDocumentSelectionModes.Latest, AcquisitionId = null, AcquisitionUid = null };
        Assert.AreEqual("A", exact.Contract.SchemaReference!.Version);
        var changed = await management.PutAsync(source.Value.Namespace, source.Value.Name, Owner, source.Value.Definition with
        { Dataset = source.Value.Definition.Dataset! with { Structured = designB } }, source.ETag, default);
        var b = await AcquireAsync(client, source.Value.Name);
        var bDescription = await access.DescribeAsync(ResourceNamespace.Default, b.Name, default);
        Assert.AreEqual("B", bDescription.Selection.Contract.SchemaReference!.Version);
        Assert.AreEqual(exact.Contract.Profile, bDescription.Selection.Contract.Profile);
        var rejected = await Assert.ThrowsAsync<DataSourceValidationException>(() => access.QueryAsync(latest,
            new() { Profile = exact.Contract.Profile, Query = Empty }, default));
        Assert.AreEqual("data_source_document_contract_mismatch", rejected.Code, "Latest must fail instead of falling back to compatible acquisition A.");
        var retained = await access.QueryAsync(exact, new() { Profile = exact.Contract.Profile, Query = Empty }, default);
        Assert.AreEqual(a.Uid, retained.AcquisitionUid);
        var selected = await access.QueryAsync(latest, new() { Profile = exact.Contract.Profile, Query = Empty, AcquisitionId = a.Name }, default);
        Assert.AreEqual(a.Uid, selected.AcquisitionUid);
        var replaced = await Assert.ThrowsAsync<DataSourceValidationException>(() => access.QueryAsync(exact with { SourceUid = Guid.NewGuid() },
            new() { Profile = exact.Contract.Profile, Query = Empty }, default));
        Assert.AreEqual("data_source_document_source_unavailable", replaced.Code);
        _ = await management.PutAsync(changed.Value.Namespace, changed.Value.Name, Owner, changed.Value.Definition with { Enabled = false }, changed.ETag, default);
        var disabled = await Assert.ThrowsAsync<DataSourceValidationException>(() => access.QueryAsync(exact,
            new() { Profile = exact.Contract.Profile, Query = Empty }, default));
        Assert.AreEqual("data_source_document_source_unavailable", disabled.Code);
    }

    private static async Task VerifyBoundStoreQueryAsync(IServiceProvider services, StoreResource store,
        ScopedResourceAddress address, JsonElement query, string expectedDataset)
    {
        var scope = address.ScopeRef;
        var operation = new StoreOperationRequirement("query", "asc.documents/1", "1.0.0");
        var profile = store.Definition.ProfileVersion!;
        var policy = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);
        var unit = new KnowledgeUnitBinding(Guid.NewGuid(), [operation], ExistingStore: new(address, store.Uid), StorePolicy: policy);
        var binding = new KnowledgeBindingResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Binding,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "inventory-tool-binding" },
            Definition = new(null!, policy, [unit])
        };
        var contract = await services.GetRequiredService<IKnowledgeUnitOperationTools>().DescribeAsync(binding, unit, operation, default);
        Assert.IsNotNull(contract);
        var source = contract.Source;
        var exposure = new RuntimeBoundToolExposure(StoreResourceKinds.Store, scope, "run", "invocation", "agent", binding.Uid,
            "inventory_query", operation.Operation, operation.Profile, operation.ProfileVersion, contract.MappingDigest,
            new(profile.Address, profile.Uid, profile.Digest),
            new Dictionary<string, RuntimeBoundResourceReference> { ["target"] = new(address, store.Uid) });
        var call = new ToolExecutionContext
        {
            ScopeRef = scope,
            RunId = exposure.RunId,
            InvocationId = exposure.InvocationId,
            BoundInvocationId = exposure.InvocationId,
            BoundParticipantId = exposure.ParticipantId,
            BoundExposure = exposure,
            ToolId = source.Address.Name,
            ToolName = exposure.Alias,
            ToolCallId = "call",
            ToolScopeRef = source.Address.ScopeRef,
            ToolNamespace = source.Address.Namespace,
            ToolUid = source.Uid,
            ToolGeneration = source.Generation,
            ToolProviderId = source.Provider.Name,
            ToolProviderScopeRef = source.Provider.ScopeRef,
            ToolProviderNamespace = source.Provider.Namespace,
            ToolProviderUid = source.ProviderUid,
            ToolProviderGeneration = source.ProviderGeneration,
            ExternalToolId = source.ExternalId,
            Arguments = JsonSerializer.SerializeToElement(new { query, limit = 1 })
        };
        var deadline = services.GetRequiredService<TimeProvider>().GetUtcNow().AddSeconds(30);
        var result = await services.GetRequiredService<IRuntimeBoundToolInvoker>().InvokeAsync(call, deadline, default);
        Assert.AreEqual(expectedDataset, result.GetProperty("documents").EnumerateArray().Single().GetProperty("dataset").GetString());
        Assert.IsFalse(contract.CallerSchema.GetProperty("properties").TryGetProperty("storeUid", out _));
    }

    private static void UsePagedStoreQueries(IServiceCollection services)
    {
        var implementation = services.Single(service => service.ServiceType == typeof(IStorePublicationQuery)).ImplementationType!;
        services.Replace(ServiceDescriptor.Singleton<IStorePublicationQuery>(provider =>
            new PagedAcquisitionGateway((IStorePublicationQuery)ActivatorUtilities.CreateInstance(provider, implementation))));
    }

    private sealed class PagedAcquisitionGateway(IStorePublicationQuery inner) : IStorePublicationQuery
    {
        private int queries;
        public int Queries => Volatile.Read(ref queries);
        public bool PreserveCursors { get; set; }
        public bool PaginateNext { get; set; }
        public bool RefuseRegistration { get; set; }
        public Task<StorageDocumentDescription> DescribeModelAsync(StoreReference reference, Guid entitySetUid,
            StorageResolutionContext consumer, CancellationToken ct) => inner.DescribeModelAsync(reference, entitySetUid, consumer, ct);

        public Task<StorageQueryProfilePin> ValidateQueryAsync(StoreReference reference, Guid entitySetUid,
            JsonElement query, StorageQueryProfilePin? requestedProfile, CancellationToken ct) =>
            inner.ValidateQueryAsync(reference, entitySetUid, query, requestedProfile, ct);

        public Task<JsonElement> DescribeRecordSchemaAsync(StoreReference reference, Guid entitySetUid, CancellationToken ct) =>
            RefuseRegistration ? throw new StoreException("registration-failed", "Registration refused.")
                : inner.DescribeRecordSchemaAsync(reference, entitySetUid, ct);

        public Task<StorageDocumentDescription> DescribeRetainedModelAsync(StoreMaterializationReference publication,
            StorageResolutionContext consumer, CancellationToken ct) => inner.DescribeRetainedModelAsync(publication, consumer, ct);

        public Task<StorageDocumentDescription> DescribeAsync(StoreMaterializationReference publication,
            StorageResolutionContext consumer, CancellationToken ct, Guid? readModelRevisionUid = null) =>
            inner.DescribeAsync(publication, consumer, ct, readModelRevisionUid);

        public async Task<StorageDocumentPage> QueryAsync(StoreMaterializationReference publication,
            StorageResolutionContext consumer, StorageDocumentQuery request, CancellationToken ct, Guid? readModelRevisionUid = null)
        {
            Interlocked.Increment(ref queries);
            var page = await inner.QueryAsync(publication, consumer, PreserveCursors ? request : request with { Cursor = null }, ct, readModelRevisionUid);
            if (!PaginateNext) return page;
            PaginateNext = false;
            return page with { Cursor = "fixture-peer-page-2" };
        }
    }
}
