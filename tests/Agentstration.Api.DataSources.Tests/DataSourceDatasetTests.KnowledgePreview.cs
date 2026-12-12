using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task KnowledgePreviewReplaysAConsumedAcquisitionWithoutPublishing()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var owner = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var management = factory.Services.GetRequiredService<DataSourceManagementService>();
        var source = Source("preview-left", fixture, JsonSerializer.SerializeToElement(new { dataset = "preview-left" }));
        source = source with
        {
            Definition = source.Definition with
            {
                Dataset = source.Definition.Dataset! with
                {
                    Transformations = [new() { Function = new("json-project-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { properties = new[] { new { name = "leftValue", path = "/dataset" } } }) }]
                }
            }
        };
        var saved = await management.CreateAsync(source, default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var acquisition = await AcquireAsync(client, saved.Value.Name);
        var samples = factory.Services.GetRequiredService<SourceSampleService>();
        var sample = await samples.PrepareConsumedAsync(new(new(saved.Value.Name, Owner), acquisition.Name, acquisition.Namespace), default);
        Assert.IsFalse(sample.IsRawOperationResponse);
        var bytes = Convert.FromBase64String(sample.Value!.Value.GetProperty("artifacts")[0].GetProperty("contentBase64").GetString()!);
        var consumed = JsonSerializer.Deserialize<JsonElement>(bytes);
        Assert.AreEqual("preview-left", consumed[0].GetProperty("leftValue").GetString());
        Assert.IsFalse(consumed[0].TryGetProperty("dataset", out _));
        var properties = new KnowledgeSourceProperties
        {
            DisplayName = "Preview only",
            ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
            DataSources =
            [
                new() { Name = "namedLeft", DataSource = new(saved.Value.Name, Owner), Transformations = [new() { Function = new("json-select-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { path = "" }) }] }
            ]
        };
        var preview = factory.Services.GetRequiredService<KnowledgePreviewService>();
        var request = new PrepareKnowledgePreviewRequest(ResourceNamespace.Default, properties,
            new Dictionary<string, string> { ["namedLeft"] = sample.Id });
        var aggregate = await preview.PrepareAsync(request, default);
        var artifact = aggregate.Sample.Value!.Value.GetProperty("artifacts").EnumerateArray().Single();
        Assert.AreEqual(sample.Id, aggregate.Sample.InputSamples!.Single().Value);
        Assert.IsTrue(JsonElement.DeepEquals(sample.Value.Value.GetProperty("artifacts")[0], artifact));
        Assert.IsEmpty(aggregate.Issues);
        var global = await samples.ReplayAsync(aggregate.Sample.Id, new(ResourceNamespace.Default, []), default);
        Assert.IsNull(global.ErrorCode);
        using var workspace = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(fixture.Context);
        var resources = factory.Services.GetRequiredService<IResourceStore>();
        Assert.IsEmpty(await resources.ListExactAsync<KnowledgeSnapshotResource>(ResourceScopeRef.Workspace(fixture.Context.WorkspaceId), KnowledgeResourceKinds.KnowledgeSnapshot, 0, 100, default));
        var acquisitions = await resources.ListExactAsync<DataSourceAcquisitionResource>(ResourceScopeRef.Workspace(fixture.Context.WorkspaceId), DataSourceResourceKinds.DataSourceAcquisition, 0, 100, default);
        var retained = acquisitions.Single().Value;
        Assert.AreEqual(acquisition.Uid, retained.Uid);
        Assert.AreEqual(acquisition.CompletedAt, retained.CompletedAt);
    }
}
