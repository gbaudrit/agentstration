using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow("backend_connection_refused")]
    [DataRow("backend_unavailable")]
    [DataRow("backend_timeout")]
    public async Task StructuredAcquisitionRetriesTransientBackendFailureWithItsAcceptedIdentity(string reason)
    {
        await using var factory = Factory().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var inputs = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(inputs.Context);
        using var client = factory.CreateClient(); SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
        var schema = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""{"type":"object","properties":{"dataset":{"type":"string"}}}"""));
        var design = await storage.AdoptAsync(factory.Services, Owner, "retry-space", schema, ["dataset"]);
        var source = Source("unavailable-documents", inputs, JsonSerializer.SerializeToElement(new { dataset = "alerts" }));
        source = source with
        {
            Definition = source.Definition with
            {
                Dataset = source.Definition.Dataset! with
                { Storage = null, Structured = design }
            }
        };
        var saved = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(source, default);
        storage.Bindings.FailureCode = reason;
        using var started = await client.PostAsJsonAsync($"/api/datasources/{saved.Value.Name}/acquisitions?scopeRef=/instance", new StartDataSourceAcquisitionRequest());
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode);
        var acquisition = (await started.Content.ReadFromJsonAsync<DataSourceAcquisitionResource>())!;
        for (var attempt = 0; attempt < 300 && acquisition.WriteNotAfter is null; attempt++)
        {
            await Task.Delay(50);
            acquisition = (await client.GetFromJsonAsync<DataSourceAcquisitionResource>($"/api/datasourceacquisitions/{acquisition.Name}"))!;
        }
        Assert.IsNotNull(acquisition.WriteNotAfter);
        Assert.IsTrue(acquisition.State is DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running);
        Assert.IsNull(acquisition.Manifest);
        Assert.IsNull(acquisition.StructuredReceipt);
        storage.Bindings.FailureCode = null;
        var recovered = await WaitAsync(client, acquisition.Name);
        Assert.AreEqual(acquisition.Uid, recovered.Uid);
        Assert.HasCount(1, recovered.Manifest!.Artifacts);
        Assert.HasCount(1, recovered.Publication!.DataSpace!.Members);
        Assert.AreEqual(recovered.Name, recovered.StructuredReceipt!.PublicationId);
        Assert.AreEqual(design.Destination.Uid, recovered.Publication.DataSpace.DataSpaceUid);
    }
}
