using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Schemas;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    [DataRow(false, null, true)]
    [DataRow(true, null, false)]
    public async Task PublishedDeferredFlowToolReleasesTheOnlyWorkerSlot(bool cancelParent, bool? persistToolPayloads,
        bool persistToolPayloadsByDefault)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        using var probe = new DeferredKnowledgeProbe();
        await using var factory = DeferredFlowFactory(probe, persistToolPayloadsByDefault: persistToolPayloadsByDefault);
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var flowId = new FlowId("delayed-echo");
        var tool = await PublishDeferredFlowEchoAsync(factory.Services, flowId, "deferred-flow-echo", ct);
        var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "flow-tool-caller",
            [tool], ct);
        using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = new(agent.Name, agent.Generation) { ScopeRef = Owner, ResourceUid = agent.Uid },
            ExecutionScopeRef = Owner,
            Execution = new() { PersistToolArguments = persistToolPayloads, PersistToolResponses = persistToolPayloads },
            Input = new() { Messages = [new(RuntimeMessageRole.User, "Use the assigned Tool exactly once.\nCase: flow-echo\nArguments: {\"message\":\"one eligible slot\"}")] }
        }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        var run = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
        var runtimeRuns = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
        var scope = new FlowRunScope(run.Scope.TenantId, run.Scope.WorkspaceId, run.Scope.PrincipalId) { LogicalScopeRef = Owner };
        var flowRuns = factory.Services.GetRequiredService<FlowRunService>();
        if (cancelParent)
        {
            var waiting = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
            while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned)
            {
                await Task.Delay(25, ct);
                waiting = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
            }
            Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State);
            await worker.DisposeAsync();
            var childrenBeforeCancellation = await flowRuns.ListAsync(flowId, null, 0, 10, scope, ct);
            while (childrenBeforeCancellation.Items.Count == 0)
            {
                await Task.Delay(50, ct);
                childrenBeforeCancellation = await flowRuns.ListAsync(flowId, null, 0, 10, scope, ct);
            }
            var submittedChild = childrenBeforeCancellation.Items.Single().Value;
            Assert.AreEqual(FlowRunStatus.Pending, submittedChild.Status);
            Assert.AreEqual(waiting.Id.Value, submittedChild.ToolInvocationOwner?.AssignmentId);
            Assert.AreEqual(waiting.DeferredBatch?.Next?.Id, submittedChild.ToolInvocationOwner?.ToolCallId);
            using var cancelled = await client.PostAsync($"/api/runtime/runs/{run.Id}/cancel", null, ct);
            Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync(ct));
            await using var otherWorker = await AwpTestWorker.StartAsync(factory);
            while (!submittedChild.Status.IsTerminal())
            {
                await Task.Delay(50, ct);
                submittedChild = (await flowRuns.GetAsync(submittedChild.Id, scope, ct))!.Value;
            }
            Assert.AreEqual(FlowRunStatus.Cancelled, submittedChild.Status);
            var childAssignment = (await assignments.GetByTargetExactAsync(submittedChild.ExecutionScopeRef,
                RuntimeAssignmentTargetKind.FlowRun, submittedChild.Id, ct))!.Value;
            Assert.IsEmpty(childAssignment.Attempts);
            var cancelledParent = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
            Assert.AreEqual(RuntimeAssignmentState.Cancelled, cancelledParent.State);
            Assert.HasCount(1, cancelledParent.Attempts);
            Assert.IsFalse(probe.Results.ContainsKey("flow-echo"));
            return;
        }
        while (!run.Status.State.IsTerminal())
        {
            await Task.Delay(50, ct);
            run = (await runtimeRuns.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
        }
        Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, JsonSerializer.Serialize(run.Status));
        var parent = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
        Assert.HasCount(2, parent.Attempts);
        Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, parent.Attempts[0].State);
        Assert.AreEqual("one eligible slot", probe.Results["flow-echo"].Value.GetProperty("message").GetString());

        var completedCall = run.Status.ToolCalls.Single(call => call.Id == parent.DeferredBatch!.Calls.Single().Id.ToString("D"));
        var expectCapture = persistToolPayloads ?? persistToolPayloadsByDefault;
        Assert.AreEqual(expectCapture, completedCall.Arguments is not null);
        Assert.AreEqual(expectCapture, completedCall.HasResponse);
        if (completedCall.Arguments is { } storedArguments)
        {
            using var capturedArguments = JsonDocument.Parse(storedArguments);
            Assert.IsTrue(JsonElement.DeepEquals(probe.Arguments["flow-echo"], capturedArguments.RootElement));
        }
        using var capture = await client.GetAsync(
            $"/api/tool-governance/runtime/{run.Id}/response?scopeRef={Uri.EscapeDataString(run.ExecutionScopeRef.Value)}"
            + $"&toolCallId={completedCall.Id}&invocationId={Uri.EscapeDataString(completedCall.InvocationId)}", ct);
        Assert.AreEqual(expectCapture ? HttpStatusCode.OK : HttpStatusCode.NotFound, capture.StatusCode);
        if (expectCapture)
        {
            var capturedResponse = await capture.Content.ReadFromJsonAsync<ToolResponseCapture>(ct);
            Assert.IsNotNull(capturedResponse);
            using var capturedOutput = JsonDocument.Parse(capturedResponse.Content);
            Assert.AreEqual("one eligible slot", capturedOutput.RootElement.GetProperty("message").GetString());
        }

        var children = await flowRuns.ListAsync(flowId, null, 0, 10, scope, ct);
        var child = children.Items.Single().Value;
        Assert.AreEqual(FlowRunStatus.Succeeded, child.Status);
        var placement = (await assignments.GetByTargetExactAsync(child.Scope.ScopeRef, RuntimeAssignmentTargetKind.FlowRun, child.Id, ct))!.Value;
        var childAttempt = placement.Attempts.Single();
        Assert.AreEqual(parent.Attempts[0].WorkerId, childAttempt.WorkerId);
        Assert.AreEqual(parent.Attempts[1].WorkerId, childAttempt.WorkerId);
        Assert.IsTrue(parent.Attempts[0].CompletedAt <= childAttempt.AcquiredAt);
        Assert.IsTrue(childAttempt.CompletedAt <= parent.Attempts[1].AcquiredAt);
    }

    [TestMethod]
    public async Task MixedApprovalSurvivesRestartAndResumesEachFlowCallOnceInOrder()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        using var probe = new DeferredKnowledgeProbe();
        var directory = Directory.CreateTempSubdirectory("agentstration-mixed-approval-");
        var approvalTimeout = TimeSpan.FromDays(1);
        WebApplicationFactory<Program> CreateFactory() => DeferredFlowFactory(probe, directory.FullName,
            deferredToolOptions: new() { ApprovalTimeout = approvalTimeout });
        try
        {
            RuntimeRun run;
            string inputsUri;
            RuntimeToolApprovalInput pending;
            RuntimeToolApprovalInput granted;
            var first = new FlowId("first-echo");
            var second = new FlowId("second-echo");
            await using (var factory = CreateFactory())
            {
                await using var worker = await AwpTestWorker.StartAsync(factory);
                var fixture = await PrepareAsync(factory.Services);
                using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
                var immediate = await PublishDeferredFlowEchoAsync(factory.Services, first, first.Value, ct,
                    requiresApproval: true, mode: ToolExecutionMode.Immediate);
                var deferred = await PublishDeferredFlowEchoAsync(factory.Services, second, second.Value, ct, requiresApproval: true);
                var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "mixed-approval", [immediate, deferred], ct);
                using var client = factory.CreateClient();
                SelectConsoleContext(client, Owner);
                using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
                {
                    Agent = new(agent.Name, agent.Generation) { ScopeRef = Owner, ResourceUid = agent.Uid },
                    ExecutionScopeRef = Owner,
                    Input = new() { Messages = [new(RuntimeMessageRole.User, "Echo in order.\nCase: mixed-approval")] }
                }, ct);
                Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
                run = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
                inputsUri = $"/api/runtime/runs/{run.Id}/inputs";
                var store = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
                RuntimeWorkerAssignment waiting;
                do
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                    waiting = (await store.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
                } while (waiting.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned);
                Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, waiting.State, waiting.CurrentAttempt?.ErrorMessage);
                var inputs = await client.GetFromJsonAsync<RuntimeToolApprovalInput[]>(inputsUri, ct);
                Assert.IsNotNull(inputs);
                Assert.HasCount(2, inputs);
                Assert.IsTrue(inputs.All(input => input.ExpiresAt > waiting.RunDeadline));
                var batch = waiting.DeferredBatch!;
                CollectionAssert.AreEqual(batch.Calls.Select(call => call.CreatedAt + approvalTimeout).ToArray(),
                    inputs.Select(input => input.ExpiresAt).ToArray());
                pending = inputs[0];
                Assert.AreEqual(waiting.DeferredBatch!.Calls[0].Id, pending.Id);
                Assert.AreEqual(waiting.DeferredBatch.Calls[1].Id, inputs[1].Id);
                // Approve the second call first. The unanswered head keeps both effects parked across restart.
                granted = await ApproveAsync(client, inputs[1].Id);
                Assert.IsTrue(granted.Decision?.Approved);
            }

            await using var restarted = CreateFactory();
            using var operatorClient = restarted.CreateClient();
            SelectConsoleContext(operatorClient, Owner);
            var restored = await operatorClient.GetFromJsonAsync<RuntimeToolApprovalInput[]>(inputsUri, ct);
            CollectionAssert.AreEqual(new[] { pending, granted }, restored);
            Assert.AreEqual(granted, await ApproveAsync(operatorClient, granted.Id));
            var assignments = restarted.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
            async Task<RuntimeWorkerAssignment> ReadAsync() =>
                (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
            var parked = await ReadAsync();
            Assert.IsNotNull(parked.ApprovalWaitStartedAt);
            Assert.IsTrue(parked.DeferredBatch!.Calls.All(call => call.AttemptNumber == 0 && call.DeadlineAt is null));
            await using var replacement = await AwpTestWorker.StartAsync(restarted);
            await ApproveAsync(operatorClient, pending.Id);
            var runs = restarted.Services.GetRequiredService<IRuntimeRunStore>();
            while (!run.Status.State.IsTerminal())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
            }
            Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, JsonSerializer.Serialize(run.Status));
            var completed = await ReadAsync();
            Assert.HasCount(2, completed.Attempts);
            Assert.IsTrue(completed.DeferredBatch!.Calls.All(call => call.AttemptNumber == 1 && call.OutcomeCode is null));
            var flowRuns = restarted.Services.GetRequiredService<FlowRunService>();
            var runScope = new FlowRunScope(run.Scope.TenantId, run.Scope.WorkspaceId, run.Scope.PrincipalId) { LogicalScopeRef = Owner };
            foreach (var flowId in new[] { first, second })
            {
                var child = (await flowRuns.ListAsync(flowId, null, 0, 10, runScope, ct)).Items.Single().Value;
                Assert.AreEqual(FlowRunStatus.Succeeded, child.Status);
            }

            async Task<RuntimeToolApprovalInput> ApproveAsync(HttpClient client, Guid id)
            {
                using var answer = await client.PostAsJsonAsync($"{inputsUri}/{id}/response", new { value = true }, ct);
                Assert.AreEqual(HttpStatusCode.Accepted, answer.StatusCode, await answer.Content.ReadAsStringAsync(ct));
                return (await answer.Content.ReadFromJsonAsync<RuntimeToolApprovalInput>(ct))!;
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task DeferredToolRejectsUnknownArgumentsBeforePersistingOrInvokingTheBatch()
    {
        const string rejectedValue = "private-argument-value";
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        using var probe = new DeferredKnowledgeProbe();
        await using var factory = DeferredKnowledgeFactory(probe, null, null);
        DeferredCheckpointObserver? transport = null;
        await using var worker = await AwpTestWorker.StartAsync(factory, inner => transport = new(inner));
        var fixture = await PrepareAsync(factory.Services);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var flowId = new FlowId("rejected-query");
        var tool = await PublishDeferredFlowEchoAsync(factory.Services, flowId, "query-documents", ct);
        var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "invalid-tool-arguments", [tool], ct);

        using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = new(agent.Name, agent.Generation) { ScopeRef = Owner, ResourceUid = agent.Uid },
            ExecutionScopeRef = Owner,
            Input = new()
            {
                Messages = [new(RuntimeMessageRole.User, "Use the assigned Tool exactly once.\nCase: invalid-request\nArguments: "
                + JsonSerializer.Serialize(new { message = "required", request = rejectedValue }))]
            }
        }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        var run = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
        var terminalOrCheckpoint = await Task.WhenAny(transport!.Rejected.Task, transport.Reported.Task).WaitAsync(ct);
        Assert.AreSame(transport.Rejected.Task, terminalOrCheckpoint, "The worker ended execution without submitting a checkpoint.");
        var rejected = await transport.Rejected.Task;
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.Status);
        Assert.AreEqual("tool_argument_unknown", rejected.Body.GetProperty("errorCode").GetString());
        var failure = rejected.Body.GetProperty("contractFailure");
        Assert.AreEqual("tool_argument_unknown", failure.GetProperty("code").GetString());
        Assert.AreEqual("$.request", failure.GetProperty("path").GetString());
        var toolOrigin = failure.GetProperty("origin").GetString();
        Assert.IsNotNull(toolOrigin);
        StringAssert.StartsWith(toolOrigin, "tool:query-documents");
        Assert.DoesNotContain(rejectedValue, rejected.Body.GetRawText());

        var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
        var assignment = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.Assigned, assignment.State);
        Assert.IsNull(assignment.DeferredBatch);
        Assert.IsEmpty(assignment.Checkpoints);

        transport.AllowWorkerToContinue.SetResult();
        Assert.AreEqual(HttpStatusCode.OK, await transport.Reported.Task.WaitAsync(ct));
        var failed = await client.GetFromJsonAsync<RuntimeRun>(
            $"/api/runtime/runs/{run.Id}?scopeRef={Uri.EscapeDataString(run.ExecutionScopeRef.Value)}", ct);
        Assert.IsNotNull(failed);
        Assert.AreEqual(RuntimeRunState.Failed, failed.Status.State);
        Assert.AreEqual("tool_argument_unknown", failed.Status.ErrorCode);
        Assert.AreEqual("tool_argument_unknown", failed.Status.ContractFailure?.Code);
        Assert.AreEqual("$.request", failed.Status.ContractFailure?.Path);
        Assert.AreEqual(toolOrigin, failed.Status.ContractFailure?.Origin);
        Assert.DoesNotContain(rejectedValue, JsonSerializer.Serialize(failed.Status));
        Assert.IsEmpty(failed.Status.ToolCalls);
        var scope = new FlowRunScope(run.Scope.TenantId, run.Scope.WorkspaceId, run.Scope.PrincipalId) { LogicalScopeRef = Owner };
        var children = await factory.Services.GetRequiredService<FlowRunService>().ListAsync(flowId, null, 0, 10, scope, ct);
        Assert.IsEmpty(children.Items);
    }

    [TestMethod]
    public async Task DeferredRunHistorySurvivesReopeningAndCancellationRequiresWriteAccess()
    {
        using var probe = new DeferredKnowledgeProbe();
        await using var factory = DeferredFlowFactory(probe).WithWebHostBuilder(builder =>
            builder.UseSetting("Agentstration:Authentication:Mode", "Local"));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var context = await GetBootstrapContextAsync(factory);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        await WorkspaceStartupData.InitializeAsync(factory.Services, context, includeInteractiveDemo: false, ct);
        var workspace = ResourceScopeRef.Workspace(context.WorkspaceId);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        using var requestScope = scopes.Push(context);
        var flowId = new FlowId("approval-history-echo");
        var tool = await PublishDeferredFlowEchoAsync(factory.Services, flowId, "approval-history-echo", ct,
            requiresApproval: true, owner: workspace);
        var agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, "approval-history-agent", [tool], ct, owner: workspace);
        var expiresAt = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(1);
        var tokens = factory.Services.GetRequiredService<PersonalAccessTokenService>();
        var reader = await tokens.CreateAsync(new("Deferred Run reader", context.WorkspaceId,
            [AuthorizationPermissions.WorkspacesRead, AuthorizationPermissions.RunsRead], expiresAt), ct);
        var operatorToken = await tokens.CreateAsync(new("Deferred Run operator", context.WorkspaceId,
            [AuthorizationPermissions.WorkspacesRead, AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.RunsRead,
                AuthorizationPermissions.RunsExecute], expiresAt), ct);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", operatorToken.Token);
        using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = new(agent.Name, agent.Generation) { ScopeRef = workspace, ResourceUid = agent.Uid },
            ExecutionScopeRef = workspace,
            Input = new() { Messages = [new(RuntimeMessageRole.User, "Use the assigned Tool exactly once.\nCase: approval-history\nArguments: {\"message\":\"wait for approval\"}")] }
        }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        var run = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
        var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
        async Task<RuntimeWorkerAssignment> ReadAssignmentAsync() =>
            (await assignments.GetByTargetExactAsync(workspace, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;

        var assignment = await ReadAssignmentAsync();
        while (assignment.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.Assigned)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            assignment = await ReadAssignmentAsync();
        }
        Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, assignment.State, assignment.CurrentAttempt?.ErrorMessage);

        var runUri = $"/api/runtime/runs/{run.Id}";
        var scopeQuery = $"scopeRef={Uri.EscapeDataString(workspace.Value)}";
        var historyUri = $"{runUri}/eventHistory?{scopeQuery}";
        var originalHistory = await client.GetFromJsonAsync<RuntimeRunEvent[]>(historyUri, ct);
        Assert.IsNotNull(originalHistory);
        var waitingEvent = originalHistory.Single(entry => entry.State == RuntimeRunState.WaitingForTool);
        Assert.AreEqual(assignment.DeferredBatch!.Id, waitingEvent.DeferredTool?.BatchId);

        using var readOnly = factory.CreateClient();
        readOnly.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reader.Token);
        var reopened = await readOnly.GetFromJsonAsync<RuntimeRunEvent[]>(historyUri, ct);
        Assert.IsNotNull(reopened);
        Assert.AreEqual(waitingEvent, reopened.Single(entry => entry.EventId == waitingEvent.EventId));
        var cancelUri = $"{runUri}/cancel?{scopeQuery}";
        using var forbidden = await readOnly.PostAsync(cancelUri, null, ct);
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, (await ReadAssignmentAsync()).State);

        for (var index = 0; index < 2; index++)
        {
            using var cancelled = await client.PostAsync(cancelUri, null, ct);
            Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync(ct));
        }
        assignment = await ReadAssignmentAsync();
        Assert.AreEqual(RuntimeAssignmentState.Cancelled, assignment.State);
        Assert.HasCount(1, assignment.Attempts);
        Assert.IsNull(assignment.DeferredBatch!.Next!.ProtectedArguments);
        var updated = await readOnly.GetFromJsonAsync<RuntimeRunEvent[]>(historyUri, ct);
        Assert.IsNotNull(updated);
        Assert.AreEqual(waitingEvent, updated.Single(entry => entry.EventId == waitingEvent.EventId));
        Assert.HasCount(1, updated.Where(entry => entry.Kind == RuntimeRunEventKind.RunCompleted && entry.State == RuntimeRunState.Cancelled));
        var sinceWaiting = await readOnly.GetFromJsonAsync<RuntimeRunEvent[]>($"{historyUri}&afterSequence={waitingEvent.Sequence}", ct);
        Assert.IsNotNull(sinceWaiting);
        CollectionAssert.AreEqual(updated.Where(entry => entry.Sequence > waitingEvent.Sequence).Select(entry => entry.EventId).ToArray(),
            sinceWaiting.Select(entry => entry.EventId).ToArray());
        Assert.IsFalse(probe.Results.ContainsKey("approval-history"));
    }

    private sealed class DeferredCheckpointObserver(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public TaskCompletionSource<(HttpStatusCode Status, JsonElement Body)> Rejected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowWorkerToContinue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpStatusCode> Reported { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri?.AbsolutePath == AwpProtocol.StoreCheckpointPath)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                Rejected.TrySetResult((response.StatusCode, JsonSerializer.Deserialize<JsonElement>(body)));
                await AllowWorkerToContinue.Task.WaitAsync(cancellationToken);
            }
            if (request.RequestUri?.AbsolutePath == AwpProtocol.FailAssignmentPath)
                Reported.TrySetResult(response.StatusCode);
            return response;
        }
    }

    private static async Task<ResourceReference> PublishDeferredFlowEchoAsync(IServiceProvider services, FlowId flowId,
        string toolName, CancellationToken ct, bool requiresApproval = false, ResourceScopeRef? owner = null,
        ToolExecutionMode mode = ToolExecutionMode.Deferred)
    {
        var scope = owner ?? Owner;
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { message = new { type = "string" } },
            required = new[] { "message" },
            additionalProperties = false
        });
        var flows = services.GetRequiredService<FlowService>();
        await flows.CreateExactAsync(scope, new(flowId.Value, null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []),
            Graph: new FlowGraphDefinition
            {
                EntryStep = "input",
                InputSchema = schema,
                OutputSchema = schema,
                Steps = [
                    new InputFlowStepDefinition { Name = "input", DisplayName = "Input", Schema = schema },
                    new OutputFlowStepDefinition { Name = "output", DisplayName = "Output", OutputMapping = JsonSerializer.SerializeToElement("${input}") }
                ],
                Transitions = [new FlowTransitionDefinition("input-output", "input", "completed", "output")]
            }), ResourceNamespace.Default, ct);
        await flows.PublishVersionExactAsync(scope, flowId, "1.0.0", true, ct);
        var definitions = services.GetRequiredService<ToolDefinitionService>();
        await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = toolName },
            ScopeRef = scope,
            Definition = new FlowToolDefinitionProperties
            {
                DisplayName = "Deferred Flow Echo",
                Version = "1.0.0",
                RequiresApproval = requiresApproval,
                InputSchema = schema,
                OutputSchema = schema,
                Flow = new() { Name = flowId.Value, Version = "1.0.0", ScopeRef = scope, UseActiveVersion = false },
                Execution = new() { Mode = mode }
            }
        }, null, true, ct);
        var published = await definitions.PublishAsync(scope, toolName, ResourceNamespace.Default, "1.0.0", ct);
        return new(AgentstrationToolProvider.ToolResourceName(published.Name), scope);
    }

    private static WebApplicationFactory<Program> DeferredFlowFactory(DeferredKnowledgeProbe probe, string? restartDirectory = null,
        IChatClientResolver? model = null, bool persistToolPayloadsByDefault = false, RuntimeDeferredToolOptions? deferredToolOptions = null) =>
        DeferredKnowledgeFactory(probe, null, restartDirectory, model, deferredToolOptions).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:ToolExecution:PersistArguments", persistToolPayloadsByDefault ? "true" : "false");
            builder.UseSetting("Agentstration:ToolExecution:PersistResponses", persistToolPayloadsByDefault ? "true" : "false");
            // These Flow fixtures use only built-in schema formats.
            builder.ConfigureServices(services => services.RemoveAll<ISchemaFormatHandlerSource>());
        });
}
