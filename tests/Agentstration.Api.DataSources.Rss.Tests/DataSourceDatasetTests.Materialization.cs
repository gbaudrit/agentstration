using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task PublishedMaterializationIsExplicitAndImmutable()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var fixture = await PrepareAsync(services, declareAcquisitionOutput: false);
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var draft = new DataMaterializationPreviewRequest(new(StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""
            {"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"title":{"type":"string"}}}}}}
            """))), Owner, ResourceNamespace.Default);
        const string endpoint = "/api/data-materializations";
        using var response = await client.PostAsJsonAsync(endpoint + "/preview", draft);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var preview = await response.Content.ReadFromJsonAsync<DataMaterializationPreview>();
        Assert.IsNotNull(preview?.Fingerprint);
        Assert.AreEqual("/items", preview.Selection?.SourcePointer);
        using var unpublished = await client.GetAsync(endpoint + "/feed?scopeRef=%2Finstance");
        Assert.AreEqual(HttpStatusCode.NotFound, unpublished.StatusCode);

        var publish = new PublishDataMaterializationRequest("feed", "Feed", "1.0.0", draft, preview.Fingerprint);
        using var stale = await client.PostAsJsonAsync(endpoint + "/publish", publish with { ExpectedFingerprint = "stale" });
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode, await stale.Content.ReadAsStringAsync());
        using var first = await client.PostAsJsonAsync(endpoint + "/publish", publish);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var reference = await first.Content.ReadFromJsonAsync<DataMaterializationReference>();
        Assert.IsNotNull(reference);
        using var replay = await client.PostAsJsonAsync(endpoint + "/publish", publish);
        Assert.AreEqual(reference, await replay.Content.ReadFromJsonAsync<DataMaterializationReference>());
        using var saved = await client.GetAsync(endpoint + "/feed?scopeRef=%2Finstance");
        var snapshot = await saved.Content.ReadFromJsonAsync<DataMaterializationResource>();
        Assert.HasCount(1, snapshot!.Versions);
        Assert.IsNotNull(saved.Headers.ETag);
    }

    [TestMethod]
    public async Task BootstrapMaterializationAndStoreCanBePlannedAndReappliedBeforeRssAcquisition()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES")))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_ASC_POSTGRES for the disposable PostgreSQL provider.");
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var fixture = await PrepareAsync(services, declareAcquisitionOutput: false,
            operationResult: JsonSerializer.SerializeToElement(new { mediaType = "application/rss+xml", content = RssTransformationTestData.Feed(2) }),
            operationOutputSchema: RssTransformationTestData.Json("""
                {"type":"object","properties":{"mediaType":{"type":"string"},"content":{"type":"string"}},"required":["mediaType","content"]}
                """));
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, postgres: true, legacyCollections: false);
        using var scope = services.CreateScope();
        var handlers = scope.ServiceProvider.GetServices<IBootstrapResourceHandler>().ToDictionary(handler => handler.Kind);
        var operation = RssTransformationTestData.Operation(Owner);
        var planning = new BootstrapPlanningContext();
        foreach (var schema in RssTransformationTestData.Declarations)
        {
            Assert.AreEqual(BootstrapResourceDisposition.Create, (await handlers[schema.Kind].PlanAsync(schema, operation, planning, default)).Disposition);
        }
        var definition = Document(DataMaterializationKinds.DataMaterialization, "rss-mapping", new
        {
            displayName = "RSS items mapping",
            version = "1.0.0",
            draft = new { source = new { reference = new { name = "rss-2-0-json", version = "1.0.0" } }, entityType = "Entry", entitySet = "Entries" }
        });
        var selectedType = storage.Profile("RSS entries").StoreType;
        var destination = Document(StoreResourceKinds.Store, "rss-space", new
        {
            displayName = "RSS entries",
            storage = new { name = storage.Reference.Storage.Name },
            storeType = new { id = selectedType.ContributionId, version = selectedType.Version },
            modelVersion = "1.0.0",
            materialization = new { name = definition.Metadata.Name, version = "1.0.0" }
        });
        var desired = Source("rss-materialized", fixture, JsonSerializer.SerializeToElement(new { dataset = "rss" }));
        var producer = Document("DataSource", desired.Name, new
        {
            displayName = "RSS producer",
            configuration = new { },
            dataset = new { rule = new StorageContentPolicy(), acquisition = desired.Definition.Dataset!.Acquisition },
            materializationBinding = new
            {
                materialization = new { name = definition.Metadata.Name, version = "1.0.0" },
                store = new { name = destination.Metadata.Name },
                modelVersion = "1.0.0",
                technicalAdaptation = new { name = "rss-2-0-mapping", version = "1.0.0", scopeRef = "/instance" }
            }
        });
        BootstrapResourceDocument ProducerBinding(string name, string entitySet, string kind, string targetName) => Document(
            "StoreProducerBinding", name, new
            {
                store = new { name = destination.Metadata.Name },
                producer = new { kind, name = targetName },
                modelVersion = "1.0.0",
                entitySet,
                freshness = new { maximumAge = "01:00:00", refreshOnDemand = true }
            });
        var registered = ProducerBinding("rss-refresh", "Entries", producer.Kind, producer.Metadata.Name);
        var declarations = new[] { definition, destination, producer, registered };
        foreach (var document in declarations)
        {
            if (document == registered)
            {
                var invalid = ProducerBinding("wrong-entity-set", "OtherEntries", producer.Kind, producer.Metadata.Name);
                var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                    handlers[invalid.Kind].PlanAsync(invalid, operation, planning, default));
                Assert.AreEqual("bootstrap_store_producer_entity_set_unavailable", error.Message);
            }
            var plan = await handlers[document.Kind].PlanAsync(document, operation, planning, default);
            Assert.AreEqual(BootstrapResourceDisposition.Create, plan.Disposition,
                string.Join(" ", plan.Details?.Select(item => item.Description) ?? []));
        }
        var resources = services.GetRequiredService<IResourceStore>();
        var storeAddress = new ScopedResourceAddress(Owner, ResourceNamespace.Default, destination.Kind, destination.Metadata.Name);
        Assert.IsNull(await resources.GetExactAsync<StoreResource>(storeAddress, default));
        foreach (var schema in RssTransformationTestData.Declarations)
            await handlers[schema.Kind].ApplyAsync(schema, operation, default);
        foreach (var document in declarations)
            Assert.AreEqual(BootstrapResourceApplyResult.Created, await handlers[document.Kind].ApplyAsync(document, operation, default));
        Assert.AreEqual(BootstrapResourceDisposition.Skip,
            (await handlers[producer.Kind].PlanAsync(producer, operation, planning, default)).Disposition);
        foreach (var document in declarations)
            Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handlers[document.Kind].ApplyAsync(document, operation, default));

        var saved = await services.GetRequiredService<DataSourceManagementService>().GetAsync(ResourceNamespace.Default, producer.Metadata.Name, Owner, default);
        Assert.IsNotNull(saved?.Value.Definition.Dataset?.Structured?.Materialization);
        var acquired = await AcquireAsync(client, producer.Metadata.Name);
        Assert.AreEqual(2, acquired.StructuredReceipt?.Count, acquired.ErrorCode);
        Assert.AreEqual(saved.Value.Definition.Dataset.Structured.Materialization,
            acquired.Dataset?.StructuredIngestion?.Materialization);
        var store = (await resources.GetExactAsync<StoreResource>(storeAddress, default))!.Value;
        var binding = store.Producers.Single();
        Assert.AreEqual(saved.Value.Uid, binding.Configuration.Producer.Uid);
        Assert.AreEqual(saved.Value.Generation, binding.Configuration.Producer.Generation);
        Assert.AreEqual(saved.Value.Definition.Dataset.Structured.EntitySetUid, binding.Configuration.Scope.EntitySetUid);
        Assert.AreEqual(saved.Value.Definition.Dataset.Structured.Materialization, binding.Configuration.Materialization);
        Assert.IsFalse(binding.AutomaticallyReserved);
        Assert.AreEqual(acquired.Uid, binding.Publication?.ExecutionUid);
        var committed = await resources.GetExactAsync<StoreResource>(storeAddress, default);
        Assert.IsNotNull(committed);
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handlers[registered.Kind].ApplyAsync(registered, operation, default));
        Assert.AreEqual(committed.ETag, (await resources.GetExactAsync<StoreResource>(storeAddress, default))!.ETag);

        var flow = await PublishAsync(services, "rss-project", KnowledgeFlowContracts.Projection, JsonSerializer.SerializeToElement(new { artifacts = Array.Empty<string>() }));
        var projectionDestination = destination with { Metadata = destination.Metadata with { Name = "rss-projection-space" } };
        Assert.AreEqual(BootstrapResourceApplyResult.Created,
            await handlers[projectionDestination.Kind].ApplyAsync(projectionDestination, operation, default));
        var projected = Document(ProjectionKinds.Projection, "rss-projection", new
        {
            displayName = "Structured RSS projection",
            dataSources = new[] { new { name = "rss", dataSource = new { name = producer.Metadata.Name } } },
            projectionFlow = new { name = flow.Flow.Name, version = flow.Version, useActiveVersion = false },
            materializationBinding = new
            {
                materialization = new { name = definition.Metadata.Name, version = "1.0.0" },
                store = new { name = projectionDestination.Metadata.Name },
                modelVersion = "1.0.0"
            }
        });
        var projectionHandler = handlers[projected.Kind];
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await projectionHandler.PlanAsync(projected, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await projectionHandler.ApplyAsync(projected, operation, default));
        Assert.AreEqual(BootstrapResourceDisposition.Skip, (await projectionHandler.PlanAsync(projected, operation, new(), default)).Disposition);

        var projectionProducer = Document("StoreProducerBinding", "rss-projection-refresh", new
        {
            store = new { name = projectionDestination.Metadata.Name },
            producer = new { kind = ProjectionKinds.Projection, name = projected.Metadata.Name },
            modelVersion = "1.0.0",
            entitySet = "Entries",
            freshness = new { maximumAge = "01:00:00", refreshOnDemand = true }
        });
        Assert.AreEqual(BootstrapResourceDisposition.Create,
            (await handlers[projectionProducer.Kind].PlanAsync(projectionProducer, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handlers[projectionProducer.Kind].ApplyAsync(projectionProducer, operation, default));
        var target = (await resources.GetExactAsync<StoreResource>(new(Owner, ResourceNamespace.Default, destination.Kind,
            projectionDestination.Metadata.Name), default))!.Value;
        var configured = target.Producers.Single();
        Assert.AreEqual(ProjectionKinds.Projection, configured.Configuration.Producer.Address.Kind);
        Assert.AreEqual(binding.Configuration.Materialization, configured.Configuration.Materialization);
        Assert.AreNotEqual(binding.Configuration.Scope.EntitySetUid, configured.Configuration.Scope.EntitySetUid);
    }

    private static BootstrapResourceDocument Document(string kind, string name, object definition) =>
        new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = kind,
            Metadata = new() { Name = name, Namespace = ResourceNamespace.Default },
            Definition = JsonSerializer.SerializeToElement(definition, JsonSerializerOptions.Web)
        };
}
