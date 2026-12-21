using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Functions.Contracts;
using Agentstration.Schemas.Contracts;
using Agentstration.Web.FlowDesigner.Backend;

namespace Agentstration.Web.FlowDesigner.Tests;

[TestClass]
public sealed class FlowContentContractTests
{
    [TestMethod]
    public void ContentInspectionKeepsLiteralBusinessFieldsAndShowsLogicalRecordAndArtifactContracts()
    {
        var item = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"value":{"type":"string"},"parameters":{"type":"boolean"}}}""");
        var literal = new SchemaBindingSnapshot("declared", "json-schema", null, item, "literal");
        Assert.IsTrue(JsonElement.DeepEquals(item, FunctionContentContractView.Schema(literal)!.Value));
        var records = literal with { Content = FunctionContentSchemas.Records(item) };
        Assert.AreEqual("array", FunctionContentContractView.Schema(records)!.Value.GetProperty("type").GetString());
        Assert.IsTrue(JsonElement.DeepEquals(item, FunctionContentContractView.Schema(records)!.Value.GetProperty("items")));
        var manifest = new SchemaBindingSnapshot("manifest", "json-schema", null, JsonSerializer.Deserialize<JsonElement>("{}"), "manifest") { ArtifactContent = literal };
        Assert.IsTrue(JsonElement.DeepEquals(item, FunctionContentContractView.Schema(manifest)!.Value));
        Assert.AreEqual("literal", manifest.ArtifactContent.DefinitionHash);
    }

    [TestMethod]
    public void SafeFlowPreviewAcceptsOnlyTheExplicitLinearContentSubset()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" },
                new TransformFlowStepDefinition { Name = "select", Mode = "Content", Function = new("select", "1.0.0"),
                    FunctionParameters = JsonSerializer.Deserialize<JsonElement>("""{"path":"/items"}"""), Mapping = JsonSerializer.SerializeToElement("${transition.output}") },
                new OutputFlowStepDefinition { Name = "output", Outcome = FlowOutputOutcome.Success }],
            Transitions = [new("a", "input", "completed", "select"), new("b", "select", "completed", "output")]
        };
        Assert.HasCount(1, FlowContentSequence.Calls(graph)!);
        Assert.IsNull(FlowContentSequence.Calls(graph with { Steps = [.. graph.Steps, new ToolFlowStepDefinition { Name = "unused-tool", Tool = new("arbitrary") }] }));
        Assert.IsNull(FlowContentSequence.Calls(graph with { Transitions = [.. graph.Transitions, new("side-effect", "select", "error", "output")] }));
        Assert.IsNull(FlowContentSequence.Calls(graph with { Transitions = [.. graph.Transitions, new("terminal-loop", "output", "completed", "input")] }));
        Assert.IsNull(FlowContentSequence.Calls(graph with
        {
            Steps = graph.Steps.Select(step => step is TransformFlowStepDefinition transform
            ? transform with { Mapping = JsonSerializer.SerializeToElement("${steps.other.output}") } : step).ToArray()
        }));
    }

    [TestMethod]
    public void OrdinaryConfigurationEditsPreserveEvidenceButChangedSelectionsRequireExplicitDerivation()
    {
        var call = new FlowCompositionCall
        {
            Parameters = JsonSerializer.Deserialize<JsonElement>("""{"path":"/items","limit":2,"itemSchema":{"reference":{"name":"news","version":"1.0.0"}}}"""),
            DerivedItemSchemaParentHash = "declared-input"
        };
        var ordinary = FlowFunctionConfiguration.UpdateParameters(call, JsonSerializer.Deserialize<JsonElement>("""{"path":"/items","limit":3,"itemSchema":{"reference":{"name":"news","version":"1.0.0"}}}"""));
        Assert.AreEqual("declared-input", ordinary.DerivedItemSchemaParentHash);
        Assert.IsTrue(ordinary.Parameters.TryGetProperty("itemSchema", out _));
        var changed = FlowFunctionConfiguration.UpdateParameters(ordinary, JsonSerializer.Deserialize<JsonElement>("""{"path":"/other","limit":3}"""));
        Assert.IsNull(changed.DerivedItemSchemaParentHash);
        Assert.IsFalse(changed.Parameters.TryGetProperty("itemSchema", out _));
    }
}
