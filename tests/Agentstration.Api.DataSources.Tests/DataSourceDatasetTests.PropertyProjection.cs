using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Functions.Builtins;
using Agentstration.Functions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task DisabledCallsNeverResolveAndProjectedRecordsMatchPreviewProductionAndKnowledgeInputs()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var item = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"title":{"type":"string"},"description":{"type":"string"},"discard":{"type":"integer"}},"required":["title"]}""");
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { items = new { type = "array", items = item } }, required = new[] { "items" } });
        var raw = JsonSerializer.Deserialize<JsonElement>("""{"items":[{"title":"first","discard":1},{"title":"second","description":"optional","discard":2}]}""");
        var fixture = await PrepareAsync(factory.Services, emptyInput: true, operationResult: raw, declareAcquisitionOutput: false, operationOutputSchema: schema);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var itemBinding = new SchemaBinding { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = item } };
        FlowCompositionCall[] calls =
        [
            new() { Disabled = true, Function = new("does-not-exist", "1.0.0", Owner) },
            new() { Function = new("json-explode-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { path = "/items", itemSchema = itemBinding }, JsonSerializerOptions.Web) },
            new() { Function = new("json-project-builtin", "1.0.0", Owner), Parameters = JsonSerializer.SerializeToElement(new { paths = new[] { "/title", "/description" } }) }
        ];
        var sequences = factory.Services.GetRequiredService<ISourceSequenceService>();
        var input = new SchemaBindingSnapshot("declared/operation", SchemaFormatIds.JsonSchema, null, schema, JsonSchemaSelection.DefinitionHash(SchemaFormatIds.JsonSchema, null, schema));
        var request = new SourceSequenceRequest(Owner, ResourceNamespace.Default, calls, input);
        var incomplete = await sequences.AnalyzeAsync(request with { Calls = [calls[1] with { Parameters = Empty }] }, default);
        Assert.IsNotNull(incomplete.Steps[0].ConfigurationError);
        Assert.IsNull(incomplete.Steps[0].Output);
        var root = await sequences.AnalyzeAsync(request with
        {
            Input = input with { Content = schema.GetProperty("properties").GetProperty("items") },
            Calls = [calls[1] with { Parameters = JsonSerializer.SerializeToElement(new { path = "", itemSchema = itemBinding }, JsonSerializerOptions.Web) }]
        }, default);
        Assert.IsNull(root.Steps[0].ConfigurationError);
        Assert.IsNotNull(root.Steps[0].Output);
        var malformed = await sequences.AnalyzeAsync(request with { Calls = [calls[2] with { Parameters = JsonSerializer.SerializeToElement(new { target = true, paths = new[] { "/items" } }) }] }, default);
        Assert.IsNotNull(malformed.Steps[0].ConfigurationError);
        var analysis = await sequences.AnalyzeAsync(request, default);
        Assert.IsTrue(analysis.Steps[0].Disabled);
        Assert.HasCount(3, analysis.Steps[2].ProjectionProperties);
        var bypassed = await sequences.AnalyzeAsync(request with { Calls = [calls[0], calls[1], calls[2] with { Disabled = true }] }, default);
        Assert.IsTrue(bypassed.Steps[2].Disabled);
        Assert.HasCount(3, bypassed.Steps[2].ProjectionProperties);
        Assert.AreEqual(bypassed.Steps[2].Input, bypassed.Steps[2].Output);
        calls[2] = calls[2] with { DerivedProjectionInputHash = JsonProjectionContracts.InputIdentityHash(analysis.Steps[2].Input!) };
        var replay = await sequences.ReplayAsync(request with { Calls = calls }, raw, "captured-once", default);
        Assert.IsNull(replay.ErrorCode);
        Assert.IsTrue(JsonElement.DeepEquals(raw, replay.Values[1]));
        var projected = JsonRecordProjection.Parse(replay.Values[3])!;
        Assert.AreEqual(2, projected.Value.GetArrayLength());
        Assert.IsFalse(projected.Value[0].TryGetProperty("discard", out _));
        Assert.IsFalse(projected.Value[0].TryGetProperty("description", out _));
        var desired = Source("projected-properties", fixture, Empty);
        desired = desired with { Definition = desired.Definition with { Dataset = desired.Definition.Dataset! with { Transformations = calls } } };
        var saved = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired, default);
        var resolved = await factory.Services.GetRequiredService<DataSourceDatasetCompositionService>().ResolveAsync(saved.Value, Owner, default);
        Assert.IsTrue(resolved.Composition!.Receipt!.Bindings["transformations"][0].Disabled);
        using var client = factory.CreateClient(); SelectConsoleContext(client, Owner);
        var acquisition = await AcquireAsync(client, saved.Value.Name);
        var content = await factory.Services.GetRequiredService<DataSourceDatasetAcquisitionService>().ReadAsync(acquisition, 0, 65536, default);
        var published = JsonSerializer.Deserialize<JsonElement>(Convert.FromBase64String(content.ContentBase64));
        Assert.IsTrue(JsonElement.DeepEquals(projected.Value, published));
        Assert.IsNotNull(acquisition.RecordContract!.Derivation);

        var samples = factory.Services.GetRequiredService<SourceSampleService>();
        var consumed = await samples.PrepareConsumedAsync(new(new(saved.Value.Name, Owner), acquisition.Name, acquisition.Namespace), default);
        Assert.IsNotNull(consumed.Contract!.ArtifactContent);
        var bindingCall = new FlowCompositionCall
        {
            Function = new("json-project-builtin", "1.0.0", Owner),
            Parameters = JsonSerializer.SerializeToElement(new
            {
                paths = new[] { "/title" },
                target = "contents",
                inputSchema = new SchemaBinding { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = consumed.Contract.ArtifactContent.Content } }
            }, JsonSerializerOptions.Web),
            DerivedProjectionInputHash = JsonProjectionContracts.InputIdentityHash(consumed.Contract)
        };
        var knowledge = new KnowledgeSourceProperties
        {
            DisplayName = "Projected preview",
            ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
            DataSources = [new() { Name = "news", DataSource = new(saved.Value.Name, Owner), Transformations = [bindingCall] }]
        };
        var prepared = await factory.Services.GetRequiredService<KnowledgePreviewService>().PrepareAsync(new(ResourceNamespace.Default, knowledge,
            new Dictionary<string, string> { ["news"] = consumed.Id }), default);
        Assert.IsNotNull(prepared.Sample.Contract!.ArtifactContent);
        var entry = prepared.Sample.Value!.Value.GetProperty("artifacts")[0];
        var items = JsonSerializer.Deserialize<JsonElement>(Convert.FromBase64String(entry.GetProperty("contentBase64").GetString()!));
        Assert.AreEqual("first", items[0].GetProperty("title").GetString());
        Assert.HasCount(1, items[1].EnumerateObject());
        var global = await sequences.ReplayAsync(new(Owner, ResourceNamespace.Default,
            [bindingCall with { Disabled = true }, bindingCall with { DerivedProjectionInputHash = JsonProjectionContracts.InputIdentityHash(prepared.Sample.Contract) }], prepared.Sample.Contract), prepared.Sample.Value.Value, prepared.Sample.Id, default);
        Assert.IsNull(global.ErrorCode);
        Assert.IsTrue(JsonElement.DeepEquals(global.Values[0], global.Values[1]));
        var bypassDefinition = desired with
        {
            Metadata = desired.Metadata with { Name = "disabled-only" },
            Definition = desired.Definition with
            {
                Dataset = desired.Definition.Dataset! with
                {
                    Transformations = [calls[0]],
                    Acquisition = desired.Definition.Dataset.Acquisition with
                    { OutputSchemaBinding = new SchemaBinding { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = schema } } }
                }
            }
        };
        var bypassSource = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(bypassDefinition, default);
        var bypassResolved = await factory.Services.GetRequiredService<DataSourceDatasetCompositionService>().ResolveAsync(bypassSource.Value, Owner, default);
        Assert.IsTrue(bypassResolved.DurablePublication);
        Assert.AreEqual("2.0.0", bypassResolved.Composition!.Orchestration.Version);
        Assert.AreEqual(bypassSource.Value.Definition.Dataset!.Acquisition.OutputSchemaSnapshot!.DefinitionHash, bypassResolved.OutputSchemaSnapshot!.DefinitionHash);
        var bypassAcquisition = await AcquireAsync(client, bypassSource.Value.Name);
        Assert.IsTrue(JsonElement.DeepEquals(schema, bypassAcquisition.RecordContract!.Schema!.Value));
        var boundary = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => factory.Services.GetRequiredService<IFlowCompositionResolver>().ResolveAsync(
            Owner, ResourceNamespace.Default, new("data-source-orchestration-builtin", FlowCallVersionStrategy.Exact, "1.0.0", ScopeRef: Owner),
            new Dictionary<string, IReadOnlyList<FlowCompositionCall>>
            { ["acquisition"] = [new() { Disabled = true, PassInputDirectly = true, Flow = new("unavailable", ScopeRef: Owner) }] }, default));
        Assert.AreEqual("flow_composition_binding_required", boundary.Code);
        var enabled = calls.Select((call, index) => index == 0 ? call with { Disabled = false } : call).ToArray();
        var rejected = await sequences.AnalyzeAsync(request with { Calls = enabled }, default);
        Assert.IsTrue(rejected.Steps[0].Unavailable);
        Assert.IsFalse(rejected.Steps[0].Disabled);
    }
}
