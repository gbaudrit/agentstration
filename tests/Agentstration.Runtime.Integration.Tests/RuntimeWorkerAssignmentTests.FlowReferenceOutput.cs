using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Schemas;
using Moq;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    public async Task ValidatesTheAcceptedRootFlowOutputBeforeSuccess()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        const string flowRunId = "flow-reference-output";
        var tenant = Guid.NewGuid();
        var principal = Guid.NewGuid();
        await fixture.Service.CreateAsync(Workspace, tenant, RuntimeAssignmentTargetKind.FlowRun,
            flowRunId, "microsoft-agent-framework", "1.0", "1.0", $"material-{flowRunId}", "reference-output", default);
        var claim = await fixture.ClaimRequiredAsync();
        var assignment = claim.Assignment;
        var materials = new ContextFlowResolver(new(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest, assignment.WorkspaceId, tenant, principal, flowRunId,
            "flow", "default", "1", "flow", JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), []));
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, new ReferenceTestProtector(), fixture.Clock);
        var run = new RuntimeReferenceRun(assignment.ExecutionScopeRef, flowRunId, assignment.Id, principal, false);
        var handles = await registry.RegisterAsync(run,
            [new("FlowInputs", "/first", "C1234"), new("FlowInputs", "/second", "too-long")], default);
        var contract = DataContracts.Declared(JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{
                "value":{"type":"string","maxLength":5,"x-agentstration.acceptReference":true}
            },"required":["value"]}
            """), "flow/output");
        var finalizer = new RuntimeReferenceFinalizer(fixture.Runs, materials, registry, fixture.Clock,
            new TestFlowOutputContracts(assignment.ExecutionScopeRef, flowRunId, contract!));
        var command = new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid())
        {
            Candidate = JsonSerializer.SerializeToElement(new { value = "C0000" })
        };
        var accepted = await finalizer.ValidateAsync(WithOutput(handles[0]), command, default);
        Assert.AreEqual(RuntimeAssignmentTerminalOutcome.Succeeded, accepted.Outcome);
        var denied = await finalizer.ValidateAsync(WithOutput(handles[1]), command, default);
        Assert.AreEqual(RuntimeAssignmentTerminalOutcome.Failed, denied.Outcome);
        Assert.AreEqual("reference_output_contract_invalid", denied.ErrorCode);
        Assert.DoesNotContain("too-long", JsonSerializer.Serialize(denied));

        // A registered server processor receives the accepted symbolic event, never the
        // alternative Worker terminal command. Only the transformed alias survives replay.
        var processor = new TestOutputProcessor("trim-v1", 1, input => JsonSerializer.SerializeToElement(new
        {
            value = input.GetProperty("value").GetString()!.Trim()
        }));
        var pipeline = new RuntimeOutputPipeline([processor]);
        var processing = new RuntimeReferenceFinalizer(fixture.Runs, materials, registry, fixture.Clock,
            new TestFlowOutputContracts(assignment.ExecutionScopeRef, flowRunId, contract!, pipeline.Plan(assignment.TargetKind)), pipeline);
        var invalid = await processing.ValidateAsync(WithOutput("  " + handles[1]), command, default);
        Assert.AreEqual("reference_output_contract_invalid", invalid.ErrorCode);
        Assert.IsNull(invalid.SymbolicFlowOutput);
        await fixture.Service.AppendEventsAsync(claim.Ownership, WithOutput("  " + handles[0]).ExecutionEvents, default);
        await fixture.Service.CompleteAsync(claim.Ownership, command, default, processing);
        var persisted = (await fixture.Assignments.GetExactAsync(assignment.ExecutionScopeRef, assignment.Id, default))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.Succeeded, persisted.State);
        Assert.AreEqual(handles[0], persisted.SymbolicFlowOutput!.Value.GetProperty("value").GetString());
        Assert.DoesNotContain("C1234", JsonSerializer.Serialize(persisted));
        var transient = new DirectExecutionPayloadPersistence(fixture.Clock).Store(persisted with { TransientPayloads = true });
        Assert.IsNull(transient.SymbolicFlowOutput);
        Assert.DoesNotContain(handles[0], JsonSerializer.Serialize(transient));

        var presentation = new FlowRunReferencePresentation(new(registry, fixture.Assignments), registry,
            Mock.Of<IFlowRunExecutionScope>(), pipeline);
        var graph = PreparedGraph(assignment, principal);
        Assert.IsFalse(RuntimeFlowReferenceOutputContracts.RequiresBuffering(graph));
        graph = graph with { FullResponseProcessorIds = presentation.FullResponseProcessorIds };
        var delta = new FlowRunEvent(assignment.ExecutionScopeRef, flowRunId, 1, FlowRunEventType.StepOutputDelta,
            "review", JsonSerializer.SerializeToElement(new { content = "withheld" }), assignment.CreatedAt)
            { ResponseTurnAttemptId = Guid.NewGuid(), RequiresResponsePresentation = true };
        var completed = new FlowRunEvent(assignment.ExecutionScopeRef, flowRunId, 2, FlowRunEventType.FlowRunCompleted,
            null, persisted.SymbolicFlowOutput, assignment.CreatedAt);
        var events = await presentation.PresentEventsAsync(graph, graph.Scope, [delta, completed], 0, default);
        Assert.IsNull(events[0].Payload);
        Assert.AreEqual("C1234", events[1].Payload!.Value.GetProperty("value").GetString());

        RuntimeWorkerAssignment WithOutput(string alias) => assignment with
        {
            ExecutionEvents = [new RuntimeAssignmentExecutionEvent
            {
                EventId = Guid.NewGuid(),
                AttemptEventSequence = 1,
                OccurredAt = fixture.Clock.GetUtcNow(),
                Kind = "RunCompleted",
                RunId = flowRunId,
                Payload = JsonSerializer.SerializeToElement(new { outputName = "result", output = new { value = alias } })
            }]
        };
    }

    private sealed class TestFlowOutputContracts(ResourceScopeRef scope, string runId, ResolvedDataContract contract,
        IReadOnlyList<string>? ids = null)
        : IRuntimeFlowReferenceOutputContracts
    {
        public Task<RuntimeFlowOutputPlan?> ResolveAsync(ResourceScopeRef actualScope, string actualRunId, string? outputName,
            CancellationToken cancellationToken)
        {
            Assert.AreEqual(scope, actualScope);
            Assert.AreEqual(runId, actualRunId);
            Assert.AreEqual("result", outputName);
            return Task.FromResult<RuntimeFlowOutputPlan?>(new(contract, ids));
        }
    }
}
