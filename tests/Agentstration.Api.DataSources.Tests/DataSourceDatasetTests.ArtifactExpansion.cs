using System.Text.Json;
using Agentstration.Artifacts;
using Agentstration.Artifacts.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task ProjectedRecordsExpandIntoIndependentDataSourceArtifactsAndConsumedInputs(bool structuredStorage, bool direct)
    {
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var item = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"title":{"type":"string"},"description":{"type":"string"},"discard":{"type":"integer"}},"required":["title"]}""");
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { items = new { type = "array", items = item } }, required = new[] { "items" } });
        var raw = JsonSerializer.Deserialize<JsonElement>("""{"items":[{"title":"first","discard":1},{"title":"second","description":"optional","discard":2}]}""");
        var inputs = await PrepareAsync(factory.Services, emptyInput: true, operationResult: raw, declareAcquisitionOutput: false, operationOutputSchema: schema);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(inputs.Context);
        using var client = factory.CreateClient(); SelectConsoleContext(client, Owner);
        await using var structured = structuredStorage ? await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, false, item) : null;
        FlowCompositionCall[] calls =
        [
            new() { Function = new("json-explode-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { path = "/items" }) },
            new() { Function = new("json-project-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { paths = new[] { "/title", "/description" } }) },
            new() { Function = new("artifact-explode-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { path = "", mode = "arrayItems" }) }
        ];
        var sequences = factory.Services.GetRequiredService<ISourceSequenceService>();
        var input = SourceSequenceService.Inline(schema, "declared/news");
        var request = new SourceSequenceRequest(Owner, ResourceNamespace.Default, calls, input);
        var analysis = await sequences.AnalyzeAsync(request, default);
        Assert.IsNull(analysis.Steps[2].ConfigurationError);
        Assert.AreEqual("", analysis.Steps[2].Collections.Single().DataPath);
        Assert.IsNotNull(analysis.Steps[2].Output!.ArtifactContent);
        var replay = await sequences.ReplayAsync(request, raw, "news-sample", default);
        Assert.IsNull(replay.ErrorCode);
        Assert.AreEqual(2, replay.Values[^1].GetProperty("artifacts").GetArrayLength());
        var source = Source("expanded-news", inputs, Empty);
        source = source with
        {
            Definition = source.Definition with
            {
                Dataset = source.Definition.Dataset! with
                {
                    Transformations = analysis.Calls,
                    Storage = direct ? null : structured?.Reference ?? inputs.Storage,
                    DocumentCollectionUid = structured?.Collection,
                    Lifecycle = direct ? new() { AllowDirect = true } : new() { TimeToLive = TimeSpan.FromHours(1), KeepHistory = true, HistoryRetention = TimeSpan.FromDays(1) }
                }
            }
        };
        Agentstration.ResourceManagement.StoredResource<DataSourceResource> saved;
        try { saved = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(source, default); }
        catch (DataSourceValidationException error)
        {
            Assert.Fail($"Composition failed: {error.Code}; {error.CompositionErrorCode}; {JsonSerializer.Serialize(error.CompositionDiagnostic)}");
            throw;
        }
        var acquisition = await AcquireAsync(client, saved.Value.Name);
        Assert.HasCount(2, acquisition.ExpandedArtifacts!);
        var datasets = factory.Services.GetRequiredService<DataSourceDatasetAcquisitionService>();
        JsonElement records;
        if (direct) records = await datasets.ReadDirectAsync(acquisition, acquisition.DirectResult!.RequestId, default);
        else
        {
            Assert.IsTrue(acquisition.Dataset!.DurablePublication);
            Assert.HasCount(2, acquisition.Manifest!.Artifacts);
            Assert.AreNotEqual(acquisition.Manifest.Artifacts[0].ArtifactId, acquisition.Manifest.Artifacts[1].ArtifactId);
            Assert.IsNotNull(acquisition.PublicationSealedAt);
            var content = await datasets.ReadAsync(acquisition, 0, 65536, default);
            records = JsonSerializer.Deserialize<JsonElement>(Convert.FromBase64String(content.ContentBase64));
            var catalog = factory.Services.GetRequiredService<ArtifactManagementService>();
            var store = factory.Services.GetRequiredService<IArtifactDurableStore>();
            using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(inputs.Context))
                foreach (var output in acquisition.Manifest.Artifacts)
                {
                    var artifact = (await catalog.GetFlowRunArtifactAsync(FlowRunArtifactId.Parse(output.ArtifactId), default))!.Value;
                    Assert.IsNull(artifact.Receipt.Materialization!.Publication!.Records);
                    var bytes = await store.ReadAsync(new(acquisition.WorkspaceId), artifact.Receipt.OpaqueReference, 0, 65536, default);
                    var value = JsonSerializer.Deserialize<JsonElement>(bytes.Span);
                    Assert.AreEqual(JsonValueKind.Object, value.ValueKind);
                    Assert.IsTrue(value.TryGetProperty("title", out _));
                    Assert.IsFalse(value.TryGetProperty("discard", out _));
                    Assert.IsNotNull(artifact.Receipt.DataContract?.Derivation);
                    if (output.ArtifactId == acquisition.Manifest.Artifacts[0].ArtifactId)
                    {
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
            var consumed = await samples.PrepareConsumedAsync(new(new(saved.Value.Name, Owner), acquisition.Name, acquisition.Namespace), default);
            Assert.AreEqual(2, consumed.Value!.Value.GetProperty("artifacts").GetArrayLength());
            Assert.AreEqual("object", consumed.Contract!.ArtifactContent!.Content.GetProperty("type").GetString());
        }
        var consumedArtifacts = DataSourceDatasetContent.Artifacts(acquisition, records);
        Assert.HasCount(2, consumedArtifacts);
        Assert.IsTrue(consumedArtifacts.All(artifact => artifact.RecordContract is null));
        Assert.IsFalse(records[0].TryGetProperty("description", out _));
        Assert.IsFalse(records[0].TryGetProperty("discard", out _));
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
                DataSources = [new() { Name = "news", DataSource = new(saved.Value.Name, Owner) }]
            }
        }, default);
        var knowledgeId = new KnowledgeSourceId(knowledge.Value.Name, ScopeRef: Owner);
        var projected = await factory.Services.GetRequiredService<KnowledgeProjectionService>().StartAsync(knowledgeId, new(), default);
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, projected.Value.State, projected.Value.ErrorCode);
        var snapshot = (await factory.Services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(knowledgeId, default))!.Snapshot;
        Assert.HasCount(2, snapshot.Artifacts);
    }
}
