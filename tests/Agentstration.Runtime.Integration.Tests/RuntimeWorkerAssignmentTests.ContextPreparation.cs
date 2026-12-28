using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Flows;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Runtime.Worker.MicrosoftAgentFramework;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BeforeReplacementRetentionRespectsSecretInputRestrictions(bool hasSecrets)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        const string runId = "flowrun-capture-policy";
        var tenant = Guid.NewGuid();
        await fixture.Service.CreateAsync(Workspace, tenant, RuntimeAssignmentTargetKind.FlowRun,
            runId, "microsoft-agent-framework", "1.0", "1.0", "material", "digest", default);
        var worker = await fixture.ClaimRequiredAsync();
        var empty = JsonSerializer.SerializeToElement(new { });
        var agent = new RuntimeExecutionAgentMaterial("reviewer", "reviewer", Guid.NewGuid(), "reviewer", 1, "revision",
            "definition", "maf", "reviewer", "", "", "test-model", ResourceNamespace.Default, []);
        var material = new RuntimeRootFlowExecutionMaterial("material", "1.0", "digest", Workspace, tenant, Guid.NewGuid(),
            runId, "flow", "default", "1.0.0", "hash", empty, empty, [agent])
        {
            ContextParticipants = new Dictionary<string, IReadOnlyList<string>> { ["review"] = ["reviewer"] },
            HasSecretInputs = hasSecrets,
            PersistModelInputBeforeReplacement = true,
            PersistToolResponses = true
        };
        var execution = new RuntimeWorkerExecutionService(fixture.Service, new ContextFlowResolver(material),
            fixture.Operations, new(), fixture.LeaseGuards);
        var step = await execution.OpenStepExecutionAsync(worker.Ownership, Guid.NewGuid(), runId, material.FlowVersion,
            material.FlowDefinitionHash, "review", default);
        var turn = await execution.OpenTurnAsync(worker.Ownership, Guid.NewGuid(), runId, step.Id, "reviewer", default);
        fixture.Operations.ModelResponse = request =>
        {
            Assert.AreEqual(!hasSecrets, request.Options.PersistModelInputBeforeReplacement);
            Assert.AreEqual(!hasSecrets, request.AllowToolInputCapture);
            return new RuntimeGovernedModelResponse([], null, null, null, null);
        };

        await execution.InvokeModelAsync(worker.Ownership, "reviewer", turn.Id, turn.AttemptId,
            [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("test")])], [], default);
    }

    [TestMethod]
    public async Task RehydratedTurnMustStillBelongToItsAgentStepWithoutContextProviders()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        const string runId = "flowrun-two-agents";
        var tenant = Guid.NewGuid();
        _ = await fixture.Service.CreateAsync(Workspace, tenant, RuntimeAssignmentTargetKind.FlowRun,
            runId, "microsoft-agent-framework", "1.0", "1.0", "material", "digest", default);
        var worker = await fixture.ClaimRequiredAsync();
        var empty = JsonSerializer.SerializeToElement(new { });
        var allowed = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["review"] = ["reviewer"],
            ["prepare"] = ["author"]
        };
        var material = new RuntimeRootFlowExecutionMaterial("material", "1.0", "digest", Workspace, tenant, Guid.NewGuid(),
            runId, "flow", "default", "1.0.0", "hash", empty, empty, [Agent("reviewer"), Agent("author")])
        { ContextParticipants = allowed };
        var resolver = new ContextFlowResolver(material);
        var execution = new RuntimeWorkerExecutionService(fixture.Service, resolver, fixture.Operations, new(), fixture.LeaseGuards);
        var step = await execution.OpenStepExecutionAsync(worker.Ownership, Guid.NewGuid(), runId, material.FlowVersion,
            material.FlowDefinitionHash, "review", default);

        await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
            execution.OpenTurnAsync(worker.Ownership, Guid.NewGuid(), runId, step.Id, "author", default));
        var turn = await execution.OpenTurnAsync(worker.Ownership, Guid.NewGuid(), runId, step.Id, "reviewer", default);
        var persisted = (await fixture.Assignments.GetAsync(Workspace, worker.Assignment.Id, default))!.Value;
        Assert.AreEqual(turn, persisted.Turns.Single());

        // Simulate a previously accepted Turn whose participant no longer matches the resolved step.
        allowed["review"] = ["author"];
        var denied = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
            execution.InvokeToolAsync(worker.Ownership, "reviewer", turn.Id, turn.AttemptId, Guid.NewGuid(),
                "reviewer-private", empty, Guid.NewGuid(), default));
        Assert.AreEqual("execution_coordinate_invalid", denied.Code);
        Assert.AreEqual(0, fixture.Operations.ToolInvocations);

        RuntimeExecutionAgentMaterial Agent(string name) =>
            new(name, name, Guid.NewGuid(), name, 1, "revision", "definition", "maf", name, "", "",
                "test-model", ResourceNamespace.Default,
                [new(name + "-private", ResourceNamespace.Default, "read", null, empty, null, false,
                    "fixture-provider", ResourceNamespace.Default, "read")]);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task ApprovedFlowPreparationSurvivesReassignmentOnlyWithCurrentAuthority(bool requiresApproval, bool revoke)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var (firstWorker, material) = await CreateContextFlowAsync(fixture, requiresApproval);
        var scope = firstWorker.Ownership.ExecutionScopeRef;
        var runId = material.RunId;
        var principal = material.PrincipalId;
        var revoked = false;
        var resolver = new ContextFlowResolver(material)
        {
            Authorize = () =>
            {
                if (revoked) throw new RuntimeExecutionMaterialException("required_context_unavailable", "The context is no longer authorized.");
            }
        };
        var execution = new RuntimeWorkerExecutionService(fixture.Service, resolver,
            fixture.Operations, new(), fixture.LeaseGuards, new FixturePayloads(), fixture.Clock,
            executionStates: fixture.ExecutionStates);
        var run = PreparedGraph(firstWorker.Assignment, principal);
        var graph = run.DefinitionSnapshot.Graph!;
        var participant = AwpAssignmentExecutorTests.AgentMaterial() with { ParticipantId = "review", AgentName = "reviewer" };
        var first = Worker(firstWorker.Ownership);
        await Assert.ThrowsExactlyAsync<AwpContextSuspendedException>(() =>
            AwpAssignmentExecutorTests.ExecuteGraphAsync(graph, run.Input, first, runId, agentMaterial: participant));
        Assert.IsEmpty(first.ModelRequests);
        Assert.AreEqual(1, first.FlowToolInvocationCount);
        var inputs = await fixture.Service.ListToolInputsAsync(scope, runId, default, RuntimeAssignmentTargetKind.FlowRun);
        if (requiresApproval)
            await fixture.Service.RespondToToolInputAsync(scope, runId, inputs.Single().Id, principal, true, default, RuntimeAssignmentTargetKind.FlowRun);
        else
            Assert.IsEmpty(inputs);
        var stored = (await fixture.Assignments.GetExactAsync(scope, firstWorker.Assignment.Id, default))!;
        var pending = stored.Value.DeferredBatch!.Calls.Single();
        Assert.AreEqual(requiresApproval, pending.Approval?.Decision?.Approved == true);
        var now = fixture.Clock.GetUtcNow();
        var leased = pending with { ExecutionId = Guid.NewGuid(), AttemptNumber = 1, DeadlineAt = pending.GetToolDeadline(now), LeaseExpiresAt = now.AddMinutes(1) };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(stored, leased, RuntimeAssignmentState.WaitingForTool, now, default));
        stored = (await fixture.Assignments.GetExactAsync(scope, firstWorker.Assignment.Id, default))!;
        var finished = leased with { ProtectedResult = JsonSerializer.Serialize("Reference ready"), LeaseExpiresAt = null };
        Assert.IsTrue(await fixture.Assignments.TryUpdateDeferredToolAsync(stored, finished, RuntimeAssignmentState.Pending, now, default));

        var secondWorker = await fixture.ClaimRequiredAsync();
        Assert.AreNotEqual(firstWorker.Ownership.WorkerId, secondWorker.Ownership.WorkerId);
        if (revoke)
        {
            // The replacement Worker cannot open a turn on the strength of the saved contribution.
            var step = await execution.OpenStepExecutionAsync(secondWorker.Ownership, Guid.NewGuid(), runId, material.FlowVersion,
                material.FlowDefinitionHash, "review", default);
            revoked = true;
            var denied = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() => execution.OpenTurnAsync(
                secondWorker.Ownership, Guid.NewGuid(), runId, step.Id, "review", default));
            Assert.AreEqual("required_context_unavailable", denied.Code);
            var retained = (await fixture.Assignments.GetExactAsync(scope, secondWorker.Assignment.Id, default))!.Value;
            Assert.IsEmpty(retained.Turns);
            Assert.AreEqual(0, fixture.Operations.ToolInvocations);
            return;
        }
        var steps = first.Events.Where(item => item.Kind == AwpExecutionEventKind.StepCompleted)
            .Select(item => new FlowStepRun
            {
                StepName = item.Location.FlowStep!.StepDefinitionId,
                StepType = item.Location.FlowStep.StepType,
                Status = FlowStepRunStatus.Succeeded,
                Output = item.Payload!.Value.GetProperty("output"),
                SelectedTransition = item.Payload.Value.GetProperty("selectedTransition").GetString()
            }).ToArray();
        var restored = RuntimeExecutionMaterialResolver.CompletedGraphSteps(secondWorker.Assignment, run with { Steps = steps });
        var previous = restored!.Value.Deserialize<FlowStepRun[]>(JsonSerializerOptions.Web)!;
        Assert.AreEqual("to-review", previous.Single(step => step.StepName == "notify").SelectedTransition);
        Assert.ThrowsExactly<RuntimeExecutionMaterialException>(() =>
            RuntimeExecutionMaterialResolver.CompletedGraphSteps(secondWorker.Assignment, run));

        var (result, resumedWorker) = await AwpAssignmentExecutorTests.ExecuteGraphAsync(graph, run.Input,
            Worker(secondWorker.Ownership), runId, agentMaterial: participant, completedSteps: previous);
        Assert.AreEqual(0, resumedWorker.FlowToolInvocationCount);
        Assert.HasCount(1, resumedWorker.ModelRequests);
        Assert.AreEqual("found", result.Output?.GetProperty("answer").GetString());
        var completed = (await fixture.Assignments.GetExactAsync(scope, secondWorker.Assignment.Id, default))!.Value;
        var reviews = completed.StepExecutions.Where(step => step.StepDefinitionId == "review").ToArray();
        Assert.HasCount(2, reviews);
        Assert.AreNotEqual(reviews[0].Id, reviews[1].Id);
        Assert.AreEqual(reviews[1].Id, completed.Turns.Single().StepExecutionId);
        Assert.AreEqual(0, fixture.Operations.ToolInvocations);

        AwpAssignmentExecutorTests.GraphHandler Worker(RuntimeAssignmentOwnershipProof proof) => new(AwpAssignmentExecutorTests.TestNow)
        {
            OpenRuntimeStepAsync = async (request, token) =>
            {
                var step = await execution.OpenStepExecutionAsync(proof, Guid.NewGuid(), request.FlowRunId, request.FlowVersion,
                    request.FlowDefinitionHash, request.StepDefinitionId, token);
                return new(AwpAssignmentExecutorTests.TestNow, new(step.FlowRunId, step.FlowVersion, step.FlowDefinitionHash,
                    step.StepDefinitionId, step.StepName, step.StepType, step.DefinitionPosition, new(step.Id)));
            },
            OpenRuntimeTurnAsync = async (request, token) =>
            {
                var stepId = request.FlowStep!.StepExecutionId.Value;
                await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
                    execution.OpenTurnAsync(proof, Guid.NewGuid(), request.RunId, stepId, "other", token));
                if (proof == firstWorker.Ownership)
                    Assert.IsEmpty(await fixture.Service.ListToolInputsAsync(scope, runId, token, RuntimeAssignmentTargetKind.FlowRun));
                try
                {
                    var turn = await execution.OpenTurnAsync(proof, Guid.NewGuid(), request.RunId, stepId, request.ParticipantId, token);
                    return new(AwpAssignmentExecutorTests.TestNow, new(new(turn.Id), new(new(turn.AttemptId), turn.AttemptNumber), turn.ParticipantId));
                }
                catch (RuntimeAssignmentException exception) when (exception.Code == RuntimeAssignmentErrorCodes.ExecutionSuspended)
                {
                    return null;
                }
            }
        };
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeniedPreparationStopsLaterProvidersAndReassignmentCannotOpenATurn(bool secondRequiresApproval)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var (first, original) = await CreateContextFlowAsync(fixture, true);
        var agent = original.Agents[0];
        var provider = agent.ContextPreparations.Single();
        var next = provider with
        {
            Name = "follow-up",
            Digest = "other",
            Tool = provider.Tool with { Id = "second", Uid = Guid.NewGuid(), RequiresApproval = secondRequiresApproval }
        };
        var material = original with { Agents = [agent with { ContextPreparations = [provider, next] }] };
        var resolver = new ContextFlowResolver(material);
        var scope = first.Ownership.ExecutionScopeRef;
        var execution = new RuntimeWorkerExecutionService(fixture.Service, resolver, fixture.Operations, new(),
            fixture.LeaseGuards, new FixturePayloads(), fixture.Clock, executionStates: fixture.ExecutionStates);
        async Task OpenReviewAsync(RuntimeAssignmentOwnershipProof proof)
        {
            var step = await execution.OpenStepExecutionAsync(proof, Guid.NewGuid(), material.RunId, material.FlowVersion,
                material.FlowDefinitionHash, "review", default);
            await execution.OpenTurnAsync(proof, Guid.NewGuid(), material.RunId, step.Id, "review", default);
        }

        var suspended = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => OpenReviewAsync(first.Ownership));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.ExecutionSuspended, suspended.Code);
        var approval = (await fixture.Service.ListToolInputsAsync(scope, material.RunId, default, RuntimeAssignmentTargetKind.FlowRun)).Single();
        Assert.AreEqual(provider.Tool.Id, approval.ToolId);
        await fixture.Service.RespondToToolInputAsync(scope, material.RunId, approval.Id, material.PrincipalId, false, default,
            RuntimeAssignmentTargetKind.FlowRun);
        var dispatcher = new RuntimeDeferredToolExecutor(fixture.Assignments, resolver, fixture.Operations,
            new FixturePayloads(), fixture.Availability, fixture.LeaseGuards,
            new ControlledExecutionScope((_, _) => ValueTask.CompletedTask), fixture.Clock,
            NullLogger<RuntimeDeferredToolExecutor>.Instance);
        await dispatcher.DrainAsync(default);
        await dispatcher.DrainAsync(default);

        Assert.AreEqual(0, fixture.Operations.ToolInvocations);
        var resumed = await fixture.ClaimRequiredAsync();
        var batch = resumed.Assignment.DeferredBatch!;
        Assert.IsNull(batch.Next);
        Assert.AreEqual("deferred_tool_approval_denied", batch.Calls[0].OutcomeCode);
        Assert.IsNull(batch.Calls[1].ExecutionId);
        Assert.AreEqual(approval.Id, (await fixture.Service.ListToolInputsAsync(scope, material.RunId, default,
            RuntimeAssignmentTargetKind.FlowRun)).Single().Id);
        var unavailable = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() => OpenReviewAsync(resumed.Ownership));
        Assert.AreEqual("required_context_unavailable", unavailable.Code);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RequiredContextSurvivesRestartOnlyWhileThePreparedQueryRemainsAuthorized(bool revokeQuery) =>
        ResumeRequiredContextAsync(revokeQuery, null);

    [TestMethod]
    [DataRow("expired")]
    [DataRow("cancelled")]
    [DataRow("missing")]
    public Task IncompleteContextAfterRestartCannotReachInference(string interruption) =>
        ResumeRequiredContextAsync(false, interruption);

    private static async Task ResumeRequiredContextAsync(bool revokeQuery, string? interruption)
    {
        var path = Path.Combine(Path.GetTempPath(), $"agentstration-context-preparation-{Guid.NewGuid():N}.db");
        try
        {
            ClaimedRuntimeWorkerAssignment original;
            RuntimeRootFlowExecutionMaterial material;
            ContextFlowResolver resolver;
            RuntimeToolApprovalInput approval;
            var providerCalls = new List<string>();
            var queryIsAuthorized = true;

            await using (var before = await AssignmentFixture.CreateAsync(path))
            {
                (original, material) = await CreateContextFlowAsync(before, false);
                var agent = material.Agents[0];
                var first = agent.ContextPreparations.Single();
                var second = first with
                {
                    Name = "refresh",
                    Digest = "refresh-digest",
                    Tool = first.Tool with { Id = "refresh", Uid = Guid.NewGuid(), RequiresApproval = true }
                };
                material = material with { Agents = [agent with { ContextPreparations = [first, second] }] };
                resolver = new ContextFlowResolver(material)
                {
                    Authorize = () =>
                    {
                        if (!queryIsAuthorized)
                            throw new RuntimeExecutionMaterialException("required_context_unavailable", "The prepared Query is no longer authorized.");
                    }
                };
                var execution = Execution(before, resolver);
                var step = await OpenStepAsync(execution, original.Ownership, material);
                var suspended = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => execution.OpenTurnAsync(
                    original.Ownership, Guid.NewGuid(), material.RunId, step.Id, "review", default));
                Assert.AreEqual(RuntimeAssignmentErrorCodes.ExecutionSuspended, suspended.Code);
                var dispatcher = Dispatcher(before, resolver);
                await dispatcher.DrainAsync(default);
                await dispatcher.DrainAsync(default);
                approval = (await before.Service.ListToolInputsAsync(original.Ownership.ExecutionScopeRef, material.RunId,
                    default, RuntimeAssignmentTargetKind.FlowRun)).Single();
                Assert.AreEqual(second.Tool.Id, approval.ToolId);
                CollectionAssert.AreEqual(new[] { "reference" }, providerCalls);
                Assert.IsEmpty((await before.Assignments.GetExactAsync(original.Ownership.ExecutionScopeRef,
                    original.Assignment.Id, default))!.Value.Turns);
            }

            await using var after = await AssignmentFixture.CreateAsync(path);
            var scope = original.Ownership.ExecutionScopeRef;
            Assert.AreEqual(approval.Id, (await after.Service.ListToolInputsAsync(scope, material.RunId, default,
                RuntimeAssignmentTargetKind.FlowRun)).Single().Id);
            var modelRequests = new List<RuntimeGovernedModelRequest>();
            after.Operations.ModelResponse = request =>
            {
                modelRequests.Add(request);
                return new([], null, null, null, null);
            };
            Task ApproveAsync() => after.Service.RespondToToolInputAsync(scope, material.RunId, approval.Id,
                material.PrincipalId, true, default, RuntimeAssignmentTargetKind.FlowRun);
            var resumedDispatcher = Dispatcher(after, resolver);
            if (interruption == "cancelled")
            {
                await after.Service.RequestCancellationExactAsync(scope, original.Assignment.Id, default);
                var late = await Assert.ThrowsExactlyAsync<RuntimeRunValidationException>(ApproveAsync);
                Assert.AreEqual("tool_approval_not_found", late.Code);
                await resumedDispatcher.DrainAsync(default);
                var cancelled = (await after.Assignments.GetExactAsync(scope, original.Assignment.Id, default))!.Value;
                Assert.AreEqual(RuntimeAssignmentState.Cancelled, cancelled.State);
                Assert.IsEmpty(cancelled.Turns);
                Assert.IsEmpty(modelRequests);
                CollectionAssert.AreEqual(new[] { "reference" }, providerCalls);
                return;
            }
            if (interruption == "expired")
            {
                after.Clock.Advance(approval.ExpiresAt - after.Clock.GetUtcNow());
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(ApproveAsync);
            }
            else
                await ApproveAsync();
            await resumedDispatcher.DrainAsync(default);
            var replacement = await after.ClaimRequiredAsync();
            Assert.AreNotEqual(original.Ownership.WorkerId, replacement.Ownership.WorkerId);
            if (interruption == "expired")
            {
                Assert.AreEqual("deferred_tool_approval_expired", replacement.Assignment.DeferredBatch!.Calls[1].OutcomeCode);
                await Assert.ThrowsExactlyAsync<RuntimeRunValidationException>(ApproveAsync);
            }
            queryIsAuthorized = !revokeQuery;
            var resumed = Execution(after, resolver);
            var resumedStep = await OpenStepAsync(resumed, replacement.Ownership, material);
            if (revokeQuery || interruption is not null)
            {
                var denied = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() => resumed.OpenTurnAsync(
                    replacement.Ownership, Guid.NewGuid(), material.RunId, resumedStep.Id, "review", default));
                Assert.AreEqual("required_context_unavailable", denied.Code);
                Assert.IsEmpty(modelRequests);
                Assert.IsEmpty((await after.Assignments.GetExactAsync(scope, original.Assignment.Id, default))!.Value.Turns);
                CollectionAssert.AreEqual(interruption == "expired" ? new[] { "reference" } : new[] { "reference", "refresh" }, providerCalls);
                return;
            }
            var messages = new RuntimeGovernedModelMessage[] { new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("Summarize")]) };
            var turn = await resumed.OpenTurnAsync(replacement.Ownership, Guid.NewGuid(), material.RunId, resumedStep.Id, "review", default);
            await resumed.InvokeModelAsync(replacement.Ownership, "review", turn.Id, turn.AttemptId, messages, [], default);
            await resumed.InvokeModelAsync(replacement.Ownership, "review", turn.Id, turn.AttemptId, messages, [], default);
            Assert.HasCount(2, modelRequests);
            foreach (var request in modelRequests)
                CollectionAssert.AreEqual(new[] { "reference ready", "refresh ready" }, request.PreparedContext.ToArray());
            await resumedDispatcher.DrainAsync(default);
            CollectionAssert.AreEqual(new[] { "reference", "refresh" }, providerCalls);

            RuntimeDeferredToolExecutor Dispatcher(AssignmentFixture fixture, ContextFlowResolver materials)
            {
                fixture.Operations.DeferredResponse = request =>
                {
                    var name = request.ContextPreparation!.Name;
                    providerCalls.Add(name);
                    return JsonSerializer.SerializeToElement(interruption == "missing" && name == "refresh" ? "" : name + " ready");
                };
                return new(fixture.Assignments, materials, fixture.Operations, new FixturePayloads(), fixture.Availability,
                    fixture.LeaseGuards, new ControlledExecutionScope((_, _) => ValueTask.CompletedTask), fixture.Clock,
                    NullLogger<RuntimeDeferredToolExecutor>.Instance);
            }
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }

        static RuntimeWorkerExecutionService Execution(AssignmentFixture fixture, ContextFlowResolver materials) =>
            new(fixture.Service, materials, fixture.Operations, new(), fixture.LeaseGuards,
                new FixturePayloads(), fixture.Clock, new() { ApprovalTimeout = TimeSpan.FromSeconds(30) }, fixture.ExecutionStates);

        static Task<RuntimeAssignmentStepExecution> OpenStepAsync(RuntimeWorkerExecutionService execution, RuntimeAssignmentOwnershipProof ownership,
            RuntimeRootFlowExecutionMaterial material) => execution.OpenStepExecutionAsync(ownership, Guid.NewGuid(), material.RunId,
                material.FlowVersion, material.FlowDefinitionHash, "review", default);
    }

    private static async Task<(ClaimedRuntimeWorkerAssignment Worker, RuntimeRootFlowExecutionMaterial Material)>
        CreateContextFlowAsync(AssignmentFixture fixture, bool requiresApproval)
    {
        var runId = $"flowrun-{Guid.NewGuid():N}";
        var tenant = Guid.NewGuid();
        var principal = Guid.NewGuid();
        const string digest = "sha256:flow-context";
        _ = await fixture.Service.CreateAsync(Workspace, tenant, RuntimeAssignmentTargetKind.FlowRun,
            runId, "microsoft-agent-framework", "1.0", "1.0", $"material-{runId}", digest, default);
        var firstWorker = await fixture.ClaimRequiredAsync();
        var empty = JsonSerializer.SerializeToElement(new { });
        var tool = new RuntimeExecutionToolMaterial("reference", ResourceNamespace.Default, "reference", null, empty, null, requiresApproval,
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
            tenant, principal, runId, "root", "default", "1.0", "sha256:root", empty, empty,
            [agent, agent with { ParticipantId = "other" }])
        {
            ContextParticipants = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            { ["review"] = ["review"] }
        };
        return (firstWorker, material);
    }

    private static FlowRun PreparedGraph(RuntimeWorkerAssignment assignment, Guid principal)
    {
        var flow = new FlowId("root", ResourceNamespace.Default);
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new ToolFlowStepDefinition { Name = "notify", Tool = new("notification.send") },
                new AgentFlowStepDefinition { Name = "review", Agent = new("reviewer") },
                new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.notify.output}") }
            ],
            Transitions =
            [
                new("to-notify", "input", "completed", "notify"),
                new("to-review", "notify", "success", "review"),
                new("to-output", "review", "success", "output")
            ]
        };
        return new()
        {
            Id = assignment.TargetRunId,
            FlowId = flow,
            FlowVersion = "1.0",
            DefinitionHash = "sha256:root",
            Scope = new(assignment.TenantId, Workspace, principal),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = assignment.CreatedAt,
            DefinitionSnapshot = new(assignment.ExecutionScopeRef, flow, "1.0", null,
                new DirectFlowDefinition(new(FlowTargetKind.Agent, "unused")), new Dictionary<string, string>(),
                assignment.CreatedAt, graph, "sha256:root")
        };
    }

    private sealed class ContextFlowResolver(RuntimeRootFlowExecutionMaterial material) : IRuntimeExecutionMaterialResolver
    {
        public Action? Authorize { get; init; }

        public async Task<RuntimeExecutionMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken) =>
            await ResolveFlowRunAsync(assignment, material.RunId, cancellationToken);

        public Task<RuntimeRootFlowExecutionMaterial> ResolveFlowRunAsync(RuntimeWorkerAssignment assignment,
            string flowRunId, CancellationToken cancellationToken)
        {
            Authorize?.Invoke();
            return Task.FromResult(material);
        }

        public Task<RuntimeFlowStepMaterial> ResolveStepAsync(RuntimeWorkerAssignment assignment,
            string flowRunId, string flowVersion, string flowDefinitionHash, string stepDefinitionId, CancellationToken cancellationToken) =>
            Task.FromResult(new RuntimeFlowStepMaterial(flowRunId, flowVersion, flowDefinitionHash, stepDefinitionId, stepDefinitionId,
                stepDefinitionId switch { "input" => "input", "notify" => "tool", "output" => "output", _ => "agent" }, 0));
    }
}
