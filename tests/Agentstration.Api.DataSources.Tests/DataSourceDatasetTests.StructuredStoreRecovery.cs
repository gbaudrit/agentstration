using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task StructuredStoreRetainsItsModelAndPublicationsAcrossCoreRestart()
    {
        var root = Directory.CreateTempSubdirectory("agentstration-structured-store-restart-");
        try
        {
            DataSourceAcquisitionResource original;
            DataSourceDocumentDescription description;
            Fixture fixture;
            StructuredIngestionDesign design;
            StructuredStorageFixture? storage = null;
            try
            {
                await using (var first = Factory().WithWebHostBuilder(Configure))
                {
                    await using var worker = await AwpTestWorker.StartAsync(first);
                    fixture = await PrepareAsync(first.Services);
                    using var caller = first.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
                    using var client = first.CreateClient();
                    SelectConsoleContext(client, Owner);
                    storage = await StructuredStorageFixture.StartAsync(first.Services, client, Owner, false, legacyCollections: false);
                    design = await storage.AdoptAsync(first.Services, Owner, "structured-store", StructuredStorageFixture.InlineSchema(
                        StructuredStorageFixture.Json("""{"type":"object","properties":{"dataset":{"type":"string"}}}""")), ["dataset"]);
                    var desired = Source("restart-structured", fixture, JsonSerializer.SerializeToElement(new { dataset = "first" }));
                    await first.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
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
                    }, default);
                    original = await AcquireAsync(client, desired.Name);
                    description = await ReadPublicationAsync(client, original, "first");
                    AssertDestination(original, design);
                }

                await using var restarted = Factory().WithWebHostBuilder(Configure);
                using var resumed = restarted.CreateClient();
                SelectConsoleContext(resumed, Owner);
                // The provider stays online while the Core is replaced. Secret redemption now goes to the new host.
                storage.Bindings.SecretClient = resumed;
                using var resumedCaller = restarted.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
                var target = await restarted.Services.GetRequiredService<StoreService>().ResolveAsync(design.Destination, design.EntitySetUid, default);
                Assert.AreEqual(design.Destination.Uid, target.Space.Uid);
                Assert.AreEqual(design.Destination.ModelRevisionUid, target.Revision.Uid);
                Assert.AreEqual(design.EntitySetUid, target.EntitySet.Uid);
                var originalAfterRestart = (await restarted.Services.GetRequiredService<DataSourceAcquisitionService>()
                    .GetAsync(original.Namespace, original.Name, default)).Value;
                Assert.AreEqual(original.Uid, originalAfterRestart.Uid);
                Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(original.Publication),
                    JsonSerializer.SerializeToElement(originalAfterRestart.Publication)));
                Assert.AreEqual(description.Selection.Contract, (await ReadPublicationAsync(resumed, original, "first")).Selection.Contract);

                await using var resumedWorker = await AwpTestWorker.StartAsync(restarted);
                var sources = restarted.Services.GetRequiredService<DataSourceManagementService>();
                var source = await sources.GetAsync(original.Namespace, "restart-structured", Owner, default);
                Assert.IsNotNull(source);
                var dataset = source.Value.Definition.Dataset!;
                await sources.PutAsync(source.Value.Namespace, source.Value.Name, Owner, source.Value.Definition with
                {
                    Dataset = dataset with
                    {
                        Acquisition = dataset.Acquisition with
                        { Parameters = JsonSerializer.SerializeToElement(new { dataset = "second" }) }
                    }
                }, source.ETag, default);
                var next = await AcquireAsync(resumed, source.Value.Name);
                AssertDestination(next, design);
                Assert.AreNotEqual(original.Uid, next.Uid);
                Assert.AreNotEqual(original.Publication!.Store!.PublicationId, next.Publication!.Store!.PublicationId);
                await ReadPublicationAsync(resumed, next, "second");
                await ReadPublicationAsync(resumed, original, "first");
            }
            finally
            {
                if (storage is not null) await storage.DisposeAsync();
            }
        }
        finally { root.Delete(recursive: true); }

        void Configure(IWebHostBuilder builder) => builder
            .UseSetting("Data:Directory", root.FullName)
            .UseSetting("Data:ControlPlanePath", Path.Combine(root.FullName, "control-plane.db"))
            .UseSetting("Data:FlowPath", Path.Combine(root.FullName, "flow.db"))
            .UseSetting("Data:RuntimePath", Path.Combine(root.FullName, "runtime.db"))
            .UseSetting("Data:WorkPlanePath", Path.Combine(root.FullName, "work.db"))
            .UseSetting("ConnectionStrings:Identity", "Data Source=" + Path.Combine(root.FullName, "identity.db"))
            .UseSetting("Agentstration:Authentication:DataProtectionKeysPath", Path.Combine(root.FullName, "keys"))
            .UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost");

        static void AssertDestination(DataSourceAcquisitionResource acquisition, StructuredIngestionDesign design)
        {
            var publication = acquisition.Publication?.Store;
            Assert.IsNotNull(publication);
            Assert.AreEqual(design.Destination.Address, publication.Address);
            Assert.AreEqual(design.Destination.Uid, publication.StoreUid);
            Assert.AreEqual(design.Destination.ModelRevisionUid, publication.ModelRevisionUid);
            Assert.AreEqual(design.EntitySetUid, publication.EntitySetUid);
        }

        static async Task<DataSourceDocumentDescription> ReadPublicationAsync(HttpClient client,
            DataSourceAcquisitionResource acquisition, string expected)
        {
            var url = $"/api/datasourceacquisitions/{acquisition.Name}/documents";
            var description = (await client.GetFromJsonAsync<DataSourceDocumentDescription>(url + "/capabilities"))!;
            Assert.AreEqual(acquisition.Uid, description.AcquisitionUid);
            Assert.AreEqual(acquisition.Publication!.Store!.PublicationId, description.PublicationId);
            using var response = await client.PostAsJsonAsync(url + "/query",
                new DataSourceDocumentQueryRequest { Profile = description.Selection.Contract.Profile, Query = Empty });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var result = (await response.Content.ReadFromJsonAsync<DataSourceDocumentQueryResult>())!;
            Assert.AreEqual(expected, result.Page.Documents.Single().Value.GetProperty("dataset").GetString());
            return description;
        }
    }
}
