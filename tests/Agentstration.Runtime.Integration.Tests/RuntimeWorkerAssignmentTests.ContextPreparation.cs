using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    public async Task ApprovedFlowPreparationSurvivesReassignmentAndStepReopening()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var runId = $"flowrun-{Guid.NewGuid():N}";
        var tenant = Guid.NewGuid();
        var principal = Guid.NewGuid();
        var scope = ResourceScopeRef.Workspace(Workspace.Value);
        const string digest = "sha256:flow-context";
        _ = await fixture.Service.CreateAsync(Workspace, tenant, RuntimeAssignmentTargetKind.FlowRun,
            runId, "microsoft-agent-framework", "1.0", "1.0", $"material-{runId}", digest, default);
        var firstWorker = await fixture.ClaimRequiredAsync();
        var empty = JsonSerializer.SerializeToElement(new { });
        var tool = new RuntimeExecutionToolMaterial("reference", ResourceNamespace.Default, "reference", null, empty, null, true,
            "fixture-provider", ResourceNamespace.Default, "reference")
        {
            Uid = Guid.NewGuid(),
            Generation = 1
        };
        var agent = new RuntimeExecutionAgentMaterial("agent-material", "review", Guid.NewGuid(), "reviewer", 1, "revision",
            "definition", "maf", "Review", "", "", "test-model", ResourceNamespace.Default, [])
        {
            RevisionUid = Guid.NewGuid(),
            ContextPreparations = [new("reference", "fixture", tool, empty, "/text", 256)]
        };
        var material = new RuntimeRootFlowExecutionMaterial($"material-{runId}", "1.0", digest, Workspace,
            tenant, principal, runId, "flow", "default", "1.0.0", "flow-definition", empty, empty,
            [agent, agent with { ParticipantId = "other" }])
        {
            ContextParticipants = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            { ["review"] = ["review"] }
        };
        var execution = new RuntimeWorkerExecutionService(fixture.Service, new ContextFlowResolver(material),
            fixture.Operations, new(), fixture.LeaseGuards, new FixturePayloads(), fixture.Clock,
            executionStates: fixture.ExecutionStates);
        var first = await execution.OpenStepExecutionAsync(firstWorker.Ownership, Guid.NewGuid(), runId, material.FlowVersion,
            material.FlowDefinitionHash, "review", default);
        await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
            execution.OpenTurnAsync(firstWorker.Ownership, Guid.NewGuid(), runId, first.Id, "other", default));
        Assert.IsEmpty(await fixture.Service.ListToolInputsAsync(scope, runId, default, RuntimeAssignmentTargetKind.FlowRun));

        var suspended = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
            execution.OpenTurnAsync(firstWorker.Ownership, Guid.NewGuid(), runId, first.Id, "review", default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.ExecutionSuspended, suspended.Code);
        var approval = (await fixture.Service.ListToolInputsAsync(scope, runId, default, RuntimeAssignmentTargetKind.FlowRun)).Single();
        await fixture.Service.RespondToToolInputAsync(scope, runId, approval.Id, principal, true, default, RuntimeAssignmentTargetKind.FlowRun);
        var stored = (await fixture.Assignments.GetExactAsync(scope, firstWorker.Assignment.Id, default))!;
        var pending = stored.Value.DeferredBatch!.Calls.Single();
        Assert.IsTrue(pending.Approval!.Decision!.Approved);
        var now = fixture.Clock.GetUtcNow();
        var leased = pending with { ExecutionId = Guid.NewGuid(), AttemptNumber = 1, LeaseExpiresAt = now.AddMinutes(1) };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(stored, leased, RuntimeAssignmentState.WaitingForTool, now, default));
        stored = (await fixture.Assignments.GetExactAsync(scope, firstWorker.Assignment.Id, default))!;
        var finished = leased with { ProtectedResult = JsonSerializer.Serialize("Reference ready"), LeaseExpiresAt = null };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(stored, finished, RuntimeAssignmentState.Pending, now, default));

        var secondWorker = await fixture.ClaimRequiredAsync();
        Assert.AreNotEqual(firstWorker.Ownership.WorkerId, secondWorker.Ownership.WorkerId);
        var reopened = await execution.OpenStepExecutionAsync(secondWorker.Ownership, Guid.NewGuid(), runId, material.FlowVersion,
            material.FlowDefinitionHash, "review", default);
        Assert.AreNotEqual(first.Id, reopened.Id);
        var resumed = await execution.OpenTurnAsync(secondWorker.Ownership, Guid.NewGuid(), runId, reopened.Id, "review", default);
        Assert.AreEqual(reopened.Id, resumed.StepExecutionId);
        Assert.AreEqual(0, fixture.Operations.ToolInvocations);
    }

    private sealed class ContextFlowResolver(RuntimeRootFlowExecutionMaterial material) : IRuntimeExecutionMaterialResolver
    {
        public Task<RuntimeExecutionMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken) =>
            Task.FromResult<RuntimeExecutionMaterial>(material);

        public Task<RuntimeRootFlowExecutionMaterial> ResolveFlowRunAsync(RuntimeWorkerAssignment assignment,
            string flowRunId, CancellationToken cancellationToken) => Task.FromResult(material);

        public Task<RuntimeFlowStepMaterial> ResolveStepAsync(RuntimeWorkerAssignment assignment,
            string flowRunId, string flowVersion, string flowDefinitionHash, string stepDefinitionId, CancellationToken cancellationToken) =>
            Task.FromResult(new RuntimeFlowStepMaterial(flowRunId, flowVersion, flowDefinitionHash, stepDefinitionId, stepDefinitionId, "agent", 0));
    }
}
