using System.Text.Json;
using Agentstration.Flows.Application;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Flows.Tests;

[TestClass]
public sealed class FlowRunDeliveryTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ProjectionPayloadVisibilityPreservesRunAndStepProgress(bool allowed)
    {
        var scope = new FlowRunScope(Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid());
        var owner = new ResourceAddress(ResourceNamespace.Default, "ProjectionRun", "projection-example");
        var policy = new Mock<IFlowRunPayloadAccess>(MockBehavior.Strict);
        policy.Setup(access => access.CanReadAsync(owner, "flowrun-parent", scope, default)).ReturnsAsync(allowed);
        var service = new FlowRunService(null!, null!, null!, null!, TimeProvider.System, payloadAccess: policy.Object);
        var timestamp = DateTimeOffset.UnixEpoch;
        var content = JsonSerializer.SerializeToElement(new { displayName = "Sample" });
        var progress = new FlowOperationProgress("Running", 1, timestamp) { ProcessedItems = 2 };
        var run = new FlowRun
        {
            Id = "flowrun-example",
            FlowId = new("project"),
            FlowVersion = "1.0.0",
            Scope = scope,
            ProtectedPayloadOwner = owner,
            ProtectedPayloadFlowRunId = "flowrun-parent",
            Status = FlowRunStatus.Running,
            Input = content,
            Output = content,
            CreatedAt = timestamp,
            DefinitionSnapshot = null!,
            Steps =
            [
                new()
                {
                    StepName = "publish",
                    StepType = "tool",
                    OperationProgress = progress,
                    Output = content,
                    Logs = ["sample"],
                    Error = new("sample_error", "sample")
                }
            ]
        };

        var result = await service.PresentAsync(run, scope, default);

        Assert.AreEqual(run.Id, result.Id);
        Assert.AreEqual(run.Status, result.Status);
        Assert.AreEqual(timestamp, result.CreatedAt);
        Assert.AreEqual(progress, result.Steps.Single().OperationProgress);
        Assert.AreEqual(!allowed, result.PayloadRedacted);
        Assert.AreEqual(allowed, result.Output.HasValue);
        Assert.AreEqual(allowed, result.Steps.Single().Output.HasValue);
        Assert.AreEqual(allowed ? 1 : 0, result.Steps.Single().Logs.Count);
        Assert.AreEqual(allowed ? JsonValueKind.Object : JsonValueKind.Null, result.Input.ValueKind);
    }
}
