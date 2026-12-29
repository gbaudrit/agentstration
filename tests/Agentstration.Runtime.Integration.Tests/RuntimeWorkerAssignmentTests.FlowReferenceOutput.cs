using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Schemas;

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
        var assignment = (await fixture.ClaimRequiredAsync()).Assignment;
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

    private sealed class TestFlowOutputContracts(ResourceScopeRef scope, string runId, ResolvedDataContract contract)
        : IRuntimeFlowReferenceOutputContracts
    {
        public Task<ResolvedDataContract?> ResolveAsync(ResourceScopeRef actualScope, string actualRunId, string? outputName,
            CancellationToken cancellationToken)
        {
            Assert.AreEqual(scope, actualScope);
            Assert.AreEqual(runId, actualRunId);
            Assert.AreEqual("result", outputName);
            return Task.FromResult<ResolvedDataContract?>(contract);
        }
    }
}
