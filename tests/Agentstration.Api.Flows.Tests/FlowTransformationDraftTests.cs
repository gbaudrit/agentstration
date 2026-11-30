using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Functions.Builtins;
using Agentstration.Resources;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task TransformationDraftCreatesAndPublishesTheDirectContentContractInItsOwnerScope()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var drafts = new FlowDraftService(fixture.Repository, fixture.Service, new FlowGraphValidator(new ExistingResourceResolver()), TimeProvider.System);
        var value = JsonSerializer.SerializeToElement(new { type = "object", properties = new { artifacts = new { type = "array" } }, required = new[] { "artifacts" }, additionalProperties = false });
        var draft = await drafts.CreateExactAsync(TestScope.WorkspaceId, ResourceScopeRef.Instance,
            new CreateFlowDraftCommand("created-transformation", "Created transformation", null, null, "EmptyFlow")
            { Transformation = new(value, value) }, default);
        Assert.AreEqual(ResourceScopeRef.Instance, draft.Value.ScopeRef);
        var graph = draft.Value.Definition;
        Assert.IsTrue(JsonElement.DeepEquals(value, graph.InputSchema!.Value));
        Assert.IsTrue(JsonElement.DeepEquals(value, graph.OutputSchema!.Value));
        Assert.IsFalse(graph.InputSchema.Value.GetProperty("properties").TryGetProperty("parameters", out _));
        Assert.AreEqual("${input}", graph.Steps.OfType<TransformFlowStepDefinition>().Single().Mapping?.GetString());
        Assert.HasCount(0, graph.Steps.OfType<AgentFlowStepDefinition>().ToArray());
        Assert.IsNull(await fixture.Repository.GetDraftExactAsync(TestScope.WorkspaceId, TestScope.ScopeRef, new("created-transformation"), default));
        var published = await drafts.PublishExactAsync(TestScope.WorkspaceId, ResourceScopeRef.Instance, new("created-transformation"), "1.0.0", null, true, default);
        var publishedGraph = published.Value.Graph!;
        Assert.IsTrue(JsonElement.DeepEquals(graph.InputSchema.Value, publishedGraph.ResolveInputSchema()!.Value));
        Assert.AreEqual("${transition.output}", publishedGraph.Steps.OfType<OutputFlowStepDefinition>().Single(step => step.Outcome == FlowOutputOutcome.Success).OutputMapping?.GetString());
    }

    [TestMethod]
    [DataRow("empty")]
    [DataRow("nullable-value")]
    [DataRow("derived-records")]
    [DataRow("literal-value-parameters")]
    public async Task TransformationDraftPreservesAndPublishesUnconstrainedAndDerivedContracts(string profile)
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var drafts = new FlowDraftService(fixture.Repository, fixture.Service, new FlowGraphValidator(new ExistingResourceResolver()), TimeProvider.System);
        var schema = profile switch
        {
            "empty" => JsonSerializer.SerializeToElement(new { }),
            "literal-value-parameters" => JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"value":{"type":"string"},"parameters":{"type":"boolean"}},"required":["value","parameters"]}"""),
            "nullable-value" => JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"title":{"type":["string","null"]}}}"""),
            _ => Agentstration.Functions.Builtins.JsonProjectionContracts.Records(JsonSerializer.Deserialize<JsonElement>(
                """{"type":"object","properties":{"title":{"type":["string","null"]}},"required":["title"]}"""))
        };
        var name = "transformation-" + profile;
        var draft = await drafts.CreateExactAsync(TestScope.WorkspaceId, TestScope.ScopeRef,
            new CreateFlowDraftCommand(name, name, null, null, "EmptyFlow") { Transformation = new(schema, schema) }, default);
        Assert.IsTrue(JsonElement.DeepEquals(schema, draft.Value.Definition.InputSchema!.Value));
        Assert.IsTrue(JsonElement.DeepEquals(schema, draft.Value.Definition.OutputSchema!.Value));
        var published = await drafts.PublishExactAsync(TestScope.WorkspaceId, TestScope.ScopeRef, new(name), "1.0.0", null, true, default);
        Assert.IsTrue(JsonElement.DeepEquals(schema, published.Value.Graph!.OutputSchema!.Value));
        if (profile != "empty")
        {
            var seed = CompositionChild();
            seed = seed with
            {
                OutputSchema = schema,
                Steps = seed.Steps.Select(step => step is OutputFlowStepDefinition output ? output with { Schema = schema } : step).ToArray()
            };
            await CreatePublishedGraphAsync(fixture, "typed-seed", seed);
            var parent = await CreatePublishedGraphAsync(fixture, "created-flow-parent", CompositionTemplate());
            var template = (await fixture.Service.GetVersionAsync(TestScope.WorkspaceId, parent.Value.Id, "1.0.0", default))!.Value;
            var composed = await new FlowCompositionService(fixture.Service).ResolveAsync(template,
                new Dictionary<string, IReadOnlyList<FlowCompositionCall>>
                {
                    ["prepare"] = [new() { Flow = new("typed-seed"), Parameters = JsonSerializer.SerializeToElement(new { label = "literal" }) },
                        new() { Flow = new(name, FlowCallVersionStrategy.Exact, "1.0.0", ResourceNamespace.Default, TestScope.ScopeRef) }]
                }, TestScope.AccessScopeRef, default);
            Assert.HasCount(2, composed.Receipt!.Bindings["prepare"]);
        }
    }

    [TestMethod]
    [DataRow("{\"type\":\"object\",\"oneOf\":[]}")]
    [DataRow("{\"type\":\"invalid\"}")]
    public async Task InvalidTransformationContractsCreateNeitherResourceNorDraft(string schema)
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var drafts = new FlowDraftService(fixture.Repository, fixture.Service, new FlowGraphValidator(new ExistingResourceResolver()), TimeProvider.System);
        using var invalid = JsonDocument.Parse(schema);
        var value = JsonSerializer.SerializeToElement(new { type = "object" });
        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => drafts.CreateAsync(TestScope.WorkspaceId,
            new CreateFlowDraftCommand("invalid-transformation", "Invalid transformation", null, null, "EmptyFlow")
            { Transformation = new(value, invalid.RootElement) }, default));
        Assert.AreEqual("flow_transformation_contract_invalid", error.Code);
        Assert.IsNull(await fixture.Repository.GetExactAsync(TestScope.ScopeRef, new("invalid-transformation"), default));
        Assert.IsNull(await fixture.Repository.GetDraftExactAsync(TestScope.WorkspaceId, TestScope.ScopeRef, new("invalid-transformation"), default));
    }
}
