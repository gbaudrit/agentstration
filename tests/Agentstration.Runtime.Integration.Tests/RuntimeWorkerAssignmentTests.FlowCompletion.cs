using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    [DataRow("cancelled")]
    [DataRow("timedOut")]
    [DataRow("failed")]
    public async Task ChildFailureDoesNotRequireSuccessfulToolEvidence(string status)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var (claim, root) = await CreateContextFlowAsync(fixture, false);
        const string child = "flowrun-child";
        await fixture.Service.RegisterChildFlowAsync(claim.Ownership, child, default);
        var resolver = new Mock<IRuntimeExecutionMaterialResolver>();
        resolver.Setup(value => value.ResolveFlowRunAsync(It.IsAny<RuntimeWorkerAssignment>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RuntimeWorkerAssignment _, string id, CancellationToken _) =>
                id == child ? RequiredWorkflow(root with { RunId = child }, new SequentialOrchestrationPattern()) : root);
        using var operations = CompletionGateway(fixture, Mock.Of<IFlowRepository>());
        var service = new RuntimeWorkerExecutionService(fixture.Service, resolver.Object, operations,
            new RuntimeWorkerLeaseOptions(), fixture.LeaseGuards, clock: fixture.Clock);
        var finish = CompletionEvent(fixture, child, "RunCompleted", 1, new { status, outcome = "error" });
        await service.AppendEventsAsync(claim.Ownership, [finish], default);
        var result = await service.CompleteAsync(claim.Ownership, new(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid()), default);
        Assert.AreEqual(status, result.Assignment.ExecutionEvents.Single().Payload!.Value.GetProperty("status").GetString());
    }

    [TestMethod]
    public async Task OnlyPersistedInputSuspensionCanReleaseWorkflowBeforeRequiredParticipantCompletes()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var (claim, root) = await CreateContextFlowAsync(fixture, false);
        var repository = new Mock<IFlowRepository>();
        var run = PreparedGraph(claim.Assignment, root.PrincipalId) with
        {
            Status = FlowRunStatus.WaitingForInput,
            RuntimeState = new("maf", "other", fixture.Clock.GetUtcNow())
        };
        repository.Setup(value => value.GetRunExactAsync(root.ScopeRef, root.RunId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new StoredFlowRun(run, "etag", fixture.Clock.GetUtcNow()));
        using var operations = CompletionGateway(fixture, repository.Object);
        var service = new RuntimeWorkerExecutionService(fixture.Service,
            new ContextFlowResolver(RequiredWorkflow(root, new SequentialOrchestrationPattern())), operations,
            new RuntimeWorkerLeaseOptions(), fixture.LeaseGuards, clock: fixture.Clock);
        var wait = CompletionEvent(fixture, root.RunId, "WaitingForInput", 1, new { stateId = "checkpoint" });
        await service.AppendEventsAsync(claim.Ownership, [wait], default);
        var terminal = new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid());
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => service.CompleteAsync(claim.Ownership, terminal, default));
        await fixture.Service.StoreCheckpointAsync(claim.Ownership, "checkpoint", "maf-json-v1", root.Digest, root.Input, default);
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => service.CompleteAsync(claim.Ownership, terminal, default));
        run = run with { RuntimeState = new("maf", "checkpoint", fixture.Clock.GetUtcNow()) };
        var finish = CompletionEvent(fixture, root.RunId, "RunCompleted", 2, new { status = "succeeded" });
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => service.AppendEventsAsync(claim.Ownership, [finish], default));
        var result = await service.CompleteAsync(claim.Ownership, terminal, default);
        Assert.AreEqual(RuntimeAssignmentState.Succeeded, result.Assignment.State);
        Assert.AreEqual("WaitingForInput", result.Assignment.ExecutionEvents.Last().Kind);
    }

    [TestMethod]
    public async Task DynamicWorkflowWithToolPolicyCannotCompleteWithoutAnyParticipant()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var (claim, root) = await CreateContextFlowAsync(fixture, false);
        using var operations = CompletionGateway(fixture, Mock.Of<IFlowRepository>());
        foreach (var pattern in new FlowOrchestrationPattern[]
            { new GroupChatOrchestrationPattern(), new MagenticOrchestrationPattern(new(FlowTargetKind.Agent, "manager")) })
        {
            var service = new RuntimeWorkerExecutionService(fixture.Service,
                new ContextFlowResolver(RequiredWorkflow(root, pattern)), operations,
                new RuntimeWorkerLeaseOptions(), fixture.LeaseGuards, clock: fixture.Clock);
            var finish = CompletionEvent(fixture, root.RunId, "RunCompleted", 1, new { status = "succeeded" });
            await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
                service.AppendEventsAsync(claim.Ownership, [finish], default));
        }
    }

    [TestMethod]
    public async Task FlowCallRequiresItsRegisteredTerminalChildEvenWithoutLocalToolPolicy()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var (claim, root) = await CreateContextFlowAsync(fixture, false);
        var graph = new FlowGraphDefinition
        {
            EntryStep = "call",
            Steps =
            [
                new FlowCallStepDefinition { Name = "call", Flow = new("child") },
                new OutputFlowStepDefinition { Name = "end", Outcome = FlowOutputOutcome.Success }
            ],
            Transitions = [new("next", "call", "completed", "end")]
        };
        var parent = PreparedGraph(claim.Assignment, root.PrincipalId);
        parent = parent with
        {
            DefinitionSnapshot = parent.DefinitionSnapshot with { Graph = graph },
            Steps = [new FlowStepRun { StepName = "call", StepType = "flow", Attempt = 1 }]
        };
        var id = FlowRunService.ChildFlowRunId(parent, "call", 1);
        var child = parent with
        {
            Id = id,
            ParentFlowRunId = parent.Id,
            RootFlowRunId = parent.Id,
            NestingDepth = 1,
            FlowId = new("child"),
            Status = FlowRunStatus.Running,
            Output = root.Input
        };
        var repository = new Mock<IFlowRepository>();
        repository.Setup(value => value.GetRunExactAsync(root.ScopeRef, parent.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredFlowRun(parent, "etag", fixture.Clock.GetUtcNow()));
        repository.Setup(value => value.GetRunExactAsync(root.ScopeRef, id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new StoredFlowRun(child, "etag", fixture.Clock.GetUtcNow()));
        using var operations = CompletionGateway(fixture, repository.Object);
        var material = root with { RequiresGraphEvidence = true, Definition = JsonSerializer.SerializeToElement(parent.DefinitionSnapshot, JsonSerializerOptions.Web) };
        var resolver = new Mock<IRuntimeExecutionMaterialResolver>();
        resolver.Setup(value => value.ResolveFlowRunAsync(It.IsAny<RuntimeWorkerAssignment>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RuntimeWorkerAssignment _, string runId, CancellationToken _) =>
                runId == id ? root with { RunId = id, ParentFlowRunId = parent.Id } : material);
        var service = new RuntimeWorkerExecutionService(fixture.Service, resolver.Object, operations,
            new RuntimeWorkerLeaseOptions(), fixture.LeaseGuards, clock: fixture.Clock);
        var finish = CompletionEvent(fixture, root.RunId, "RunCompleted", 3, new { status = "succeeded" });
        var call = await fixture.Service.OpenStepExecutionAsync(claim.Ownership, root.RunId, "1.0", "sha256:root", "call", "call", "flow", 1, default);
        var end = await fixture.Service.OpenStepExecutionAsync(claim.Ownership, root.RunId, "1.0", "sha256:root", "end", "end", "output", 2, default);
        var invoked = CompletionEvent(fixture, root.RunId, "StepCompleted", 1, new
        { status = "succeeded", selectedTransition = "next", childFlowRunIds = new[] { id }, output = root.Input }) with
        { StepExecutionId = call.Id };
        var done = CompletionEvent(fixture, root.RunId, "StepCompleted", 2, new { status = "succeeded" }) with { StepExecutionId = end.Id };
        Task Append() => service.AppendEventsAsync(claim.Ownership, [invoked, done, finish], default);
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(Append);
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => service.CompleteAsync(claim.Ownership,
            new(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid()), default));
        await fixture.Service.RegisterChildFlowAsync(claim.Ownership, id, default);
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(Append);
        child = child with { Status = FlowRunStatus.Succeeded, ParentFlowRunId = "unrelated" };
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(Append);
        child = child with { ParentFlowRunId = parent.Id, Status = FlowRunStatus.Failed };
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(Append);
        child = child with { Status = FlowRunStatus.Succeeded, Output = JsonSerializer.SerializeToElement("other") };
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(Append);
        child = child with { Output = root.Input, Input = JsonSerializer.SerializeToElement(new { review = false }) };
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(Append);
        child = child with { Input = root.Input };
        await Append();
        var result = await service.CompleteAsync(claim.Ownership, new(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid()), default);
        Assert.AreEqual(RuntimeAssignmentState.Succeeded, result.Assignment.State);
    }

    private static RuntimeRootFlowExecutionMaterial RequiredWorkflow(RuntimeRootFlowExecutionMaterial root, FlowOrchestrationPattern pattern)
    {
        var definition = new OrchestrationFlowDefinition([new(FlowTargetKind.Agent, "review")], pattern);
        var version = new FlowVersion(root.ScopeRef, new("root"), "1.0", null, definition, new Dictionary<string, string>(), DateTimeOffset.UnixEpoch);
        return root with
        {
            Definition = JsonSerializer.SerializeToElement(version, JsonSerializerOptions.Web),
            Agents = [root.Agents[0] with { ToolCallPolicies = new Dictionary<string, bool> { ["verification"] = true } }]
        };
    }

    private static RuntimeWorkerOperationGateway CompletionGateway(AssignmentFixture fixture, IFlowRepository repository) =>
        new(null!, null!, null!, null!, repository, null!, null!, null!, null!, fixture.Clock,
            null!, NullLogger<RuntimeWorkerOperationGateway>.Instance);

    private static RuntimeAssignmentExecutionEvent CompletionEvent(AssignmentFixture fixture, string runId, string kind, int sequence, object payload) =>
        new()
        {
            EventId = Guid.NewGuid(),
            RunId = runId,
            Kind = kind,
            AttemptEventSequence = sequence,
            OccurredAt = fixture.Clock.GetUtcNow(),
            Payload = JsonSerializer.SerializeToElement(payload)
        };
}
