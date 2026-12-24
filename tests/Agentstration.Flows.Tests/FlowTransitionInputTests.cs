using System.Text.Json;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Flows.Tests;

[TestClass]
public sealed class FlowTransitionInputTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonElement BodySchema = JsonSerializer.SerializeToElement(new { type = "string" });
    private static readonly FlowGraphValidator Validator = new(Mock.Of<IFlowResourceReferenceResolver>());

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task PortsSurviveSourceRoundTripsAndResolveInTheirExecutionRegion(bool explicitPorts, bool artifacts)
    {
        var graph = Graph(explicitPorts, artifacts);
        var json = JsonSerializer.Serialize(graph, JsonOptions);
        var yaml = FlowDraftService.ToYaml(graph);
        Assert.AreEqual(explicitPorts, json.Contains("targetInput", StringComparison.Ordinal));
        Assert.AreEqual(explicitPorts, yaml.Contains("targetInput", StringComparison.Ordinal));

        var drafts = new FlowDraftService(Mock.Of<IFlowRepository>(), null!, Validator, TimeProvider.System);
        foreach (var restored in new[] { drafts.ParseSource(json, "json"), drafts.ParseSource(yaml, "yaml") })
        {
            Assert.AreEqual(FlowDefinitionHash.Compute(graph), FlowDefinitionHash.Compute(restored));
            var validation = await Validator.ValidateAsync(restored, new(false), default);
            Assert.IsTrue(validation.IsValid, string.Join("; ", validation.Issues.Select(issue => issue.Message)));
            var owner = restored.Steps.Single(step => step.Name == "loop");
            Assert.AreEqual("input", FlowProcessGraph.ResolveTargetInput(restored, restored.Transitions.Single(edge => edge.Id == "start")));
            Assert.AreEqual("result", FlowProcessGraph.ResolveTargetInput(restored, restored.Transitions.Single(edge => edge.Id == "return")));
            Assert.AreEqual("start", FlowProcessGraph.ActivationInputs(restored, owner).Single().Id);
            CollectionAssert.AreEqual(new[] { "start", "done", "failed" }, FlowProcessGraph.ExecutionTransitions(restored).Select(edge => edge.Id).ToArray());

            var originalHash = FlowDefinitionHash.Compute(restored);
            var body = FlowProcessGraph.Extract(restored, owner);
            Assert.AreEqual(originalHash, FlowDefinitionHash.Compute(restored));
            Assert.AreEqual(explicitPorts ? "result" : null, restored.Transitions.Single(edge => edge.Id == "return").TargetInput);
            var resultStep = body.Steps.OfType<OutputFlowStepDefinition>().Single();
            var returnEdge = body.Transitions.Single(edge => edge.Id == "return");
            Assert.AreEqual(resultStep.Name, returnEdge.ToStep);
            Assert.AreEqual("input", FlowProcessGraph.ResolveTargetInput(body, returnEdge));
            Assert.AreEqual("${transition.output}", resultStep.OutputMapping?.GetString());
            var resultSchema = body.ResolveOutputSchema(resultStep, out var ambiguous);
            Assert.IsFalse(ambiguous);
            Assert.IsTrue(JsonElement.DeepEquals(BodySchema, resultSchema!.Value));
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(false)]
    [DataRow(true)]
    public void ProcessExtractionOnlyRebindsTheDestinationOfAConditionalReturn(bool explicitPorts)
    {
        var graph = Graph(explicitPorts, artifacts: false);
        var returned = graph.Transitions.Single(edge => edge.Id == "return") with
        {
            Condition = "${transition.output.accepted}",
            Priority = 3
        };
        graph = graph with { Transitions = graph.Transitions.Select(edge => edge.Id == returned.Id ? returned : edge).ToArray() };
        var body = FlowProcessGraph.Extract(graph, graph.Steps.Single(step => step.Name == "loop"));
        var result = body.Steps.OfType<OutputFlowStepDefinition>().Single();
        Assert.AreEqual(returned with { ToStep = result.Name, TargetInput = null }, body.Transitions.Single(edge => edge.Id == returned.Id));
        Assert.AreEqual("${transition.output}", result.OutputMapping?.GetString());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void MissingPortPreservesTheHistoricalGraphBytesAndHash()
    {
        const string legacy = """{"entryStep":"input","inputSchema":null,"inputSchemaBinding":null,"steps":[],"transitions":[{"id":"start","fromStep":"input","event":"completed","toStep":"loop","condition":null,"priority":null}],"outputSchema":null,"outputSchemaBinding":null,"designer":{"nodePositions":{},"preferredLayout":"Horizontal","viewport":null}}""";
        var restored = JsonSerializer.Deserialize<FlowGraphDefinition>(legacy, JsonOptions)!;
        Assert.AreEqual(legacy, JsonSerializer.Serialize(restored, JsonOptions));
        Assert.AreEqual("27641b91455afbddaeea3d080a62bec3b43f3ad7ce1f21676a86ce10714e59ca", FlowDefinitionHash.Compute(restored));
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("start", "result", "transition_target_input_region_invalid")]
    [DataRow("return", "input", "transition_target_input_region_invalid")]
    [DataRow("return", "RESULT", "transition_target_input_unknown")]
    [DataRow("return", "", "transition_target_input_unknown")]
    [DataRow("body", "result", "transition_target_input_unknown")]
    public async Task ValidationIdentifiesInvalidTargetInput(string edgeId, string target, string code)
    {
        var graph = Graph(explicitPorts: true, artifacts: false);
        graph = graph with { Transitions = graph.Transitions.Select(edge => edge.Id == edgeId ? edge with { TargetInput = target } : edge).ToArray() };
        var validation = await Validator.ValidateAsync(graph, new(false), default);

        Assert.IsFalse(validation.IsValid);
        var problem = validation.Issues.Single(issue => issue.Code == code);
        Assert.AreEqual(edgeId, problem.TransitionId);
        Assert.AreEqual("targetInput", problem.PropertyPath);
    }

    private static FlowGraphDefinition Graph(bool explicitPorts, bool artifacts)
    {
        FlowStepDefinition owner = artifacts
            ? new ForeachArtifactsFlowStepDefinition { Name = "loop" }
            : new ForeachFlowStepDefinition { Name = "loop" };
        return new()
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                owner,
                new TransformFlowStepDefinition { Name = "item", Schema = BodySchema },
                new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success },
                new OutputFlowStepDefinition { Name = "error", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("start", "input", "completed", "loop") { TargetInput = explicitPorts ? "input" : null },
                new("body", "loop", "process", "item") { TargetInput = explicitPorts ? "input" : null },
                new("return", "item", "completed", "loop") { TargetInput = explicitPorts ? "result" : null },
                new("done", "loop", "completed", "completed"),
                new("failed", "loop", "error", "error")
            ]
        };
    }
}
