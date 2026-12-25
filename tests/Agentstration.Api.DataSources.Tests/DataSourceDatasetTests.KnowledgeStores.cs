using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task KnowledgeRetainsDistinctStoreContractsAndSortsEachContributionChronologically()
    {
        StructuredStorageFixture.RequirePostgreSql();
        var root = Directory.CreateTempSubdirectory("agentstration-snapshot-query-");
        StructuredStorageFixture? storage = null;
        try
        {
            Fixture fixture;
            NewsQuery news;
            KnowledgeSnapshotResource snapshot;
            await using (var factory = Factory().WithWebHostBuilder(b => ConfigureStructuredRestart(b, root)))
            {
                await using var worker = await AwpTestWorker.StartAsync(factory);
                fixture = await PrepareAsync(factory.Services, declareAcquisitionOutput: false, operationResult:
                    JsonSerializer.SerializeToElement(new
                    {
                        results = new[]
                        {
                            new { title = "A latest", titre = "A latest", publishedAt = "2026-12-03T08:30:00+01:00", debut = "2026-12-03T08:30:00+01:00" },
                            new { title = "Z earlier", titre = "Z earlier", publishedAt = "2026-12-03T08:00:00+02:00", debut = "2026-12-03T08:00:00+02:00" }
                        }
                    }));
                using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
                using var client = factory.CreateClient();
                SelectConsoleContext(client, Owner);
                storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
                (news, snapshot) = await VerifyKnowledgeStoresAsync(factory, fixture, client, storage);
            }

            // Reopen the same control plane with no acquisition Worker and the original provider.
            await using var restarted = Factory().WithWebHostBuilder(b => ConfigureStructuredRestart(b, root));
            using var resumed = restarted.CreateClient();
            SelectConsoleContext(resumed, Owner);
            storage.Bindings.SecretClient = resumed;
            using var current = restarted.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
            await VerifyHistoricalQueryAsync(restarted.Services, news, snapshot);
        }
        finally
        {
            if (storage is not null) await storage.DisposeAsync();
            root.Delete(recursive: true);
        }
    }

    private static async Task<(NewsQuery, KnowledgeSnapshotResource)> VerifyKnowledgeStoresAsync(
        WebApplicationFactory<Program> factory, Fixture fixture, HttpClient client, StructuredStorageFixture storage)
    {
        var sources = factory.Services.GetRequiredService<DataSourceManagementService>();

        async Task<(KnowledgeDataSourceBinding Binding, DataSourceAcquisitionResource Acquisition)> AddInput(
            string binding, string label, string date)
        {
            var schema = StructuredStorageFixture.InlineSchema(JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    results = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            required = new[] { label, date },
                            properties = new Dictionary<string, object>
                            {
                                [label] = new { type = "string" },
                                [date] = new { type = "string", format = "date-time" }
                            }
                        }
                    }
                }
            }));
            var design = await storage.AdoptAsync(factory.Services, Owner, binding + "-space", schema, [label, date], "/results");
            var desired = Source(binding + "-input", fixture, JsonSerializer.SerializeToElement(new { dataset = binding }));
            var source = await sources.CreateAsync(desired with
            { Definition = desired.Definition with { Dataset = desired.Definition.Dataset! with { Storage = null, Structured = design } } }, default);
            var acquired = await AcquireAsync(client, source.Value.Name);
            return (new() { Name = binding, DataSource = new(source.Value.Name, Owner), MaximumAge = TimeSpan.FromHours(1) }, acquired);
        }

        var alerts = await AddInput("alertes", "titre", "debut");
        var news = await AddInput("actualites", "title", "publishedAt");
        var source = await factory.Services.GetRequiredService<ProjectionCompositionService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.Projection,
            Metadata = new() { Name = "nantes-stores" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Nantes",
                DataSources = [alerts.Binding, news.Binding],
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner }
            }
        }, default);
        var id = new ProjectionId(source.Value.Name, ScopeRef: Owner);
        var published = await PublishNewsQueryAsync(factory.Services, id, source.Value, source.ETag, news.Acquisition);
        var exposure = await factory.Services.GetRequiredService<KnowledgeSourceToolExposureService>().PublishAsync(id, "1.0.0", false, default);
        var access = factory.Services.GetRequiredService<KnowledgeAccessService>();
        var selector = new KnowledgeContributionSelection("actualites", news.Acquisition.DataSourceUid);
        var request = new KnowledgeDocumentQueryRequest { Contribution = selector, PageSize = 1 };
        var projections = factory.Services.GetRequiredService<KnowledgeProjectionService>();

        var started = await projections.StartAsync(id, new() { IdempotencyKey = "retained-nantes" }, default);
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, started.Value.State, started.Value.ErrorMessage);
        var snapshot = (await factory.Services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(id, default))!.Snapshot;
        var exposureVersion = exposure.Value.Operations.Single(operation => operation.Operation == KnowledgeSourceOperation.Describe
            && operation.Proposal?.Contribution is null).Tool;
        using var overviewResponse = await client.PostAsJsonAsync($"/api/tools/{exposureVersion.Name}/run?scopeRef=/instance",
            new Agentstration.Tools.Contracts.RunToolRequest(Empty, Agentstration.Tools.Contracts.ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.OK, overviewResponse.StatusCode, await overviewResponse.Content.ReadAsStringAsync());
        var overview = (await overviewResponse.Content.ReadFromJsonAsync<Agentstration.Tools.Contracts.RunToolResponse>())!.Output!.Value;
        Assert.IsEmpty(overview.GetProperty("tools").EnumerateArray());

        var describeTool = exposure.Value.Operations.Single(operation => operation.Operation == KnowledgeSourceOperation.Describe
            && operation.Proposal?.Contribution == selector).Tool;
        using var response = await client.PostAsJsonAsync($"/api/tools/{describeTool.Name}/run?scopeRef=/instance",
            new Agentstration.Tools.Contracts.RunToolRequest(JsonSerializer.SerializeToElement(new { snapshotId = snapshot.Name }), Agentstration.Tools.Contracts.ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var detail = (await response.Content.ReadFromJsonAsync<Agentstration.Tools.Contracts.RunToolResponse>())!.Output!.Value;
        Assert.AreEqual(news.Acquisition.Publication!.Store!.EntitySetUid,
            detail.GetProperty("contributions").EnumerateArray().Single().GetProperty("publications").EnumerateArray().Single().GetProperty("entitySetUid").GetGuid());

        foreach (var (name, label, date, acquisition) in new[]
        {
            ("alertes", "titre", "debut", alerts.Acquisition),
            ("actualites", "title", "publishedAt", news.Acquisition)
        })
        {
            var opened = new KnowledgeContributionSelection(name, acquisition.DataSourceUid);
            var retained = snapshot.Artifacts.Single(artifact => artifact.Contribution == opened);
            Assert.IsTrue(retained.BorrowedPublication);
            Assert.AreEqual(acquisition.Publication!.Store!.PublicationDigest, retained.Content!.Store!.PublicationDigest);
            Assert.IsTrue(retained.RecordContract!.Schema!.Value.GetProperty("properties").TryGetProperty(label, out _));

            var ordered = request with
            {
                Contribution = opened,
                SnapshotId = snapshot.Name,
                Query = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["$select"] = label, ["$orderby"] = date + " desc" })
            };
            var first = await access.QueryDocumentsAsync(id, ordered, default);
            Assert.AreEqual("A latest", first.DocumentPage!.Documents.Single().Value.GetProperty(label).GetString());
            var next = await access.QueryDocumentsAsync(id, new() { Cursor = first.NextCursor, Contribution = opened }, default);
            Assert.AreEqual("Z earlier", next.DocumentPage!.Documents.Single().Value.GetProperty(label).GetString());
            var empty = await access.QueryDocumentsAsync(id, ordered with
            { Query = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["$filter"] = label + " eq 'missing'" }) }, default);
            Assert.AreEqual("empty", empty.State);
        }
        await VerifyNewsQueryAsync(factory.Services, client, published, snapshot, id);
        return (published, snapshot);
    }
    [TestMethod]
    [DataRow(0)]
    [DataRow(1_200)]
    [DataRow(10_000)]
    public async Task StructuredStoreReceiptRetainsZeroOrManyMembers(int count)
    {
        StructuredStorageFixture.RequirePostgreSql();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
        var design = await storage.AdoptAsync(factory.Services, Owner, "large-knowledge-space", StructuredStorageFixture.InlineSchema(
            StructuredStorageFixture.Json("""{"type":"array","items":{"type":"object","required":["value"],"properties":{"value":{"type":"integer"}}}}""")), ["value"]);
        var ingestion = factory.Services.GetRequiredService<Agentstration.Stores.IStructuredIngestion>();
        var plan = await AdmitFixtureProducerAsync(factory.Services, ingestion, design, "large");
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(Enumerable.Range(0, count).Select(value => new { value })));
        var receipt = await ingestion.PrepareAsync(plan, "large-" + Guid.NewGuid().ToString("N"), "application/json", input,
            DateTimeOffset.UtcNow.AddMinutes(2), default);
        Assert.HasCount(count, receipt.Members);
        await ingestion.SealAsync(plan, receipt, default);
        var retained = await ingestion.RetainAsync(plan, receipt, default);
        Assert.HasCount(count, retained.Store!.Members);
    }

    [TestMethod]
    public async Task ConfigurableDocumentLimitsSurviveProductAndPostgreSqlBoundaries()
    {
        StructuredStorageFixture.RequirePostgreSql();
        const string prefix = AscStructuredIngestionLimits.SectionName + ":";
        await using var factory = Factory().WithWebHostBuilder(builder => builder
            .UseSetting(prefix + "MaximumDocumentBytes", "80000")
            .UseSetting(prefix + "MaximumResultBytes", "260000")
            .UseSetting(prefix + "DefaultPageSize", "120")
            .UseSetting(prefix + "MaximumPageSize", "120")
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false,
            extensionSettings: new Dictionary<string, string?>
            {
                [prefix + "MaximumDocumentBytes"] = "75000",
                [prefix + "MaximumResultBytes"] = "240000",
                [prefix + "DefaultPageSize"] = "110",
                [prefix + "MaximumPageSize"] = "110"
            });
        var schema = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json(
            """{"type":"array","items":{"type":"object","required":["index","value"],"properties":{"index":{"type":"integer"},"value":{"type":"string"}}}}"""));
        var design = await storage.AdoptAsync(factory.Services, Owner, "configurable-bounds-space", schema, ["index", "value"]);
        var ingestion = factory.Services.GetRequiredService<IStructuredIngestion>();
        var resource = new ScopedResourceAddress(Owner, ResourceNamespace.Default, "Projection", "configurable-bounds");
        var plan = await AdmitFixtureProducerAsync(factory.Services, ingestion, design, resource.Name);
        var identity = "configurable-bounds-" + Guid.NewGuid().ToString("N");

        async Task<StructuredIngestionReceipt> PrepareBatchAsync(int count, int largeDocumentSize)
        {
            using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(Enumerable.Range(0, count)
                .Select(index => new { index, value = index < 3 ? new string('a', largeDocumentSize) : "small" })));
            return await ingestion.PrepareAsync(plan, identity, "application/json", input, DateTimeOffset.UtcNow.AddMinutes(2), default);
        }

        var rejected = await Assert.ThrowsAsync<StoreException>(() => PrepareBatchAsync(1, 76_000));
        Assert.AreEqual("store_provider_limit_exceeded", rejected.Code);
        StringAssert.Contains(rejected.Message, "75000 bytes");

        var receipt = await PrepareBatchAsync(110, 70_000);
        await ingestion.SealAsync(plan, receipt, default);
        var retained = (await ingestion.RetainAsync(plan, receipt, default)).Store!;
        var gateway = factory.Services.GetRequiredService<IStorePublicationQuery>();
        var consumer = new StorageResolutionContext(Owner, resource.Address);
        var description = await gateway.DescribeAsync(retained, consumer, default);
        Assert.AreEqual(75_000, description.Policy.MaximumDocumentBytes);
        Assert.AreEqual(240_000, description.Policy.MaximumResultBytes);
        Assert.AreEqual(110, description.Policy.MaximumPageSize);
        var page = await gateway.QueryAsync(retained, consumer,
            new("configurable-bounds-query", description.QueryProfiles.Single(), Empty, 110), default);
        Assert.HasCount(110, page.Documents);
        Assert.HasCount(3, page.Documents.Where(document => document.Value.GetProperty("value").GetString()!.Length == 70_000).ToArray());
        Assert.IsNull(page.Cursor);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OversizedStructuredReceiptDoesNotPrepareAndAllowsPublicationReplay(bool limitClient)
    {
        StructuredStorageFixture.RequirePostgreSql();
        const string budgetKey = AscStructuredIngestionLimits.SectionName + ":MaximumIngestionReceiptBytes";
        await using var factory = Factory().WithWebHostBuilder(builder => builder
            .UseSetting(budgetKey, limitClient ? "2048" : "4194304")
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        Assert.AreEqual(limitClient ? 2_048 : 4_194_304, factory.Services.GetRequiredService<AscStructuredIngestionLimits>().MaximumIngestionReceiptBytes);
        var fixture = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false,
            extensionSettings: new Dictionary<string, string?> { [budgetKey] = limitClient ? "4194304" : "2048" });
        var design = await storage.AdoptAsync(factory.Services, Owner, "receipt-budget-space", StructuredStorageFixture.InlineSchema(
            StructuredStorageFixture.Json("""{"type":"array","items":{"type":"object","required":["value"],"properties":{"value":{"type":"integer"}}}}""")), ["value"]);
        var ingestion = factory.Services.GetRequiredService<IStructuredIngestion>();
        var plan = await AdmitFixtureProducerAsync(factory.Services, ingestion, design, "receipt-budget");
        var identity = "receipt-budget-" + Guid.NewGuid().ToString("N");
        var deadline = DateTimeOffset.UtcNow.AddMinutes(2);

        async Task<StructuredIngestionReceipt> PrepareBatchAsync(int count)
        {
            using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(Enumerable.Range(0, count).Select(value => new { value })));
            return await ingestion.PrepareAsync(plan, identity, "application/json", input, deadline, default);
        }

        var first = await Assert.ThrowsAsync<StoreException>(() => PrepareBatchAsync(32));
        var replay = await Assert.ThrowsAsync<StoreException>(() => PrepareBatchAsync(32));
        Assert.AreEqual("structured_ingestion_receipt_limit", first.Code);
        Assert.AreEqual(first.Code, replay.Code);
        Assert.AreEqual(first.Message, replay.Message);
        StringAssert.Contains(first.Message, "2048 bytes");

        // The rejected attempt left this exact identity available for a different payload.
        var accepted = await PrepareBatchAsync(1);
        var acceptedReplay = await PrepareBatchAsync(1);
        Assert.AreEqual(accepted.Digest, acceptedReplay.Digest);
        await ingestion.SealAsync(plan, acceptedReplay, default);
        Assert.HasCount(1, (await ingestion.RetainAsync(plan, accepted, default)).Store!.Members);
    }

    private static async Task<AcceptedStructuredIngestion> AdmitFixtureProducerAsync(IServiceProvider services,
        IStructuredIngestion ingestion, StructuredIngestionDesign design, string name)
    {
        var producer = new ScopedResourceAddress(Owner, ResourceNamespace.Default, ProjectionKinds.Projection, name);
        await services.GetRequiredService<IResourceStore>().PutExactAsync(Owner, new ProjectionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = producer.Kind,
            ScopeRef = Owner,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Metadata = new() { Name = producer.Name },
            Definition = new() { DisplayName = name, StructuredOutput = design }
        }, null, true, default);
        return await ingestion.AdmitAsync(design, producer, default);
    }
}
