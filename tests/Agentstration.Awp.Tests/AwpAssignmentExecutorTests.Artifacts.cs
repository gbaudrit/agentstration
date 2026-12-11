using System.Text.Json;
using Agentstration.Flows;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Component")]
public sealed partial class AwpAssignmentExecutorTests
{
    [TestMethod]
    [DataRow("array", true)]
    [DataRow("manifest", true)]
    [DataRow("envelope-array", true)]
    [DataRow("envelope-manifest", true)]
    [DataRow("invalid-mapping", false)]
    [DataRow("invalid-value", false)]
    [DataRow("foreign-envelope", false)]
    public async Task ArtifactProcessingAcceptsTheCompositionEnvelopeWithoutHidingInvalidMappings(string shape, bool accepted)
    {
        var items = JsonSerializer.SerializeToElement(new[] { new { artifactId = "input-artifact" } });
        var manifest = JsonSerializer.SerializeToElement(new { artifacts = items });
        var input = shape switch
        {
            "array" => items,
            "manifest" => manifest,
            "envelope-array" => JsonSerializer.SerializeToElement(new { value = items, parameters = new { } }),
            "foreign-envelope" => JsonSerializer.SerializeToElement(new { value = manifest, parameters = new { }, other = true }),
            "invalid-value" => JsonSerializer.SerializeToElement(new { value = "not-artifacts", parameters = new { } }),
            _ => JsonSerializer.SerializeToElement(new { value = manifest, parameters = new { } })
        };
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [
            new InputFlowStepDefinition { Name = "input" },
            new ForeachArtifactsFlowStepDefinition { Name = "process", ArtifactsMapping = JsonSerializer.SerializeToElement(shape == "invalid-mapping" ? "${input.missing}" : "${transition.output}") },
            new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success },
            new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error }],
            Transitions = [new("start", "input", "completed", "process"), new("done", "process", "completed", "completed"), new("failed", "process", "error", "failure")]
        };
        var (result, handler) = await ExecuteGraphAsync(graph, input);
        Assert.AreEqual(accepted ? "success" : "error", result.Outcome);
        if (accepted)
            Assert.AreEqual("input-artifact", handler.ArtifactProcessingRequests.Single(request => request.Action == "open").Arguments.GetProperty("artifactId").GetString());
        else
        {
            Assert.AreEqual("artifact_processing_manifest_required", result.ErrorCode);
            Assert.AreEqual("Artifact processing requires an Artifact array or manifest.", result.ErrorMessage);
            Assert.IsEmpty(handler.ArtifactProcessingRequests);
        }
    }

    [TestMethod]
    public async Task ArtifactTransformationAdaptsGenericToolInputAndPreparesAllResultsBeforePublishing()
    {
        var processing = new ForeachArtifactsFlowStepDefinition
        {
            Name = "process",
            ArtifactsMapping = JsonSerializer.SerializeToElement("${input}"),
            ProcessingInputMapping = JsonSerializer.SerializeToElement(new { text = "${input.content}", language = "fr" }),
            ResultMapping = JsonSerializer.SerializeToElement("${input.answer}")
        };
        var graph = new FlowGraphDefinition
        {
            EntryStep = "process",
            Steps = [processing,
            new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success }],
            Transitions = [new("done", "process", "completed", "completed")]
        };
        var handler = new GraphHandler(TestNow)
        {
            ChildGraph = new()
            {
                EntryStep = "generic",
                Steps = [new ToolFlowStepDefinition { Name = "generic", Tool = new("existing-generic-tool"),
                ArgumentsMapping = JsonSerializer.SerializeToElement("${input}") },
                new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success,
                    OutputMapping = JsonSerializer.SerializeToElement("${transition.output}") }],
                Transitions = [new("tool-done", "generic", "success", "completed")]
            }
        };
        var (result, _) = await ExecuteGraphAsync(graph,
            JsonSerializer.SerializeToElement(new { artifacts = new[] { new { artifactId = "first" }, new { artifactId = "second" } } }), handler);
        CollectionAssert.AreEqual(new[] { "open", "prepare", "open", "prepare", "finish", "finish" }, handler.ArtifactProcessingRequests.Select(request => request.Action).ToArray());
        Assert.AreEqual("source-0", handler.ChildRequests[0].Input.GetProperty("text").GetString());
        Assert.AreEqual("fr", handler.ChildRequests[0].Input.GetProperty("language").GetString());
        Assert.AreEqual("artifactProcessing", handler.ChildRequests[0].Purpose);
        Assert.AreEqual("found", handler.ArtifactProcessingRequests[1].Arguments.GetString());
        Assert.AreEqual("source-0", handler.FlowToolRequests[0].Arguments.GetProperty("text").GetString());
        Assert.AreEqual("fr", handler.FlowToolRequests[0].Arguments.GetProperty("language").GetString());
        Assert.AreEqual(2, result.Output?.GetProperty("artifacts").GetArrayLength());
    }

    [TestMethod]
    public async Task ArtifactProcessingFailureCannotPublishAPartialResult()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "process",
            Steps = [new ForeachArtifactsFlowStepDefinition { Name = "process", ArtifactsMapping = JsonSerializer.SerializeToElement("${input}") },
            new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error }],
            Transitions = [new("failed", "process", "error", "failure")]
        };
        var handler = new GraphHandler(TestNow) { ChildOutcome = "error" };
        var (result, _) = await ExecuteGraphAsync(graph,
            JsonSerializer.SerializeToElement(new { artifacts = new[] { new { artifactId = "first" } } }), handler);
        Assert.AreEqual("error", result.Outcome);
        CollectionAssert.AreEqual(new[] { "open", "abort" }, handler.ArtifactProcessingRequests.Select(request => request.Action).ToArray());
    }
}
