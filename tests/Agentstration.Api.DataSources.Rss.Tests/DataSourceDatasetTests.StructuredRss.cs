using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.DataSpaces;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task RejectedLogicalInputReportsItsSchemaPathInTheAcquisitionAndFlowRun()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES")))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_ASC_POSTGRES for the disposable PostgreSQL provider.");
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost"
            })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var fixture = await PrepareAsync(services, declareAcquisitionOutput: false,
            operationResult: StructuredStorageFixture.Json("""{"items":[{"title":"Test","publishedAt":"fixture-invalid-date"}]}"""),
            operationOutputSchema: StructuredStorageFixture.Json("""{"type":"object"}"""));
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, postgres: true, legacyCollections: false);
        var logical = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""
            {"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{
                "title":{"type":"string"},"publishedAt":{"type":"string","format":"date-time"}}}}}}
            """));
        var design = await storage.AdoptAsync(services, Owner, "invalid-item-data-space", logical, ["title"], "/items");
        var desired = Source("invalid-structured-source", fixture, JsonSerializer.SerializeToElement(new { dataset = "source" }));
        var source = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
        {
            Definition = desired.Definition with { Dataset = desired.Definition.Dataset! with { Storage = null, Structured = design } }
        }, default);

        using var response = await client.PostAsJsonAsync($"/api/datasources/{source.Value.Name}/acquisitions?scopeRef=/instance",
            new StartDataSourceAcquisitionRequest());
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        var started = await response.Content.ReadFromJsonAsync<DataSourceAcquisitionResource>();
        Assert.IsNotNull(started);
        var rejected = await WaitAsync(client, started.Name, DataSourceAcquisitionState.Failed);
        Assert.AreEqual("data_space_provider_schema_validation", rejected.ErrorCode);
        Assert.IsNull(rejected.StructuredReceipt);
        Assert.IsNull(rejected.Publication);
        Assert.IsNull(rejected.Manifest);
        var failure = rejected.ContractFailure;
        Assert.IsNotNull(failure);
        Assert.AreEqual("ingestion-input", failure.Boundary);
        Assert.AreEqual("/items/0/publishedAt", failure.Path);
        Assert.AreEqual("format", failure.Rule);

        var run = await client.GetFromJsonAsync<FlowRun>($"/api/flowRuns/{rejected.FlowRunId}?scopeRef=%2Finstance");
        Assert.IsNotNull(run?.Error);
        Assert.AreEqual(failure, DataContracts.ParseFailure(run.Error.Details));
        Assert.DoesNotContain("fixture-invalid-date", run.Error.Details!);
        Assert.DoesNotContain("fixture-invalid-date", run.Error.Message);
        Assert.DoesNotContain("no longer authorized", run.Error.Message);
    }

    [TestMethod]
    [DataRow(0, 0, 200_000, null)]
    [DataRow(2, 0, 200_000, null)]
    [DataRow(2, 80_000, 200_000, null)]
    [DataRow(101, 0, 200_000, null)]
    [DataRow(2, 80_000, 100_000, "structured_ingestion_input_limit")]
    [DataRow(2, 80_000, 200_000, "structured_ingestion_logical_limit")]
    [DataRow(2, 0, 200_000, "structured_ingestion_records_limit")]
    public async Task RssRunsIntoDataSpaceWithoutTransformationCalls(int count, int descriptionBytes, int maximumInputBytes, string? failure)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES")))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_ASC_POSTGRES for the disposable PostgreSQL provider.");
        await using var factory = Factory().WithWebHostBuilder(builder => builder
            .UseSetting("Agentstration:StructuredIngestion:MaximumInputBytes", maximumInputBytes.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .UseSetting("Agentstration:XmlContent:MaximumArrayItems", "120")
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost"
            })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        Assert.AreEqual(maximumInputBytes, services.GetRequiredService<AscStructuredIngestionLimits>().MaximumInputBytes);
        var feed = RssTransformationTestData.Feed(count);
        if (descriptionBytes > 0)
            feed = feed.Replace("<p>HTML stays data</p>", new string('x', descriptionBytes), StringComparison.Ordinal);
        var fixture = await PrepareAsync(services, declareAcquisitionOutput: false,
            operationResult: JsonSerializer.SerializeToElement(new { mediaType = "application/rss+xml", content = feed }),
            operationOutputSchema: RssTransformationTestData.Json("""
                {"type":"object","properties":{"mediaType":{"type":"string"},"content":{"type":"string"}},"required":["mediaType","content"],"additionalProperties":false}
                """));
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var handler = services.GetServices<IBootstrapResourceHandler>().Single(candidate => candidate.Kind == "Schema");
        foreach (var declaration in RssTransformationTestData.Declarations)
            await handler.ApplyAsync(declaration, RssTransformationTestData.Operation(Owner), default);

        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, postgres: true, legacyCollections: false,
            extensionSettings: new Dictionary<string, string?>
            {
                ["Agentstration:StructuredIngestion:MaximumLogicalBytes"] = failure == "structured_ingestion_logical_limit" ? "100000" : "200000",
                ["Agentstration:StructuredIngestion:MaximumRecordsPerPublication"] = failure == "structured_ingestion_records_limit" ? "1" : "120",
                ["Agentstration:StructuredIngestion:MaximumIngestionRequestBytes"] = "250000"
            });
        var sourceSchema = new SchemaBinding { Reference = new() { Name = "rss-2-0-json", Version = "1.0.0", ScopeRef = Owner } };
        var models = services.GetRequiredService<IStructuredModelAuthoring>();
        var design = new StructuredModelPreviewRequest(sourceSchema, new("/items", [new("title")]), "Entry", "Entries");
        var preview = await models.PreviewAsync(design, default);
        Assert.IsNotNull(preview.Model, JsonSerializer.Serialize(preview.Diagnostics));
        Assert.IsNotNull(preview.Mapping);

        var schema = (await models.CreateSchemaAsync(new("rss-entries-model", "RSS entries model",
            ResourceNamespace.Default, design, preview.Fingerprint, Owner), default)).Value;
        var versionsPath = $"/api/schemas/{schema.Name}/versions?scopeRef={Uri.EscapeDataString(Owner.Value)}";
        using var stale = await client.PostAsJsonAsync(versionsPath, new PublishSchemaVersionRequest("1.0.0", schema.Uid, schema.Generation + 1));
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode, await stale.Content.ReadAsStringAsync());
        using var sealedSchema = await client.PostAsJsonAsync(versionsPath, new PublishSchemaVersionRequest("1.0.0", schema.Uid, schema.Generation));
        Assert.AreEqual(HttpStatusCode.Created, sealedSchema.StatusCode, await sealedSchema.Content.ReadAsStringAsync());
        var shared = await sealedSchema.Content.ReadFromJsonAsync<Agentstration.Schemas.SchemaVersionResource>();
        Assert.IsNotNull(shared);
        var sharedBinding = new SchemaBinding
        {
            Reference = new()
            {
                Name = shared.SchemaName,
                Version = shared.Version,
                Namespace = shared.SchemaNamespace,
                ScopeRef = shared.ScopeRef
            }
        };
        var spaces = services.GetRequiredService<DataSpaceService>();
        var space = await spaces.CreateAsync(new("rss-entries", new("RSS entries", storage.Reference), Owner), default);
        var adoption = new AdoptDataSpaceModelRequest("1.0.0", preview.Format, sharedBinding, shared.DefinitionHash);
        var published = await spaces.AdoptAsync(Owner, space.Value.Namespace, space.Value.Name, adoption, space.ETag, default);
        var revision = published.Value.ModelRevisions.Single();
        Assert.AreEqual(shared.SchemaUid, revision.Model.SchemaUid);

        var existing = await models.PreviewAsync(design with { ExistingModel = sharedBinding }, default);
        Assert.IsNull(existing.Model);
        Assert.IsNotNull(existing.Mapping, JsonSerializer.Serialize(existing.Diagnostics));
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(preview.Mapping, JsonSerializerOptions.Web),
            JsonSerializer.SerializeToElement(existing.Mapping, JsonSerializerOptions.Web)));
        var plan = new StructuredIngestionDesign(
            new(new(Owner, published.Value.Namespace, published.Value.Kind, published.Value.Name), published.Value.Uid, revision.Uid),
            revision.EntitySets.Single().Uid, sourceSchema, JsonSerializer.SerializeToElement(existing.Mapping, JsonSerializerOptions.Web),
            TechnicalAdaptation: new() { Name = "rss-2-0-mapping", Version = "1.0.0", ScopeRef = Owner });
        var desired = Source("rss-structured", fixture, JsonSerializer.SerializeToElement(new { dataset = "rss" }));
        var source = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
        {
            Definition = desired.Definition with
            {
                Dataset = desired.Definition.Dataset! with { Storage = null, Structured = plan, Transformations = [] }
            }
        }, default);

        if (failure is not null)
        {
            using var response = await client.PostAsJsonAsync($"/api/datasources/{source.Value.Name}/acquisitions?scopeRef=/instance",
                new StartDataSourceAcquisitionRequest());
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
            var started = await response.Content.ReadFromJsonAsync<DataSourceAcquisitionResource>();
            Assert.IsNotNull(started);
            var rejected = await WaitAsync(client, started.Name, DataSourceAcquisitionState.Failed);
            Assert.AreEqual(failure, rejected.ErrorCode, rejected.ErrorMessage);
            Assert.Contains("limit", rejected.ErrorMessage ?? "");
            Assert.IsNull(rejected.StructuredReceipt);
            Assert.IsNull(rejected.Publication);
            Assert.IsNull(rejected.Manifest);
            return;
        }

        var acquired = await AcquireAsync(client, source.Value.Name);
        Assert.AreEqual(DataSourceAcquisitionState.Succeeded, acquired.State, acquired.ErrorCode);
        Assert.IsNotNull(acquired.StructuredReceipt);
        Assert.AreEqual(count, acquired.StructuredReceipt.Count);
        Assert.AreEqual(published.Value.Uid, acquired.Publication?.DataSpace?.DataSpaceUid);
        Assert.HasCount(1, acquired.Manifest!.Artifacts);
        Assert.IsEmpty(acquired.Dataset!.Definition.Transformations);
        var path = $"/api/datasourceacquisitions/{acquired.Name}";
        var retained = await client.GetFromJsonAsync<StorageObjectContent>(path + "/content");
        Assert.IsNotNull(retained);
        Assert.IsTrue(retained.EndOfObject);
        using var documents = JsonDocument.Parse(Convert.FromBase64String(retained.ContentBase64));
        Assert.HasCount(count, documents.RootElement.EnumerateArray().ToArray());
        path += "/documents";
        var capabilities = await client.GetFromJsonAsync<DataSourceDocumentDescription>(path + "/capabilities");
        Assert.IsNotNull(capabilities);
        using var query = await client.PostAsJsonAsync(path + "/query", new DataSourceDocumentQueryRequest
        {
            Profile = capabilities.Selection.Contract.Profile,
            Query = RssTransformationTestData.Json("""{"$select":"title","$orderby":"title"}"""),
            PageSize = 10
        });
        Assert.IsTrue(query.IsSuccessStatusCode, await query.Content.ReadAsStringAsync());
        var page = await query.Content.ReadFromJsonAsync<DataSourceDocumentQueryResult>();
        Assert.IsNotNull(page);
        Assert.HasCount(Math.Min(count, 10), page.Page.Documents);
        if (count > 0)
        {
            var item = page.Page.Documents[0].Value;
            Assert.AreEqual("Item 0", item.GetProperty("title").GetString());
            Assert.IsFalse(item.TryGetProperty("description", out _));
        }
    }
}
