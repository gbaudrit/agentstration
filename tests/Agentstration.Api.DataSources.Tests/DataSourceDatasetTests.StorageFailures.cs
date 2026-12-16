using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.DataSpaces;
using Agentstration.Identity.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow("sample.busy", AscProviderFailureKind.Unavailable)]
    [DataRow("sample.layout", AscProviderFailureKind.Rejected)]
    public async Task StructuredAcquisitionUsesProviderDiagnosticsAcrossProtectedBinding(string reason, AscProviderFailureKind kind)
    {
        StructuredStorageFixture.RequirePostgreSql();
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
        const string diagnostic = "The sample provider could not open the publication.";
        // Inspect the timeout on the live binding before the worker starts the recoverable acquisition.
        if (kind == AscProviderFailureKind.Unavailable)
        {
            var target = await factory.Services.GetRequiredService<DataSpaceService>().ResolveAsync(design.Destination, design.EntitySetUid, default);
            storage.Bindings.Failure = new("sample.deadline", diagnostic) { ProviderFailure = AscProviderFailureKind.Timeout };
            var provider = factory.Services.GetRequiredService<IDataSpaceProviderValidation>();
            var timeout = await Assert.ThrowsExactlyAsync<DataSpaceException>(() =>
                provider.CheckAsync(target, new(Owner, target.Space.Address), default));
            Assert.AreEqual(504, timeout.Status);
            Assert.AreEqual("data_space_provider_sample.deadline", timeout.Code);
            Assert.AreEqual(diagnostic, timeout.Message);
            Assert.IsTrue(timeout.IsPublicDiagnostic);
        }
        storage.Bindings.Failure = new(reason, diagnostic) { ProviderFailure = kind };
        using var started = await client.PostAsJsonAsync($"/api/datasources/{saved.Value.Name}/acquisitions?scopeRef=/instance", new StartDataSourceAcquisitionRequest());
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode);
        var acquisition = (await started.Content.ReadFromJsonAsync<DataSourceAcquisitionResource>())!;
        if (kind == AscProviderFailureKind.Rejected)
        {
            var failed = await WaitAsync(client, acquisition.Name, DataSourceAcquisitionState.Failed);
            Assert.AreEqual("data_space_provider_" + reason, failed.ErrorCode);
            Assert.AreEqual(diagnostic, failed.ErrorMessage);
            Assert.AreEqual(1, failed.Progress?.Attempt);
            Assert.IsNull(failed.StructuredReceipt);
            Assert.IsNull(failed.Publication);
            Assert.IsNull(failed.Manifest);
            return;
        }
        for (var attempt = 0; attempt < 300 && acquisition.Progress?.State != "WaitingForProvider"; attempt++)
        {
            await Task.Delay(50);
            acquisition = (await client.GetFromJsonAsync<DataSourceAcquisitionResource>($"/api/datasourceacquisitions/{acquisition.Name}"))!;
        }
        Assert.IsNotNull(acquisition.WriteNotAfter);
        Assert.IsTrue(acquisition.State is DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running);
        Assert.AreEqual("WaitingForProvider", acquisition.Progress?.State);
        Assert.AreEqual("data_space_provider_" + reason, acquisition.Progress?.ErrorCode);
        Assert.AreEqual(diagnostic, acquisition.Progress?.ErrorMessage);
        Assert.IsNull(acquisition.Manifest);
        Assert.IsNull(acquisition.StructuredReceipt);
        storage.Bindings.Failure = null;
        var recovered = await WaitAsync(client, acquisition.Name);
        Assert.AreEqual(acquisition.Uid, recovered.Uid);
        Assert.HasCount(1, recovered.Manifest!.Artifacts);
        Assert.HasCount(1, recovered.Publication!.DataSpace!.Members);
        Assert.AreEqual(recovered.Name, recovered.StructuredReceipt!.PublicationId);
        Assert.AreEqual(design.Destination.Uid, recovered.Publication.DataSpace.DataSpaceUid);
    }
}
