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
        var converter = await RssTransformationTestData.CreateAsync(factory.Services, Owner);
        var names = new[] { converter.Name, "json-explode-builtin", "json-project-builtin", "artifact-explode-builtin" };
        JsonElement[] parameters = [Empty, JsonSerializer.SerializeToElement(new { path = "/items" }),
            JsonSerializer.SerializeToElement(new { paths = new[] { "/title", "/link" } }), JsonSerializer.SerializeToElement(new { path = "" })];
        var input = JsonSerializer.SerializeToElement(new { type = "string" });
        var nodes = new List<FlowStepDefinition> { new InputFlowStepDefinition { Name = "input", Schema = input } };
        var transitions = new List<FlowTransitionDefinition>();
        var previous = "input";
        for (var index = 0; index < names.Length; index++)
        {
            var name = "transform-" + index;
            nodes.Add(new TransformFlowStepDefinition
            {
                Name = name,
                Mode = "Content",
                Function = new(names[index], "1.0.0", Owner),
                FunctionParameters = parameters[index],
                Mapping = JsonSerializer.SerializeToElement("${transition.output}")
            });
            transitions.Add(new(previous + "-next", previous, "completed", name));
            previous = name;
        }
        nodes.Add(new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success, OutputMapping = JsonSerializer.SerializeToElement("${transition.output}") });
        transitions.Add(new(previous + "-next", previous, "completed", "completed"));
        var graph = new FlowGraphDefinition { ContentTransformation = true, EntryStep = "input", InputSchema = input, Steps = nodes, Transitions = transitions };
        using (var denied = await client.PostAsJsonAsync("/api/flows/content-contracts", new FlowContentAnalysisRequest(ResourceScopeRef.Workspace(Guid.NewGuid()), ResourceNamespace.Default, graph)))
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var accepted = await client.PostAsJsonAsync("/api/flows/content-contracts", new FlowContentAnalysisRequest(Owner, ResourceNamespace.Default, graph)))
            Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        var analysis = await factory.Services.GetRequiredService<FlowContentContractService>().AnalyzeAsync(new(Owner, ResourceNamespace.Default, graph), default);
        Assert.AreEqual(SequenceCompatibility.Undetermined, analysis.Functions["transform-0"].Compatibility, "A declared string is not proof of the required XML structure.");
        Assert.AreEqual("/items", analysis.Functions["transform-1"].Collections.Single().DataPath);
        Assert.AreEqual("rss-2-0-json", analysis.Functions["transform-1"].Output!.Derivation!.InputSchema!.Name);
        Assert.AreEqual("/properties/items/items", analysis.Functions["transform-1"].Output!.Derivation!.InputSchema!.SchemaPath);
        Assert.HasCount(2, analysis.Functions["transform-2"].Output!.Content.GetProperty("properties").GetProperty("value").GetProperty("items").GetProperty("properties").EnumerateObject());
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

        var drafts = factory.Services.GetRequiredService<FlowDraftService>();
        var draft = await drafts.CreateExactAsync(new(fixture.Context.WorkspaceId), Owner,
            new("rss-content-flow", "RSS content Flow", null, null, "EmptyFlow") { Transformation = new(input, ArtifactTransformContracts.Manifest) }, default);
        Assert.AreEqual("string", draft.Value.Definition.ResolveInputSchema()!.Value.GetProperty("type").GetString());
        draft = await drafts.SaveExactAsync(new(fixture.Context.WorkspaceId), Owner, draft.Value.FlowId,
            new(draft.Value.DisplayName, null, draft.Value.Tags, graph, "test"), draft.ETag, default);
        var published = await drafts.PublishExactAsync(new(fixture.Context.WorkspaceId), Owner, draft.Value.FlowId, "1.0.0", null, true, default);
        Assert.IsNotNull(published.Value.SchemaBindings!["$.content.outputs[completed]"].ArtifactContent);
        FlowCompositionCall[] calls = [new() { Flow = new(draft.Value.FlowId.Value, FlowCallVersionStrategy.Exact, "1.0.0", ResourceNamespace.Default, Owner) }];
        var sequence = factory.Services.GetRequiredService<ISourceSequenceService>();
        var request = new SourceSequenceRequest(Owner, ResourceNamespace.Default, calls, SourceSequenceService.Inline(transport, "operation.response"), true);
        var replay = await sequence.ReplayAsync(request, raw, "rss-content-sample", default);
        Assert.IsNull(replay.ErrorCode);
        var invalidConfiguration = await sequence.ReplayAsync(request with { Calls = [calls[0] with { Parameters = JsonSerializer.SerializeToElement(new { unused = true }) }] }, raw, "invalid-content-configuration", default);
        Assert.AreEqual("flow_composition_parameters_invalid", invalidConfiguration.ErrorCode);

        Assert.HasCount(2, replay.Values);
        Assert.AreEqual(2, replay.Values[1].GetProperty("artifacts").GetArrayLength());
        Assert.HasCount(0, await factory.Services.GetRequiredService<DataSourceAcquisitionService>().ListAsync(null, null, null, default));
        var item = RssTransformationTestData.Json("""{"type":"object","properties":{"title":{"type":"string"},"link":{"type":"string"}},"required":["title","link"]}""");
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
                Assert.HasCount(2, value.EnumerateObject());
                Assert.IsTrue(value.GetProperty("title").GetString()!.StartsWith("Item ", StringComparison.Ordinal));
                Assert.IsNotNull(artifact.Receipt.DataContract?.Derivation);
            }
    }
}
