using System.Text.Json;
using Agentstration.Artifacts;
using Agentstration.Artifacts.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task ExpandedArtifactsFromStoredAndDirectInputsPublishTogether()
    {
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var item = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"title":{"type":"string"},"description":{"type":"string"},"discard":{"type":"integer"}},"required":["title"]}""");
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { items = new { type = "array", items = item } }, required = new[] { "items" } });
        var raw = JsonSerializer.Deserialize<JsonElement>("""{"items":[{"title":"first","discard":1},{"title":"second","description":"optional","discard":2}]}""");
        var inputs = await PrepareAsync(factory.Services, emptyInput: true, operationResult: raw, declareAcquisitionOutput: false, operationOutputSchema: schema);
        var context = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        using var caller = context.PushInstance(inputs.Context);
        FlowCompositionCall[] calls =
        [
            new() { Function = new("json-explode-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { path = "/items" }) },
            new() { Function = new("json-project-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { paths = new[] { "/title", "/description" } }) },
            new() { Function = new("artifact-explode-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { path = "", mode = "arrayItems" }) }
        ];
        DataSourceResource Dataset(string name, bool direct)
        {
            var source = Source(name, inputs, Empty);
            return source with
            {
                Definition = source.Definition with
                {
                    Dataset = source.Definition.Dataset! with
                    {
                        Transformations = calls,
                        Storage = direct ? null : inputs.Storage,
                        Lifecycle = direct ? new() { AllowDirect = true }
                            : new() { TimeToLive = TimeSpan.FromHours(1), KeepHistory = true, HistoryRetention = TimeSpan.FromDays(1) }
                    }
                }
            };
        }
        var management = factory.Services.GetRequiredService<DataSourceManagementService>();
        var stored = (await management.CreateAsync(Dataset("stored-news", direct: false), default)).Value;
        var direct = (await management.CreateAsync(Dataset("direct-news", direct: true), default)).Value;
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var acquisition = await AcquireAsync(client, stored.Name);
        Assert.HasCount(2, acquisition.ExpandedArtifacts!);
        Assert.IsTrue(acquisition.Dataset!.DurablePublication);
        Assert.HasCount(2, acquisition.Manifest!.Artifacts);
        Assert.AreNotEqual(acquisition.Manifest.Artifacts[0].ArtifactId, acquisition.Manifest.Artifacts[1].ArtifactId);
        Assert.IsNotNull(acquisition.PublicationSealedAt);
        var datasets = factory.Services.GetRequiredService<DataSourceDatasetAcquisitionService>();
        var content = await datasets.ReadAsync(acquisition, 0, 65536, default);
        var records = JsonSerializer.Deserialize<JsonElement>(Convert.FromBase64String(content.ContentBase64));
        Assert.AreEqual(2, records.GetArrayLength());
        Assert.AreEqual("first", records[0].GetProperty("title").GetString());
        Assert.AreEqual("second", records[1].GetProperty("title").GetString());
        var catalog = factory.Services.GetRequiredService<ArtifactManagementService>();
        var store = factory.Services.GetRequiredService<IArtifactDurableStore>();
        using (context.Push(inputs.Context))
        {
            for (var index = 0; index < acquisition.Manifest.Artifacts.Count; index++)
            {
                var output = acquisition.Manifest.Artifacts[index];
                var artifact = (await catalog.GetFlowRunArtifactAsync(FlowRunArtifactId.Parse(output.ArtifactId), default))!.Value;
                Assert.IsNull(artifact.Receipt.Materialization!.Publication!.Records);
                var bytes = await store.ReadAsync(new(acquisition.WorkspaceId), artifact.Receipt.OpaqueReference, 0, 65536, default);
                var value = JsonSerializer.Deserialize<JsonElement>(bytes.Span);
                Assert.IsTrue(JsonElement.DeepEquals(records[index], value));
                Assert.IsNotNull(artifact.Receipt.DataContract?.Derivation);
                if (index != 0) continue;

                var registration = new RegisterStoredArtifactRequest("dataset:" + acquisition.Uid.ToString("N") + ":member:0", acquisition.FlowRunId,
                    new(acquisition.DataSourceScopeRef, acquisition.DataSourceNamespace, DataSourceResourceKinds.DataSource, acquisition.DataSourceName),
                    acquisition.Name, "application/json", artifact.Receipt.Materialization!, ProducerFlowStepId: "publication-register",
                    ProducerUid: acquisition.DataSourceUid, ProducerGeneration: acquisition.DataSourceGeneration,
                    DataContract: artifact.Receipt.DataContract, Provenance: acquisition.ExpandedArtifacts![0].Provenance);
                Assert.AreEqual(artifact.ArtifactId, (await catalog.RegisterStoredAsync(registration, default)).ArtifactId);
                var conflict = await Assert.ThrowsAsync<ArtifactValidationException>(() => catalog.RegisterStoredAsync(registration with
                { DataContract = artifact.Receipt.DataContract! with { Derivation = artifact.Receipt.DataContract.Derivation! with { InputOrigin = "different-input" } } }, default));
                Assert.AreEqual("artifact_storage_receipt_conflict", conflict.Code);
            }
        }
        var samples = factory.Services.GetRequiredService<SourceSampleService>();
        var consumed = await samples.PrepareConsumedAsync(new(new(stored.Name, Owner), acquisition.Name, acquisition.Namespace), default);
        Assert.AreEqual(2, consumed.Value!.Value.GetProperty("artifacts").GetArrayLength());
        Assert.AreEqual("object", consumed.Contract!.ArtifactContent!.Content.GetProperty("type").GetString());

        var knowledge = await factory.Services.GetRequiredService<KnowledgeSourceManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            ScopeRef = Owner,
            Metadata = new() { Name = "expanded-news-knowledge" },
            Definition = new()
            {
                DisplayName = "Expanded news",
                Output = new(inputs.Storage, new(Write: true)),
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                DataSources = [new() { Name = "stored", DataSource = new(stored.Name, Owner) },
                    new() { Name = "direct", DataSource = new(direct.Name, Owner) }]
            }
        }, default);
        var knowledgeId = new KnowledgeSourceId(knowledge.Value.Name, ScopeRef: Owner);

        var projected = await factory.Services.GetRequiredService<KnowledgeProjectionService>().StartAsync(knowledgeId, new(), default);

        Assert.AreEqual(KnowledgeProjectionState.Succeeded, projected.Value.State, projected.Value.ErrorCode);
        var snapshot = (await factory.Services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(knowledgeId, default))!.Snapshot;
        CollectionAssert.AreEquivalent(new[] { "stored", "stored", "direct", "direct" },
            snapshot.Artifacts.Select(artifact => artifact.Contribution?.BindingName).ToArray());
        var storedEvidence = projected.Value.Inputs.Single(input => input.BindingName == "stored");
        Assert.AreEqual(acquisition.Name, storedEvidence.AcquisitionId);
        var directEvidence = projected.Value.Inputs.Single(input => input.BindingName == "direct");
        Assert.IsNotNull(directEvidence.DirectInput);
        var acquisitions = factory.Services.GetRequiredService<DataSourceAcquisitionService>();
        var directAcquisition = (await acquisitions.ListAsync(direct.Namespace, direct.Name, Owner, default)).Single();
        Assert.AreEqual(directEvidence.AcquisitionId, directAcquisition.Name);
        Assert.HasCount(2, directAcquisition.ExpandedArtifacts!);
        Assert.IsNull(directAcquisition.Manifest);
        var directRecords = await datasets.ReadDirectAsync(directAcquisition, directEvidence.DirectInput.RequestId, default);
        Assert.IsTrue(JsonElement.DeepEquals(records, directRecords));
    }
}
