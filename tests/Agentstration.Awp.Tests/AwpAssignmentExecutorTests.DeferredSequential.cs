using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Runtime.Worker.MicrosoftAgentFramework;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.Tests;

public sealed partial class AwpAssignmentExecutorTests
{
    [TestMethod]
    public async Task SequentialWorkerResumesOnlyThePinnedParticipantAndItsOriginalCall()
    {
        var tool = ToolMaterial("verify");
        var author = AgentMaterial() with { ParticipantId = "author", RevisionId = "draft-v1" };
        var reviewer = AgentMaterial() with
        {
            ParticipantId = "reviewer",
            RevisionId = "review-v2",
            Tools = [tool],
            DeferredToolIds = [tool.Id]
        };
        var workflow = new OrchestrationFlowDefinition(
            [new(FlowTargetKind.Agent, author.ParticipantId, "1"), new(FlowTargetKind.Agent, reviewer.ParticipantId, "2")],
            new SequentialOrchestrationPattern(IncludeFullHistory: false));
        var definition = new FlowVersion(ResourceScopeRef.Workspace(Guid.NewGuid()),
            new FlowId("check-draft", ResourceNamespace.Default), "1.0", null, workflow,
            new Dictionary<string, string> { [FlowMetadataKeys.DeferredTools] = "true" }, TestNow, null, "sha256:flow");
        var material = new AwpRootFlowExecutionMaterial("material", "1.5", "sha256:material",
            "flowrun-root", "check-draft", "default", "1.0", "sha256:flow",
            JsonSerializer.SerializeToElement("write"), JsonSerializer.SerializeToElement(definition, JsonOptions),
            [author, reviewer], Guid.NewGuid())
        { DeferredWorkflowDeadline = TestNow.AddMinutes(2) };
        var handler = new GraphHandler(TestNow)
        {
            ModelResponseFactory = request =>
            {
                if (request.ParticipantId == "author") return [new AwpModelTextContent("draft")];
                var history = request.Messages.SelectMany(message => message.Contents).ToArray();
                var result = history.OfType<AwpModelToolResultContent>().SingleOrDefault();
                if (result is null)
                    return [new AwpModelToolCallContent("verify-call", tool.Name, JsonSerializer.SerializeToElement(new { }))];
                Assert.AreEqual("verify-call", result.CallId);
                Assert.IsTrue(history.OfType<AwpModelTextContent>().Any(content => content.Text.Contains("draft", StringComparison.Ordinal)));
                return [new AwpModelTextContent(result.Result.GetString()!)];
            }
        };
        using var credential = new AwpClientCredential(Guid.NewGuid(), Guid.NewGuid(), "test-instance",
            System.Text.Encoding.UTF8.GetBytes("test-worker-secret-material-at-least-32-bytes"));
        var clock = new WorkerClock();
        using var client = new AwpClient(new Uri("https://authority.test"), credential, new(Guid.NewGuid()), clock, 0, handler);
        var assignment = new AwpRunAssignment(new(Guid.NewGuid()), new(Guid.NewGuid()),
            new(Guid.NewGuid(), Guid.NewGuid().ToString("D")), new AwpRootFlowRunTarget(material.RunId),
            new(AwpRuntimeKinds.MicrosoftAgentFramework, "1.0", material.SchemaVersion),
            new(material.MaterialId, material.SchemaVersion, material.Digest), new("ownership", 1, TestNow.AddMinutes(5), 15));
        var executor = new AwpAssignmentExecutor(NullLoggerFactory.Instance, NullLogger<AwpAssignmentExecutor>.Instance);
        var first = new AwpAssignmentSession(client, assignment, TestNow, clock, TimeSpan.FromSeconds(5));
        var suspended = await executor.ExecuteAsync(first, material, CancellationToken.None);
        Assert.IsTrue(suspended.SuspendedForTool);
        var checkpoint = handler.CheckpointRequests.Single();
        var call = checkpoint.DeferredTools.Single();
        Assert.AreEqual(tool.Id, call.ToolId);
        Assert.AreEqual("verify-call", call.CallId);
        Assert.AreEqual(handler.ModelRequests.Last().TurnId, call.TurnId);

        var next = new AwpAssignmentSession(client, assignment with
        {
            AttemptId = new(Guid.NewGuid()),
            Ownership = new("next", 2, TestNow.AddMinutes(5), 15)
        }, TestNow, clock, TimeSpan.FromSeconds(5));
        var resume = material with
        {
            DeferredResume = new(checkpoint.CheckpointId, [new(call.CallId, JsonSerializer.SerializeToElement("verified"))])
        };
        var drift = await Assert.ThrowsExactlyAsync<AwpExecutionNotSupportedException>(() =>
            executor.ExecuteAsync(next, resume with { Agents = [author, reviewer with { RevisionId = "different" }] }, CancellationToken.None));
        Assert.AreEqual("deferred_workflow_checkpoint_incompatible", drift.Code);
        var external = new AwpFlowResumeMaterial("maf", "state", "input", "request", "answer", "Text", [], null,
            JsonSerializer.SerializeToElement("answer"), TestNow, "principal");
        var unsupported = await Assert.ThrowsExactlyAsync<AwpExecutionNotSupportedException>(() =>
            executor.ExecuteAsync(next, resume with { Resume = external }, CancellationToken.None));
        Assert.AreEqual("deferred_workflow_shape_unsupported", unsupported.Code);
        await Assert.ThrowsExactlyAsync<AwpExecutionTimedOutException>(() =>
            executor.ExecuteAsync(next, resume with { DeferredWorkflowDeadline = TestNow }, CancellationToken.None));
        Assert.HasCount(2, handler.ModelRequests);

        var completed = await executor.ExecuteAsync(next, resume, CancellationToken.None);
        Assert.AreEqual("verified", completed.Output?.GetString());
        CollectionAssert.AreEqual(new[] { "author", "reviewer", "reviewer" },
            handler.ModelRequests.Select(request => request.ParticipantId).ToArray());
        CollectionAssert.AreEqual(new[] { "Input", "author", "reviewer", "Output" },
            handler.Events.Where(e => e.Kind == AwpExecutionEventKind.StepCompleted)
                .Select(e => e.Location.FlowStep?.StepDefinitionId).ToArray());
    }
}
