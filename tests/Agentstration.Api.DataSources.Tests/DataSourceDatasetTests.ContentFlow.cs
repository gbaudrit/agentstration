using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Artifacts;
using Agentstration.Artifacts.Contracts;
using Agentstration.DataSources;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Functions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Declarative;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task RssContentFlowReceivesTheAcquiredStringAndPublishesOneStructuredArtifactPerProjectedItem()
    {
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var transport = RssTransformationTestData.Json("""{"type":"object","properties":{"mediaType":{"type":"string"},"content":{"type":"string"}},"required":["mediaType","content"],"additionalProperties":false}""");
        var raw = JsonSerializer.SerializeToElement(new { mediaType = "application/rss+xml", content = RssTransformationTestData.Feed(2) });
        var fixture = await PrepareAsync(factory.Services, emptyInput: true, operationResult: raw, declareAcquisitionOutput: false, operationOutputSchema: transport);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        _ = await RssTransformationTestData.CreateAsync(factory.Services, Owner);
        var document = RssTransformationTestData.Flow;
        var declaration = Agentstration.ResourceManagement.ResourceManifestSerializer.FromJson<DeclarativeResourceEnvelope<DeclarativeFlowDefinition>>(
            JsonSerializer.Serialize(document, JsonSerializerOptions.Web)).Definition;
        var graph = declaration.Graph!;
        var input = graph.InputSchema!.Value;
        Assert.AreEqual("string", input.GetProperty("type").GetString());
        using (var denied = await client.PostAsJsonAsync("/api/flows/content-contracts", new FlowContentAnalysisRequest(ResourceScopeRef.Workspace(Guid.NewGuid()), ResourceNamespace.Default, graph)))
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var accepted = await client.PostAsJsonAsync("/api/flows/content-contracts", new FlowContentAnalysisRequest(Owner, ResourceNamespace.Default, graph)))
            Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        var analysis = await factory.Services.GetRequiredService<FlowContentContractService>().AnalyzeAsync(new(Owner, ResourceNamespace.Default, graph), default);
        Assert.AreEqual(SequenceCompatibility.Undetermined, analysis.Functions["transform-0"].Compatibility, "A declared string is not proof of the required XML structure.");
        Assert.AreEqual("/items", analysis.Functions["transform-1"].Collections.Single().DataPath);
        Assert.AreEqual("rss-2-0-json", analysis.Functions["transform-1"].Output!.Derivation!.InputSchema!.Name);
        Assert.AreEqual("/properties/items/items", analysis.Functions["transform-1"].Output!.Derivation!.InputSchema!.SchemaPath);
        Assert.HasCount(4, analysis.Functions["transform-2"].Output!.Content.GetProperty("properties").GetProperty("value").GetProperty("items").GetProperty("properties").EnumerateObject());
        Assert.IsNotNull(analysis.Outputs["completed"].ArtifactContent);
        // A node explicitly connected to root input must not inherit the preceding JSON contract.
        var rootMapped = graph with
        {
            Steps = graph.Steps.Select(step => step is TransformFlowStepDefinition { Name: "transform-1" } transform
            ? transform with { Mapping = JsonSerializer.SerializeToElement("${input}") } : step).ToArray()
        };
        var rootAnalysis = await factory.Services.GetRequiredService<FlowContentContractService>().AnalyzeAsync(new(Owner, ResourceNamespace.Default, rootMapped), default);
        Assert.AreEqual("string", rootAnalysis.Functions["transform-1"].Input!.Content.GetProperty("type").GetString());
        Assert.HasCount(0, rootAnalysis.Functions["transform-1"].Collections);
        Assert.AreEqual(SequenceCompatibility.Undetermined, rootAnalysis.Functions["transform-1"].Compatibility);
        // Different declarations joining a node require an explicit choice, never an inferred contract.
        var ambiguous = graph with { Transitions = [.. graph.Transitions, new("root-to-project", "input", "completed", "transform-2")] };
        var ambiguousAnalysis = await factory.Services.GetRequiredService<FlowContentContractService>().AnalyzeAsync(new(Owner, ResourceNamespace.Default, ambiguous), default);
        Assert.IsNull(ambiguousAnalysis.Functions["transform-2"].Input);
        Assert.AreEqual(SequenceCompatibility.Undetermined, ambiguousAnalysis.Functions["transform-2"].Compatibility);

        var handler = factory.Services.GetServices<IBootstrapResourceHandler>().Single(value => value.Kind == "Flow");
        var operation = RssTransformationTestData.Operation(Owner);
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await handler.PlanAsync(document, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(document, operation, default));
        var flows = factory.Services.GetRequiredService<FlowService>();
        var flowId = new FlowId(document.Metadata.Name, ResourceNamespace.Default);
        var published = (await flows.GetVersionExactAsync(Owner, flowId, "1.0.0", default))!;
        Assert.IsNotNull(published.Value.SchemaBindings!["$.content.outputs[completed]"].ArtifactContent);
        Assert.AreEqual(BootstrapResourceDisposition.Skip, (await handler.PlanAsync(document, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(document, operation, default));
        Assert.AreEqual(published.Value.DefinitionHash, (await flows.GetVersionExactAsync(Owner, flowId, "1.0.0", default))!.Value.DefinitionHash);
        FlowCompositionCall[] calls = [new() { Flow = new(flowId.Value, FlowCallVersionStrategy.Exact, "1.0.0", ResourceNamespace.Default, Owner) }];
        using (var draftResponse = await client.PostAsJsonAsync($"/api/flows/{flowId.Value}/versions/1.0.0/draft?scopeRef=%2Finstance", new { }))
            Assert.AreEqual(HttpStatusCode.OK, draftResponse.StatusCode, await draftResponse.Content.ReadAsStringAsync());
        using (var draftRunResponse = await client.PostAsJsonAsync($"/api/flows/{flowId.Value}/draft/runs?scopeRef=%2Finstance", new { input = raw.GetProperty("content"), persistToolArguments = true, persistToolResponses = true }))
        {
            Assert.AreEqual(HttpStatusCode.Accepted, draftRunResponse.StatusCode, await draftRunResponse.Content.ReadAsStringAsync());
            var draftRun = (await draftRunResponse.Content.ReadFromJsonAsync<FlowRun>())!;
            Assert.AreEqual(JsonValueKind.String, draftRun.Input.ValueKind);
            Assert.IsTrue(draftRun.PersistToolArguments);
            Assert.IsTrue(draftRun.PersistToolResponses);
            Assert.AreEqual(draftRun.DefinitionSnapshot.DefinitionHash, draftRun.DefinitionHash);
            Assert.HasCount(4, draftRun.DefinitionSnapshot.Graph!.Steps.OfType<ToolFlowStepDefinition>().Where(step => step.FunctionBinding is not null));
            Assert.IsNotNull(draftRun.DefinitionSnapshot.SchemaBindings!["$.content.outputs[completed]"].ArtifactContent);
        }
        var sequence = factory.Services.GetRequiredService<ISourceSequenceService>();
        var request = new SourceSequenceRequest(Owner, ResourceNamespace.Default, calls, SourceSequenceService.Inline(transport, "operation.response"), true);
        var replay = await sequence.ReplayAsync(request, raw, "rss-content-sample", default);
        Assert.IsNull(replay.ErrorCode);
        var invalidConfiguration = await sequence.ReplayAsync(request with { Calls = [calls[0] with { Parameters = JsonSerializer.SerializeToElement(new { unused = true }) }] }, raw, "invalid-content-configuration", default);
        Assert.AreEqual("flow_composition_parameters_invalid", invalidConfiguration.ErrorCode);

        Assert.HasCount(2, replay.Values);
        Assert.AreEqual(2, replay.Values[1].GetProperty("artifacts").GetArrayLength());
        Assert.HasCount(0, await factory.Services.GetRequiredService<DataSourceAcquisitionService>().ListAsync(null, null, null, default));
        var item = RssTransformationTestData.Json("""{"type":"object","properties":{"title":{"type":"string"},"link":{"type":"string"},"description":{"type":"string"},"publishedAt":{"type":"string"}},"required":["title","link"]}""");
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, false, item);
        var source = Source("rss-source", fixture, Empty);
        source = source with
        {
            Definition = source.Definition with
            {
                Dataset = source.Definition.Dataset! with
                { Transformations = calls, Storage = storage.Reference, DocumentCollectionUid = storage.Collection }
            }
        };
        var saved = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(source, default);
        var acquired = await AcquireAsync(client, saved.Value.Name);
        Assert.HasCount(2, acquired.Manifest!.Artifacts);
        Assert.HasCount(2, acquired.ExpandedArtifacts!);
        Assert.AreEqual(FlowCompositionFunctionInputSource.AcquisitionContent, acquired.Dataset!.Composition!.Receipt!.Bindings["transformations"][0].FunctionInputSource);
        Assert.IsNotNull(acquired.PublicationSealedAt);
        var catalog = factory.Services.GetRequiredService<ArtifactManagementService>();
        var contentStore = factory.Services.GetRequiredService<IArtifactDurableStore>();
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(fixture.Context))
            foreach (var output in acquired.Manifest.Artifacts)
            {
                var artifact = (await catalog.GetFlowRunArtifactAsync(FlowRunArtifactId.Parse(output.ArtifactId), default))!.Value;
                var bytes = await contentStore.ReadAsync(new(acquired.WorkspaceId), artifact.Receipt.OpaqueReference, 0, 65536, default);
                var value = JsonSerializer.Deserialize<JsonElement>(bytes.Span);
                Assert.HasCount(4, value.EnumerateObject());
                Assert.IsTrue(value.GetProperty("title").GetString()!.StartsWith("Item ", StringComparison.Ordinal));
                Assert.IsNotNull(artifact.Receipt.DataContract?.Derivation);
            }
    }
}
