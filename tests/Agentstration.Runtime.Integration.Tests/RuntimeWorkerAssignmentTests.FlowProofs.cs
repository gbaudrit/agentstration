using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task ToolBranchRequiresTheExactGovernedResultAndArguments(bool matchingArguments, bool routed)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var (claim, root) = await CreateContextFlowAsync(fixture, false);
        var arguments = JsonSerializer.SerializeToElement(new { name = "route" });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "decide",
            Steps =
            [
                routed ? new ToolRouteFlowStepDefinition { Name = "decide", ToolSet = new("routing", "1"), Capability = "decide", ArgumentsMapping = arguments }
                    : new ToolFlowStepDefinition { Name = "decide", Tool = new("decision"), ArgumentsMapping = arguments },
                new ConditionFlowStepDefinition { Name = "check", Left = "${steps.decide.output.route}", Right = "review" },
                new AgentFlowStepDefinition { Name = "review", Agent = new("reviewer"), RequiredToolCalls = ["tool"] },
                new OutputFlowStepDefinition { Name = "end", Outcome = FlowOutputOutcome.Success }
            ],
            Transitions =
            [
                new("next", "decide", "success", "check"), new("review", "check", "true", "review"),
                new("skip", "check", "false", "end"), new("end", "review", "success", "end")
            ]
        };
        var repository = new Mock<IFlowRepository>();
        var tools = new Mock<IFlowToolExecutor>();
        var skip = JsonSerializer.SerializeToElement(new { route = "skip" });
        tools.Setup(value => value.ExecuteAsync(It.IsAny<FlowToolExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FlowToolExecutionResult(
                skip,
                "decision", ResourceNamespace.Default, Guid.NewGuid(), 1, "provider", ResourceNamespace.Default, "test", "decision"));
        var routes = new Mock<IFlowToolSetResolver>();
        routes.Setup(value => value.ResolveAsync(Workspace, root.ScopeRef, ResourceNamespace.Default,
            It.IsAny<ToolRouteFlowStepDefinition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedFlowToolRoute(new("decision"), "routing", ResourceNamespace.Default, "1",
                "decide", "default", root.ScopeRef, Guid.NewGuid(), 1, "provider", ResourceNamespace.Default,
                root.ScopeRef, Guid.NewGuid(), 1, root.Input, null, false));
        using var operations = ProofGateway(fixture, repository.Object, tools.Object, routes.Object);
        var (service, _) = ProofService(fixture, claim, root, graph, repository, operations);
        var check = await OpenAsync("check", "condition", 2);
        var end = await OpenAsync("end", "output", 3);
        var checkedStep = CompletionEvent(fixture, root.RunId, "StepCompleted", 2, new
        { status = "succeeded", selectedTransition = "skip", output = false }) with
        { StepExecutionId = check.Id };
        var done = CompletionEvent(fixture, root.RunId, "StepCompleted", 3, new { status = "succeeded" }) with { StepExecutionId = end.Id };
        var finish = CompletionEvent(fixture, root.RunId, "RunCompleted", 4, new { status = "succeeded" });
        Task<RuntimeAssignmentStepExecution> OpenAsync(string name, string type, int position) =>
            fixture.Service.OpenStepExecutionAsync(claim.Ownership, root.RunId, root.FlowVersion, root.FlowDefinitionHash,
                name, name, type, position, default);
        Task Append(Guid id, JsonElement result) => service.AppendEventsAsync(claim.Ownership,
            [CompletionEvent(fixture, root.RunId, "StepCompleted", 1, new
                { status = "succeeded", selectedTransition = "next", output = result }) with { StepExecutionId = id },
                checkedStep, done, finish], default);

        var tool = await OpenAsync("decide", routed ? "toolRoute" : "tool", 1);
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append(tool.Id, skip));
        await service.InvokeFlowToolAsync(claim.Ownership, tool.Id, matchingArguments ? arguments : root.Input, default);
        if (!matchingArguments)
        {
            await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append(tool.Id, skip));
            return;
        }
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            Append(tool.Id, JsonSerializer.SerializeToElement(new { route = "other" })));
        await Append(tool.Id, skip);
        var completed = await service.CompleteAsync(claim.Ownership, new(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid()), default);
        Assert.AreEqual(RuntimeAssignmentState.Succeeded, completed.Assignment.State);
        tools.Verify(value => value.ExecuteAsync(It.IsAny<FlowToolExecutionRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task FlowCallRejectsWrongInputBeforeAdmissionAndAcceptsOnlyAnAttestedFallback()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var (claim, root) = await CreateContextFlowAsync(fixture, false);
        var expected = JsonSerializer.SerializeToElement(new { review = true });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "call",
            Steps =
            [
                new FlowCallStepDefinition { Name = "call", Flow = new("child"), InputMapping = expected },
                new OutputFlowStepDefinition { Name = "fallback", Outcome = FlowOutputOutcome.Success }
            ],
            Transitions = [new("recover", "call", "failed", "fallback")]
        };
        var repository = new Mock<IFlowRepository>();
        using var operations = ProofGateway(fixture, repository.Object);
        var (service, parent) = ProofService(fixture, claim, root, graph, repository, operations);
        var id = FlowRunService.ChildFlowRunId(parent, "call", 1);
        repository.Setup(value => value.GetRunExactAsync(root.ScopeRef, id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FlowValidationException("flow_input_invalid", "Rejected input."));
        var call = await fixture.Service.OpenStepExecutionAsync(claim.Ownership, root.RunId, root.FlowVersion, root.FlowDefinitionHash,
            "call", "call", "flow", 1, default);
        var end = await fixture.Service.OpenStepExecutionAsync(claim.Ownership, root.RunId, root.FlowVersion, root.FlowDefinitionHash,
            "fallback", "fallback", "output", 2, default);
        Task Admit(JsonElement input) => service.CreateOrGetChildFlowAsync(claim.Ownership, call.Id, input, "flowCall", null, default);
        var diagnostic = "Rejected input.";
        Task Append(string code) => service.AppendEventsAsync(claim.Ownership,
            [CompletionEvent(fixture, root.RunId, "StepCompleted", 1, new
            {
                status = "failed", selectedTransition = "recover", childFlowRunIds = Array.Empty<string>(), errorCode = code,
                output = new { error = $"Child Flow call at step 'call' of run '{root.RunId}' failed: {diagnostic}" }
            }) with { StepExecutionId = call.Id },
            CompletionEvent(fixture, root.RunId, "StepCompleted", 2, new { status = "succeeded" }) with { StepExecutionId = end.Id },
            CompletionEvent(fixture, root.RunId, "RunCompleted", 3, new { status = "succeeded" })], default);
        var changed = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            Admit(JsonSerializer.SerializeToElement(new { review = false })));
        Assert.AreEqual("required_tool_evidence_unavailable", changed.Code);
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append("flow_input_invalid"));
        var refused = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Admit(expected));
        Assert.AreEqual("flow_input_invalid", refused.Code);
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append(refused.Code));
        diagnostic = refused.Message;
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append("different_error"));
        await Append(refused.Code);
        var completed = await service.CompleteAsync(claim.Ownership, new(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid()), default);
        Assert.AreEqual(RuntimeAssignmentState.Succeeded, completed.Assignment.State);
        Assert.IsEmpty(completed.Assignment.ChildFlowRunIds);
    }

    [TestMethod]
    public async Task RepeatRequiresEveryIterationInOrderWithMappedInputsUntilTheFirstTrueResult()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var (claim, root) = await CreateContextFlowAsync(fixture, false);
        var graph = new FlowGraphDefinition
        {
            EntryStep = "loop",
            Steps =
            [
                new RepeatFlowStepDefinition { Name = "loop", Flow = new("child"), Until = "${step.output.done}",
                    MaximumIterations = 2, NextInputMapping = JsonSerializer.SerializeToElement(new { page = "${step.output.next}" }) },
                new OutputFlowStepDefinition { Name = "end", Outcome = FlowOutputOutcome.Success }
            ],
            Transitions = [new("next", "loop", "completed", "end")]
        };
        var repository = new Mock<IFlowRepository>();
        using var operations = ProofGateway(fixture, repository.Object);
        var (service, parent) = ProofService(fixture, claim, root, graph, repository, operations);
        var loop = await fixture.Service.OpenStepExecutionAsync(claim.Ownership, root.RunId, root.FlowVersion, root.FlowDefinitionHash,
            "loop", "loop", "repeat", 1, default);
        var end = await fixture.Service.OpenStepExecutionAsync(claim.Ownership, root.RunId, root.FlowVersion, root.FlowDefinitionHash,
            "end", "end", "output", 2, default);
        var first = FlowRunService.ChildFlowRunId(parent, "loop", 1, 1);
        var second = FlowRunService.ChildFlowRunId(parent, "loop", 1, 2);
        var partial = JsonSerializer.SerializeToElement(new { done = false, next = 2 });
        var final = JsonSerializer.SerializeToElement(new { done = true });
        var finish = CompletionEvent(fixture, root.RunId, "RunCompleted", 3, new { status = "succeeded" });
        Task Append(int count, string[] ids, JsonElement output) => service.AppendEventsAsync(claim.Ownership,
            [CompletionEvent(fixture, root.RunId, "StepCompleted", 1, new
                { status = "succeeded", selectedTransition = "next", repeatIteration = count, childFlowRunIds = ids, output })
                with { StepExecutionId = loop.Id },
            CompletionEvent(fixture, root.RunId, "StepCompleted", 2, new { status = "succeeded" }) with { StepExecutionId = end.Id }, finish], default);
        FlowRun Child(string id, JsonElement input, JsonElement output) => parent with
        {
            Id = id,
            FlowId = new("child"),
            ParentFlowRunId = parent.Id,
            RootFlowRunId = parent.Id,
            NestingDepth = 1,
            Input = input,
            Output = output,
            Status = FlowRunStatus.Succeeded
        };
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append(1, [], final));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append(0, [], final));
        foreach (var id in new[] { first, second }) await fixture.Service.RegisterChildFlowAsync(claim.Ownership, id, default);
        var one = Child(first, root.Input, partial);
        var two = Child(second, root.Input, final);
        repository.Setup(value => value.GetRunExactAsync(root.ScopeRef, first, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new StoredFlowRun(one, "etag", fixture.Clock.GetUtcNow()));
        repository.Setup(value => value.GetRunExactAsync(root.ScopeRef, second, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new StoredFlowRun(two, "etag", fixture.Clock.GetUtcNow()));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            service.CreateOrGetChildFlowAsync(claim.Ownership, loop.Id, root.Input, "repeat", 2, default));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append(1, [first], partial));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append(2, [first, second], final));
        two = two with { Input = JsonSerializer.SerializeToElement(new { page = 2 }) };
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append(2, [second, first], final));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append(2, [first, second], partial));
        one = one with { Output = final };
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Append(2, [first, second], final));
        one = one with { Output = partial };
        await Append(2, [first, second], final);
    }

    private static RuntimeWorkerOperationGateway ProofGateway(AssignmentFixture fixture, IFlowRepository repository,
        IFlowToolExecutor? tools = null, IFlowToolSetResolver? routes = null) =>
        new(null!, null!, null!, fixture.ExecutionStates, repository, tools!, routes!, null!,
            new FlowRunService(repository, null!, null!, null!, fixture.Clock), fixture.Clock,
            Mock.Of<IRequestContextScopeFactory>(), NullLogger<RuntimeWorkerOperationGateway>.Instance);

    private static (RuntimeWorkerExecutionService Service, FlowRun Parent) ProofService(AssignmentFixture fixture,
        ClaimedRuntimeWorkerAssignment claim, RuntimeRootFlowExecutionMaterial root, FlowGraphDefinition graph,
        Mock<IFlowRepository> repository, RuntimeWorkerOperationGateway gateway)
    {
        var parent = PreparedGraph(claim.Assignment, root.PrincipalId);
        parent = parent with
        {
            WorkspaceId = Workspace,
            DefinitionSnapshot = parent.DefinitionSnapshot with { Graph = graph },
            Steps = graph.Steps.Select(step => new FlowStepRun { StepName = step.Name, StepType = step.Type(), Attempt = 1 }).ToArray()
        };
        repository.Setup(value => value.GetRunExactAsync(root.ScopeRef, root.RunId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredFlowRun(parent, "etag", fixture.Clock.GetUtcNow()));
        var material = root with
        {
            RequiresGraphEvidence = graph.Steps.Any(step => step is FlowCallStepDefinition or RepeatFlowStepDefinition),
            StepRequiredToolCalls = graph.Steps.OfType<AgentFlowStepDefinition>().ToDictionary(step => step.Name,
                step => step.RequiredToolCalls!, StringComparer.Ordinal),
            Definition = JsonSerializer.SerializeToElement(parent.DefinitionSnapshot, JsonSerializerOptions.Web)
        };
        return (new RuntimeWorkerExecutionService(fixture.Service, new ContextFlowResolver(material), gateway,
            new(), fixture.LeaseGuards, clock: fixture.Clock, executionStates: fixture.ExecutionStates), parent);
    }
}
