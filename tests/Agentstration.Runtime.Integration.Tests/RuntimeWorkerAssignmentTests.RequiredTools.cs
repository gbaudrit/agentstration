using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    public async Task RequiredToolReviewReservesTwoCorrectionsAcrossTurnsAndRequiresGovernedSuccess()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync(runDeadline: fixture.Clock.GetUtcNow().AddSeconds(12));
        var claim = await fixture.ClaimRequiredAsync();
        var tool = new RuntimeExecutionToolMaterial("verification", ResourceNamespace.Default, "verification", null,
            JsonSerializer.SerializeToElement(new { }), null, false, null, null, null)
        {
            Execution = new(false, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1))
            { ModelCorrection = new() { MaximumRetries = 2, InitialDelay = TimeSpan.FromSeconds(3) } }
        };
        var agent = new RuntimeExecutionAgentMaterial("agent-material", "agent", Guid.NewGuid(), "agent", 1,
            "revision", "definition", "prompt-agent", "Agent", "", "", "model", ResourceNamespace.Default, [tool])
        {
            ToolCallPolicies = new Dictionary<string, bool> { ["verification"] = true, ["optional"] = false }
        };
        var runtimeRun = (await fixture.Runs.GetAsync(Workspace, fixture.RunId, default))!.Value;
        var assignment = claim.Assignment;
        var material = new RuntimeDirectAgentExecutionMaterial(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest, Workspace,
            runtimeRun.Scope.TenantId, runtimeRun.Scope.PrincipalId, fixture.RunId, runtimeRun.Properties.Input,
            runtimeRun.Properties.Execution, agent);
        var operations = new RuntimeWorkerOperationGateway(null!, null!, null!, null!, null!, null!, null!,
            null!, null!, fixture.Clock, null!, NullLogger<RuntimeWorkerOperationGateway>.Instance,
            runtimeRuns: fixture.Runs);
        var resolver = new DirectMaterialResolver(material);
        var service = new RuntimeWorkerExecutionService(fixture.Service, resolver, operations,
            new RuntimeWorkerLeaseOptions(), fixture.LeaseGuards, clock: fixture.Clock, executionStates: fixture.ExecutionStates,
            toolRetries: new() { ModelCorrection = new() { MaximumRetries = 1 } });
        var turn = await service.OpenTurnAsync(claim.Ownership, Guid.NewGuid(), fixture.RunId, null, "agent", default);
        var terminal = new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid(), Response: "verified");
        var eventToAppend = new RuntimeAssignmentExecutionEvent
        {
            EventId = Guid.NewGuid(),
            AttemptEventSequence = 1,
            OccurredAt = fixture.Clock.GetUtcNow(),
            Kind = "TurnCompleted",
            RunId = fixture.RunId,
            TurnId = turn.Id,
            TurnAttemptId = turn.AttemptId
        };
        var absent = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            service.AppendEventsAsync(claim.Ownership, [eventToAppend], default));
        Assert.AreEqual("required_tool_not_called", absent.Code);
        StringAssert.Contains(absent.Message, "verification");

        Task<RequiredToolCorrection?> ReviewAsync(RuntimeAssignmentTurn current, Guid reviewId) =>
            service.ReviewRequiredToolsAsync(claim.Ownership, "agent", current.Id, current.AttemptId, reviewId, default);
        var firstReviewId = Guid.NewGuid();
        var missingCorrection = await ReviewAsync(turn, firstReviewId);
        StringAssert.Contains(missingCorrection!.Prompt, "required_tool_not_called");
        Assert.AreEqual(missingCorrection, await ReviewAsync(turn, firstReviewId));
        Assert.AreEqual(fixture.Clock.GetUtcNow().AddSeconds(3), missingCorrection.AvailableAt);

        Task RecordAsync(RuntimeRunState state, string? code, string? invocation = null) => fixture.Runs.AppendEventAsync(new RuntimeRunEvent
        {
            EventId = Guid.NewGuid(),
            ScopeRef = runtimeRun.ExecutionScopeRef,
            RunId = fixture.RunId,
            Timestamp = fixture.Clock.GetUtcNow(),
            Kind = state == RuntimeRunState.Succeeded ? RuntimeRunEventKind.ToolCallCompleted : RuntimeRunEventKind.ToolCallFailed,
            ToolCall = new RuntimeToolCall
            {
                Id = "actual-call",
                InvocationId = invocation ?? $"awp-deferred:{Guid.NewGuid():D}",
                AgentTurnAttemptId = turn.AttemptId,
                ToolId = "verification",
                Name = "verification",
                State = state,
                ErrorCode = code
            }
        }, default);

        await RecordAsync(RuntimeRunState.Succeeded, null, $"awp:{turn.AttemptId:D}:{Guid.NewGuid():D}:relay:{Guid.NewGuid():N}");
        var refused = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            service.CompleteAsync(claim.Ownership, terminal, default));
        Assert.AreEqual("required_tool_not_called", refused.Code);

        await RecordAsync(RuntimeRunState.Failed, "invalid_tool_arguments");
        var resumed = await service.OpenTurnAsync(claim.Ownership, Guid.NewGuid(), fixture.RunId, null, "agent", default);
        var failedCorrection = await ReviewAsync(resumed, Guid.NewGuid());
        StringAssert.Contains(failedCorrection!.Prompt, "required_tool_call_failed");
        StringAssert.Contains(failedCorrection!.Prompt, "invalid_tool_arguments");
        var exhausted = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => ReviewAsync(resumed, Guid.NewGuid()));
        Assert.AreEqual("required_tool_call_failed", exhausted.Code);

        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(missingCorrection, await ReviewAsync(turn, firstReviewId));

        for (var index = 0; index < 1_000; index++)
            await fixture.Runs.AppendEventAsync(new RuntimeRunEvent
            {
                EventId = Guid.NewGuid(),
                ScopeRef = runtimeRun.ExecutionScopeRef,
                RunId = fixture.RunId,
                Timestamp = fixture.Clock.GetUtcNow(),
                Kind = RuntimeRunEventKind.StepStarted
            }, default);
        await RecordAsync(RuntimeRunState.Succeeded, null);
        Assert.AreEqual(missingCorrection, await ReviewAsync(turn, firstReviewId));
        Assert.IsNull(await ReviewAsync(resumed, Guid.NewGuid()));
        eventToAppend = eventToAppend with { TurnId = resumed.Id, TurnAttemptId = resumed.AttemptId };

        var accepted = await service.AppendEventsAsync(claim.Ownership, [eventToAppend], default);
        Assert.AreEqual(1, accepted.AcceptedThroughSequence);
        var replay = await service.AppendEventsAsync(claim.Ownership, [eventToAppend], default);
        CollectionAssert.Contains(replay.DuplicateEventIds.ToArray(), eventToAppend.EventId);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = 4;
        resolver.BeforeResolve = () =>
        {
            if (Interlocked.Decrement(ref pending) == 0) admitted.TrySetResult();
            return admitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        var completions = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => service.CompleteAsync(claim.Ownership, terminal, default)));
        Assert.AreEqual(1, completions.Count(value => !value.IdempotentReplay));
        Assert.IsTrue(completions.All(value => value.RunState == RuntimeRunState.Succeeded));
        var forged = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
            service.CompleteAsync(claim.Ownership with { OwnershipToken = "invalid" }, terminal, default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.NotOwned, forged.Code);
        Assert.IsTrue((await service.CompleteAsync(claim.Ownership, terminal, default)).IdempotentReplay);
    }

    [TestMethod]
    public async Task ReplayingReviewAfterToolASucceedsDoesNotSpendTheBudgetOfToolB()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var run = (await fixture.Runs.GetAsync(Workspace, fixture.RunId, default))!.Value;
        var agent = new RuntimeExecutionAgentMaterial("material", "agent", Guid.NewGuid(), "agent", 1,
            "revision", "definition", "prompt-agent", "Agent", "", "", "model", ResourceNamespace.Default, [])
        {
            ToolCallPolicies = new Dictionary<string, bool> { ["tool-a"] = true, ["tool-b"] = true }
        };
        var material = new RuntimeDirectAgentExecutionMaterial(claim.Assignment.ExecutionMaterialId, claim.Assignment.ExecutionMaterialVersion,
            claim.Assignment.ExecutionMaterialDigest, Workspace, run.Scope.TenantId, run.Scope.PrincipalId, run.Id, run.Properties.Input,
            run.Properties.Execution, agent);
        using var operations = new RuntimeWorkerOperationGateway(null!, null!, null!, null!, null!, null!, null!,
            null!, null!, fixture.Clock, null!, NullLogger<RuntimeWorkerOperationGateway>.Instance, runtimeRuns: fixture.Runs);
        var service = new RuntimeWorkerExecutionService(fixture.Service, new DirectMaterialResolver(material), operations,
            new RuntimeWorkerLeaseOptions(), fixture.LeaseGuards, clock: fixture.Clock, executionStates: fixture.ExecutionStates,
            toolRetries: new() { ModelCorrection = new() { MaximumRetries = 1 } });
        var turn = await service.OpenTurnAsync(claim.Ownership, Guid.NewGuid(), run.Id, null, "agent", default);
        Task<RequiredToolCorrection?> Review(Guid id) =>
            service.ReviewRequiredToolsAsync(claim.Ownership, "agent", turn.Id, turn.AttemptId, id, default);

        var request = Guid.NewGuid();
        var results = await Task.WhenAll(Review(request), Review(request));
        Assert.AreEqual(results[0], results[1]);
        StringAssert.Contains(results[0]!.Prompt, "tool-a");
        await fixture.Runs.AppendEventAsync(new RuntimeRunEvent
        {
            EventId = Guid.NewGuid(),
            ScopeRef = run.ExecutionScopeRef,
            RunId = run.Id,
            Timestamp = fixture.Clock.GetUtcNow(),
            Kind = RuntimeRunEventKind.ToolCallCompleted,
            ToolCall = new RuntimeToolCall
            {
                Id = "actual-call",
                InvocationId = $"awp:{turn.AttemptId:D}:{Guid.NewGuid():D}",
                AgentTurnAttemptId = turn.AttemptId,
                ToolId = "tool-a",
                Name = "tool-a",
                State = RuntimeRunState.Succeeded
            }
        }, default);
        Assert.AreEqual(results[0], await Review(request));
        StringAssert.Contains((await Review(Guid.NewGuid()))!.Prompt, "tool-b");
        var exhausted = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => Review(Guid.NewGuid()));
        Assert.AreEqual("tool-b", exhausted.RequiredToolId);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public async Task RequiredFlowStepCannotBeOmittedUnlessItsBranchWasNotTaken(bool child, bool needsReview)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var tenant = Guid.NewGuid();
        await fixture.Service.CreateAsync(Workspace, tenant, RuntimeAssignmentTargetKind.FlowRun,
            fixture.RunId, "microsoft-agent-framework", "1.0", "1.0", "material", "sha256:flow", default);
        var claim = await fixture.ClaimRequiredAsync();
        var runId = child ? "child" : fixture.RunId;
        if (child) await fixture.Service.RegisterChildFlowAsync(claim.Ownership, runId, default);
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new TransformFlowStepDefinition { Name = "decide", Mapping = JsonSerializer.SerializeToElement(new { route = "${input.route}" }) },
                new ConditionFlowStepDefinition { Name = "check", Left = "${steps.decide.output.route}", Right = "review" },
                new AgentFlowStepDefinition { Name = "review", Agent = new("reviewer"), RequiredToolCalls = ["tool"] },
                new OutputFlowStepDefinition { Name = "output", Outcome = FlowOutputOutcome.Success }
            ],
            Transitions =
            [
                new("start", "input", "completed", "decide"), new("next", "decide", "completed", "check"),
                new("review-it", "check", "true", "review"),
                new("skip", "check", "false", "output"), new("end", "review", "success", "output")
            ]
        };
        var version = new FlowVersion(ResourceScopeRef.Workspace(Workspace.Value), new("flow"), "1", null,
            new DirectFlowDefinition(new(FlowTargetKind.Agent, "reviewer")), new Dictionary<string, string>(), fixture.Clock.GetUtcNow(), graph);
        var material = new RuntimeRootFlowExecutionMaterial("material", "1.0", "sha256:flow", Workspace, tenant, Guid.NewGuid(),
            runId, "flow", "default", "1", "hash", JsonSerializer.SerializeToElement(new { route = needsReview ? "review" : "skip" }),
            JsonSerializer.SerializeToElement(version, JsonSerializerOptions.Web), [])
        {
            StepRequiredToolCalls = new Dictionary<string, IReadOnlyList<string>> { ["review"] = ["tool"] }
        };
        using var operations = new RuntimeWorkerOperationGateway(null!, null!, null!, null!, null!, null!, null!,
            null!, null!, fixture.Clock, null!, NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var service = new RuntimeWorkerExecutionService(fixture.Service, new ContextFlowResolver(material), operations,
            new RuntimeWorkerLeaseOptions(), fixture.LeaseGuards, clock: fixture.Clock);
        var terminal = new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid());
        var finish = new RuntimeAssignmentExecutionEvent
        {
            EventId = Guid.NewGuid(),
            RunId = runId,
            Kind = "RunCompleted",
            AttemptEventSequence = 1,
            OccurredAt = fixture.Clock.GetUtcNow(),
            Payload = JsonSerializer.SerializeToElement(new { status = "succeeded" })
        };
        var rejected = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            service.AppendEventsAsync(claim.Ownership, [finish], default));
        Assert.AreEqual("required_tool_evidence_unavailable", rejected.Code);
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => service.CompleteAsync(claim.Ownership, terminal, default));

        async Task<RuntimeAssignmentExecutionEvent> Step(string name, string type, int sequence, string? selectedTransition, object? output)
        {
            var step = await fixture.Service.OpenStepExecutionAsync(claim.Ownership, runId, "1", "hash", name, name, type, sequence, default);
            return finish with
            {
                EventId = Guid.NewGuid(),
                Kind = "StepCompleted",
                AttemptEventSequence = sequence,
                StepExecutionId = step.Id,
                Payload = JsonSerializer.SerializeToElement(new { status = "succeeded", selectedTransition, output })
            };
        }
        var input = await Step("input", "input", 1, "start", null);
        var transform = await Step("decide", "transform", 2, "next", material.Input);
        var check = await Step("check", "condition", 3, "review-it", true);
        var end = await Step("output", "output", 4, null, false);
        finish = finish with
        {
            AttemptEventSequence = 5,
            Payload = JsonSerializer.SerializeToElement(new { status = "succeeded", outputName = "output", output = false })
        };
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            service.AppendEventsAsync(claim.Ownership, [input, transform, check, end, finish], default));
        check = check with { Payload = JsonSerializer.SerializeToElement(new { status = "succeeded", selectedTransition = "skip", output = false }) };
        if (needsReview)
        {
            await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
                service.AppendEventsAsync(claim.Ownership, [input, transform, check, end, finish], default));
            var changed = transform with
            {
                Payload = JsonSerializer.SerializeToElement(new
                { status = "succeeded", selectedTransition = "next", output = new { route = "skip" } })
            };
            await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
                service.AppendEventsAsync(claim.Ownership, [input, changed, check, end, finish], default));
            var failed = check with
            {
                Payload = JsonSerializer.SerializeToElement(new
                { status = "failed", selectedTransition = "skip", output = false })
            };
            await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
                service.AppendEventsAsync(claim.Ownership, [input, transform, failed, end, finish], default));
            await service.AppendEventsAsync(claim.Ownership, [input, transform, failed, end], default);
            await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
                service.CompleteAsync(claim.Ownership, terminal, default));
            return;
        }
        if (child)
        {
            var forged = finish with { Payload = JsonSerializer.SerializeToElement(new { status = "succeeded", outputName = "output", output = true }) };
            await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
                service.AppendEventsAsync(claim.Ownership, [input, transform, check, end, forged], default));
            var otherExit = finish with { Payload = JsonSerializer.SerializeToElement(new { status = "succeeded", outputName = "other", output = false }) };
            await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
                service.AppendEventsAsync(claim.Ownership, [input, transform, check, end, otherExit], default));
        }
        await service.AppendEventsAsync(claim.Ownership, [input, transform, check, end, finish], default);
        if (!child)
            Assert.AreEqual(RuntimeRunState.Succeeded, (await service.CompleteAsync(claim.Ownership, terminal, default)).RunState);
    }

    [TestMethod]
    public async Task RequiredFlowToolEvidenceBelongsToTheLogicalStepAndAgentRevision()
    {
        var path = Path.Combine(Path.GetTempPath(), $"agentstration-required-tool-{Guid.NewGuid():N}.db");
        try
        {
            var services = new ServiceCollection().AddSingleton(TimeProvider.System);
            services.AddSqliteFlowStorage($"Data Source={path};Pooling=False");
            await using var provider = services.BuildServiceProvider();
            var journal = provider.GetRequiredService<IFlowRepository>();
            await journal.InitializeAsync(default);
            var gateway = new RuntimeWorkerOperationGateway(null!, null!, null!, null!, journal, null!, null!,
                null!, null!, TimeProvider.System, null!, NullLogger<RuntimeWorkerOperationGateway>.Instance);
            var scope = ResourceScopeRef.Workspace(Workspace.Value);
            var otherScope = ResourceScopeRef.Workspace(Guid.NewGuid());
            const string runId = "flowrun-required";
            const string revision = "agent-revision";
            const string step = "review";
            const string tool = "verification";
            var resumedExecution = Guid.NewGuid();
            var resumedTurn = Guid.NewGuid();
            Task Append(ResourceScopeRef owner, string run, string node, string agent, FlowRunEventType outcome, string? invocation = null) =>
                journal.AppendRunEventAsync(new(owner, run, 0, outcome, node, JsonSerializer.SerializeToElement(new
                {
                    ToolId = tool,
                    AgentRevisionId = agent,
                    InvocationId = invocation ?? $"awp:{Guid.NewGuid():D}:{Guid.NewGuid():D}",
                    ErrorCode = outcome == FlowRunEventType.ToolCallFailed ? "tool_denied" : null
                }), DateTimeOffset.UtcNow), default);
            Task Validate() => gateway.ValidateRequiredToolCallsAsync(scope, runId, resumedExecution, step,
                revision, [resumedTurn], [tool], default);

            await Append(otherScope, runId, step, revision, FlowRunEventType.ToolCallCompleted);
            await Append(scope, "another-run", step, revision, FlowRunEventType.ToolCallCompleted);
            await Append(scope, runId, "another-step", revision, FlowRunEventType.ToolCallCompleted);
            await Append(scope, runId, step, "another-revision", FlowRunEventType.ToolCallCompleted);
            await Append(scope, runId, step, revision, FlowRunEventType.ToolCallCompleted,
                $"awp:{resumedTurn:D}:{Guid.NewGuid():D}:relay:{Guid.NewGuid():N}");
            var missing = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(Validate);
            Assert.AreEqual("required_tool_not_called", missing.Code);

            await Append(scope, runId, step, revision, FlowRunEventType.ToolCallStarted);
            await Append(scope, runId, step, revision, FlowRunEventType.ToolCallFailed);
            var failed = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(Validate);
            Assert.AreEqual("required_tool_call_failed", failed.Code);
            StringAssert.Contains(failed.Message, "tool_denied");

            await Append(scope, runId, step, revision, FlowRunEventType.ToolCallCompleted);
            await Validate();
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private sealed class DirectMaterialResolver(RuntimeDirectAgentExecutionMaterial material) : IRuntimeExecutionMaterialResolver
    {
        public Func<Task>? BeforeResolve { get; set; }
        public async Task<RuntimeExecutionMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken)
        {
            if (BeforeResolve is not null) await BeforeResolve();
            return material;
        }

        public Task<RuntimeFlowStepMaterial> ResolveStepAsync(RuntimeWorkerAssignment assignment, string flowRunId,
            string flowVersion, string flowDefinitionHash, string stepDefinitionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
