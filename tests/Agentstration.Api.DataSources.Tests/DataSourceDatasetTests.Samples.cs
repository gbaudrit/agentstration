using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task RawSampleCallsOnlyTheOperationAndReplaysTheSameInputWithoutProductionHistory()
    {
        var operation = new SampleExecutor();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Replace(ServiceDescriptor.Singleton<ISourceOperationSampleExecutor>(operation))));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var owner = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var binding = new DataSourceOperationAcquisitionBinding(fixture.OperationReference, JsonSerializer.SerializeToElement(new { dataset = "raw-input" }));
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        using var accepted = await client.PostAsJsonAsync("/api/source-samples", new AcquireSourceSampleRequest(binding));
        Assert.AreEqual(HttpStatusCode.Accepted, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        var sample = (await accepted.Content.ReadFromJsonAsync<SourceSample>())!;
        var samples = factory.Services.GetRequiredService<SourceSampleService>();
        await samples.ProcessNextAsync(default);
        var replayRequest = new ReplaySourceSampleRequest(ResourceNamespace.Default, [new() { Function = new("json-select-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { path = "/dataset" }) }]);
        using var replayResponse = await client.PostAsJsonAsync($"/api/source-samples/{sample.Id}/preview", replayRequest);
        Assert.AreEqual(HttpStatusCode.OK, replayResponse.StatusCode, await replayResponse.Content.ReadAsStringAsync());
        var replay = (await replayResponse.Content.ReadFromJsonAsync<SourceSequencePreview>())!;
        Assert.IsNull(replay.ErrorCode);
        Assert.AreEqual("raw-input", replay.Values[1].GetString());
        Assert.AreEqual(1, operation.Calls);
        using var workspace = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(fixture.Context);
        Assert.IsEmpty(await factory.Services.GetRequiredService<IResourceStore>().ListExactAsync<DataSourceAcquisitionResource>(
            ResourceScopeRef.Workspace(fixture.Context.WorkspaceId), DataSourceResourceKinds.DataSourceAcquisition, 0, 100, default));
    }

    [TestMethod]
    public async Task SampleIdentityCannotCrossWorkspaceOrPrincipalAndDeletePreventsQueuedExecution()
    {
        var operation = new SampleExecutor();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Replace(ServiceDescriptor.Singleton<ISourceOperationSampleExecutor>(operation))));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        using var owner = scopes.PushInstance(fixture.Context);
        var samples = factory.Services.GetRequiredService<SourceSampleService>();
        var sample = await samples.AcquireAsync(new(new(fixture.OperationReference, JsonSerializer.SerializeToElement(new { dataset = "raw" }))), default);
        using (scopes.Push(fixture.Context))
        {
            await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => samples.GetAsync(sample.Id, default));
        }
        var otherWorkspace = await GetBootstrapContextAsync(factory);
        using (scopes.Push(otherWorkspace))
        {
            Assert.AreNotEqual(fixture.Context.WorkspaceId, otherWorkspace.WorkspaceId);
            var foreign = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => samples.GetAsync(sample.Id, default));
            Assert.AreEqual("source_sample_unavailable", foreign.Code);
        }
        var sampleStore = factory.Services.GetRequiredService<ISourceSampleStore>();
        sampleStore.Put(sample with { PrincipalId = Guid.NewGuid() });
        var foreignPrincipal = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => samples.GetAsync(sample.Id, default));
        Assert.AreEqual("source_sample_unavailable", foreignPrincipal.Code);
        sampleStore.Put(sample);
        await samples.DeleteAsync(sample.Id, default);
        await samples.ProcessNextAsync(default);
        Assert.AreEqual(0, operation.Calls);
        var missing = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => samples.GetAsync(sample.Id, default));
        Assert.AreEqual("source_sample_unavailable", missing.Code);
        var cancelled = await samples.AcquireAsync(new(sample.Acquisition), default);
        await samples.CancelAsync(cancelled.Id, default);
        await samples.ProcessNextAsync(default);
        Assert.AreEqual(0, operation.Calls);
        Assert.AreEqual(SourceSampleState.Cancelled, (await samples.GetAsync(cancelled.Id, default)).State);
        var cancelledReplay = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => samples.ReplayAsync(cancelled.Id,
            new(ResourceNamespace.Default, []), default));
        Assert.AreEqual("source_sample_not_conformant", cancelledReplay.Code);
    }

    private sealed class SampleExecutor : ISourceOperationSampleExecutor
    {
        public int Calls { get; private set; }
        public Task<JsonElement> ExecuteAsync(DataSourceOperationAcquisitionBinding binding, ResourceScopeRef consumer, string correlationId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(binding.Parameters.Clone());
        }
    }
}
