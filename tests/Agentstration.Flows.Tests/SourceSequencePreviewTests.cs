using System.Text.Json;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Flows.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class SourceSequencePreviewTests
{
    [TestMethod]
    public async Task PreviewStopsBeforeAnArbitraryFlowAndKeepsItsInput()
    {
        var owner = ResourceScopeRef.Instance;
        var id = new FlowId("fixture-acquire");
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new ToolFlowStepDefinition { Name = "acquire", Tool = new("connected-service-operation-acquire") },
                new OutputFlowStepDefinition { Name = "output", Outcome = FlowOutputOutcome.Success }
            ],
            Transitions = [new("start", "input", "completed", "acquire"), new("end", "acquire", "success", "output")]
        };
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "unused"));
        var metadata = new Dictionary<string, string>();
        var publishedAt = DateTimeOffset.UnixEpoch;
        const string version = "1.0.0";
        var flow = new FlowResource(owner, id, id.Value, null, version, true, version, definition, metadata,
            publishedAt, publishedAt, Graph: graph);
        var pinned = new FlowVersion(owner, id, version, null, definition, metadata, publishedAt, graph, FlowDefinitionHash.Compute(graph));
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        repository.Setup(value => value.GetExactAsync(owner, id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredFlow(flow, "flow-etag", publishedAt));
        repository.Setup(value => value.GetVersionExactAsync(owner, id, version, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredFlowVersion(pinned, "version-etag", publishedAt));
        var flows = new FlowService(repository.Object, TimeProvider.System, [], null!);
        var previewService = new SourceSequenceService(flows, null!, null!);
        var sample = JsonSerializer.SerializeToElement(new { dataset = "raw" });
        var contract = SourceSequenceService.Inline(JsonSerializer.SerializeToElement(new { type = "object" }), "sample");
        var request = new SourceSequenceRequest(owner, id.Namespace,
            [new() { Flow = new(id.Value, FlowCallVersionStrategy.Exact, version, ScopeRef: owner) }], contract);

        var preview = await previewService.ReplayAsync(request, sample, "sample", default);

        Assert.AreEqual("preview_flow_unsupported", preview.ErrorCode);
        Assert.AreEqual(1, preview.FailedPosition);
        Assert.IsTrue(JsonElement.DeepEquals(sample, preview.Values.Single()));
    }
}
