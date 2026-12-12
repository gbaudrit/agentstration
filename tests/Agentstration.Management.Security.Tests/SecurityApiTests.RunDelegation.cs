using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Runtime.Core;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task WorkspaceRunDelegationIsCheckedAgainAfterRevocation()
    {
        var tool = new RecordingFlowTool();
        var capture = new RecordingArtifactCapture();
        await using var factory = Factory("Local").WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IFlowRunQueue>();
            services.AddSingleton<IFlowRunQueue, PausedFlowQueue>();
            services.Replace(ServiceDescriptor.Singleton<IFlowToolExecutor>(tool));
            services.Replace(ServiceDescriptor.Singleton<IFlowStepArtifactCapture>(capture));
        }));
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "run-delegation-owner");
        var context = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(context);
        using var issued = await owner.PostAsJsonAsync("/api/identity/pat", new
        {
            name = "Run delegation",
            workspaceId = context.Context.WorkspaceId,
            permissions = new[] { AuthorizationPermissions.RunsExecute },
            expiresAt = DateTimeOffset.UtcNow.AddDays(1)
        });
        Assert.AreEqual(HttpStatusCode.Created, issued.StatusCode);
        using var patDocument = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        var pat = patDocument.RootElement.GetProperty("token").GetString();
        var tokenId = patDocument.RootElement.GetProperty("metadata").GetProperty("id").GetGuid();
        var definition = new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []);
        using var created = await owner.PostAsJsonAsync("/api/flows",
            new CreateFlowRequest("delegated-flow", null, "1.0.0", true, definition));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        using var published = await owner.PostAsJsonAsync("/api/flows/delegated-flow/versions", new CreateFlowVersionRequest("1.0.0", true));
        Assert.AreEqual(HttpStatusCode.Created, published.StatusCode, await published.Content.ReadAsStringAsync());

        using var delegated = UnredirectedClient(factory);
        delegated.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pat);
        using var denied = await delegated.PostAsJsonAsync("/api/work/workitems", new
        {
            type = "text",
            instruction = "The Workspace-only mandate cannot select Instance.",
            executionScopeRef = "/instance"
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);

        using var captureDenied = await delegated.PostAsJsonAsync("/api/flows/delegated-flow/runs", new { input = new { }, persistModelPrompt = true });
        Assert.AreEqual(HttpStatusCode.Forbidden, captureDenied.StatusCode);

        using var started = await delegated.PostAsJsonAsync("/api/flows/delegated-flow/runs", new { input = new { } });
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync());
        var acceptedRun = await started.Content.ReadFromJsonAsync<FlowRun>();
        Assert.IsNotNull(acceptedRun);
        var scope = FlowRunScope.Workspace(context.Context.TenantId, new WorkspaceId(context.Context.WorkspaceId), context.Context.PrincipalId);
        var repository = factory.Services.GetRequiredService<IFlowRepository>();
        var stored = await repository.GetRunAsync(scope, acceptedRun.Id, default);
        Assert.IsNotNull(stored);
        Assert.AreEqual(tokenId, stored.Value.Scope.DelegatingCredentialId);
        var execution = factory.Services.GetRequiredService<IFlowRunExecutionScope>();
        await execution.ValidateAsync(stored.Value.Scope, default);
        const string toolStep = "tool", processingStep = "processing";
        var toolRun = await repository.CreateRunAsync(stored.Value with
        {
            Id = $"run-{Guid.NewGuid():N}",
            DefinitionSnapshot = stored.Value.DefinitionSnapshot with
            {
                Graph = new FlowGraphDefinition
                {
                    EntryStep = toolStep,
                    Steps =
                    [
                        new ToolFlowStepDefinition { Name = toolStep, Tool = new("test-tool"), ArtifactOutput = new() },
                        new ForeachArtifactsFlowStepDefinition { Name = processingStep }
                    ]
                }
            },
            Steps = [new FlowStepRun { StepName = toolStep, StepType = "tool", Attempt = 1 },
                new FlowStepRun { StepName = processingStep, StepType = "foreachArtifacts", Attempt = 1 }]
        }, default);
        var operations = factory.Services.GetRequiredService<IRuntimeWorkerOperationGateway>();
        var arguments = JsonSerializer.SerializeToElement(new { });
        await operations.InvokeFlowToolAsync(scope.ScopeRef, scope.WorkspaceId, toolRun.Value.Id, toolStep, arguments, default);
        Assert.AreEqual(1, tool.Calls);
        var provenance = new Dictionary<string, string>();
        var artifact = await operations.CaptureFlowArtifactAsync(scope.ScopeRef, scope.WorkspaceId,
            toolRun.Value.Id, toolStep, "fixture.json", "application/json", arguments, provenance, default);
        Assert.AreEqual(1, capture.Captures);
        await factory.Services.GetRequiredService<IFlowRepository>().AppendRunEventAsync(new FlowRunEvent(
            scope.ScopeRef, acceptedRun.Id, 0, FlowRunEventType.ToolCallGovernanceEvaluated, "lookup",
            JsonSerializer.SerializeToElement(new { ToolCallId = "lookup", InvocationId = "lookup-1", Arguments = "flow-capture-fixture" }),
            DateTimeOffset.UtcNow), default);
        using var reader = UnredirectedClient(factory);
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await IssueReadTokenAsync(owner, context.Context.WorkspaceId));
        var eventsRoute = $"/api/flowRuns/{acceptedRun.Id}/eventHistory";
        using var metadata = await reader.GetAsync(eventsRoute);
        Assert.AreEqual(HttpStatusCode.OK, metadata.StatusCode);
        Assert.DoesNotContain("flow-capture-fixture", await metadata.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("flow-capture-fixture", await owner.GetStringAsync(eventsRoute), StringComparison.Ordinal);

        var assignments = factory.Services.GetRequiredService<RuntimeWorkerAssignmentService>();
        var assignment = await assignments.CreateAsync(scope.WorkspaceId, scope.TenantId,
            RuntimeAssignmentTargetKind.FlowRun, toolRun.Value.Id, "microsoft-agent-framework",
            "1.0", "1.0", "test-material", "test-digest", default);
        var claim = await ClaimArtifactAssignmentAsync(assignments, default);
        Assert.AreEqual(assignment.Value.Id, claim.Assignment.Id);
        var worker = factory.Services.GetRequiredService<RuntimeWorkerExecutionService>();
        var assignmentArtifact = await WriteAndReadAssignmentArtifactAsync(worker, claim.Ownership, default);

        using var revoke = await owner.DeleteAsync($"/api/identity/pat/{tokenId:D}");
        Assert.AreEqual(HttpStatusCode.NoContent, revoke.StatusCode);
        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => execution.ValidateAsync(stored.Value.Scope, default).AsTask());
        Assert.AreEqual("flow_run_authorization_denied", error.Code);
        await AssertAssignmentArtifactsAreDeniedAsync(worker, claim.Ownership, assignmentArtifact,
            error.Code, default);
        var rejectedInvocation = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
            operations.InvokeFlowToolAsync(scope.ScopeRef, scope.WorkspaceId, toolRun.Value.Id, toolStep, arguments, default));
        Assert.AreEqual("flow_run_authorization_denied", rejectedInvocation.Code);
        Assert.AreEqual(1, tool.Calls);

        var rejectedCapture = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
            operations.CaptureFlowArtifactAsync(scope.ScopeRef, scope.WorkspaceId, toolRun.Value.Id, toolStep,
                "fixture.json", "application/json", arguments, provenance, default));
        Assert.AreEqual("flow_run_authorization_denied", rejectedCapture.Code);
        Assert.AreEqual(1, capture.Captures);
        foreach (var action in new[] { "open", "prepare", "finish" })
        {
            var rejectedProcessing = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
                operations.ProcessArtifactAsync(scope.ScopeRef, scope.WorkspaceId, toolRun.Value.Id, processingStep, 0,
                    action, arguments, default));
            Assert.AreEqual("flow_run_authorization_denied", rejectedProcessing.Code);
        }

        await operations.CleanupFlowArtifactAsync(scope.ScopeRef, scope.WorkspaceId, toolRun.Value.Id, toolStep, artifact, default);
        Assert.AreEqual(1, capture.Cleanups);
    }

    [TestMethod]
    public async Task RoutedWorkItemKeepsItsPatUntilRuntimeTakesTheAssignment()
    {
        await using var factory = Factory("Local").WithWebHostBuilder(builder =>
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true"));
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "work-runtime-pat-owner");
        var context = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(context);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context.Context))
            await ManagementDemoData.SeedAsync(factory.Services, default);
        using var issued = await owner.PostAsJsonAsync("/api/identity/pat", new
        {
            name = "Work execution",
            workspaceId = context.Context.WorkspaceId,
            permissions = new[] { AuthorizationPermissions.RunsExecute },
            expiresAt = DateTimeOffset.UtcNow.AddDays(1)
        });
        Assert.AreEqual(HttpStatusCode.Created, issued.StatusCode);
        var credential = await issued.Content.ReadFromJsonAsync<JsonElement>();
        var tokenId = credential.GetProperty("metadata").GetProperty("id").GetGuid();
        using var delegated = UnredirectedClient(factory);
        delegated.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential.GetProperty("token").GetString());
        using var submitted = await delegated.PostAsJsonAsync("/api/work/workitems", new
        {
            type = "text",
            instruction = "Return a test acknowledgement.",
            requestedAgentId = "sql-expert"
        });
        Assert.AreEqual(HttpStatusCode.Created, submitted.StatusCode, await submitted.Content.ReadAsStringAsync());

        // The real Work worker creates an AWP assignment. No AWP worker consumes it until the test requests the material.
        var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var assignments = factory.Services.GetRequiredService<RuntimeWorkerAssignmentService>();
        var scope = ResourceScopeRef.Workspace(context.Context.WorkspaceId);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        StoredRuntimeRun? run = null;
        StoredRuntimeWorkerAssignment? assignment = null;
        while (assignment is null)
        {
            run = (await runs.ListExactAsync(scope, "sql-expert", 0, 1, wait.Token)).SingleOrDefault();
            if (run is not null)
                assignment = await assignments.GetByTargetExactAsync(scope, RuntimeAssignmentTargetKind.RuntimeRun, run.Value.Id, wait.Token);
            if (assignment is null) await Task.Delay(TimeSpan.FromMilliseconds(50), wait.Token);
        }
        Assert.IsNotNull(run);
        Assert.AreEqual(tokenId, run.Value.Scope.DelegatingCredentialId);
        var materials = factory.Services.GetRequiredService<IRuntimeExecutionMaterialResolver>();
        Assert.IsInstanceOfType<RuntimeDirectAgentExecutionMaterial>(await materials.ResolveAsync(assignment.Value, wait.Token));

        var healthy = await factory.Services.GetRequiredService<RuntimeRunService>().CreateAsync(
            run.Value.Scope with { DelegatingCredentialId = null }, run.Value.Properties.Agent, run.Value.Properties.Input,
            run.Value.Properties.Execution, RuntimeRunOrigin.Api, "fixture", wait.Token);
        var activeRuns = new Dictionary<string, RuntimeAssignmentOwnershipProof>(StringComparer.Ordinal);
        for (var index = 0; index < 2; index++)
        {
            var claimed = await ClaimArtifactAssignmentAsync(assignments, wait.Token);
            activeRuns.Add(claimed.Assignment.TargetRunId, claimed.Ownership);
            await assignments.OpenTurnAsync(claimed.Ownership, claimed.Assignment.TargetRunId, null, "agent", wait.Token);
        }
        CollectionAssert.AreEquivalent(new[] { run.Value.Id, healthy.Value.Id }, activeRuns.Keys.ToArray());
        var worker = factory.Services.GetRequiredService<RuntimeWorkerExecutionService>();
        var delegatedOwnership = activeRuns[run.Value.Id];
        var artifactId = await WriteAndReadAssignmentArtifactAsync(worker, delegatedOwnership, wait.Token);
        var before = await owner.GetFromJsonAsync<AgentInstanceResponse[]>("/api/runtime/agent-instances", wait.Token);
        Assert.IsNotNull(before);
        Assert.HasCount(2, before);

        using var revoked = await owner.DeleteAsync($"/api/identity/pat/{tokenId:D}");
        Assert.AreEqual(HttpStatusCode.NoContent, revoked.StatusCode);
        var denied = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(
            () => materials.ResolveAsync(assignment.Value, wait.Token));
        Assert.AreEqual("runtime_run_authorization_denied", denied.Code);
        await AssertAssignmentArtifactsAreDeniedAsync(worker, delegatedOwnership, artifactId, denied.Code, wait.Token);
        await WriteAndReadAssignmentArtifactAsync(worker, activeRuns[healthy.Value.Id], wait.Token);
        var after = await owner.GetFromJsonAsync<AgentInstanceResponse[]>("/api/runtime/agent-instances", wait.Token);
        Assert.IsNotNull(after);
        Assert.AreEqual(healthy.Value.Id, after.Single().RunId);
        await factory.Services.GetRequiredService<IRuntimeRunExecutionScope>().ValidateAsync(
            run.Value.Scope with { DelegatingCredentialId = null }, wait.Token);
    }

    private static async Task<ClaimedRuntimeWorkerAssignment> ClaimArtifactAssignmentAsync(
        RuntimeWorkerAssignmentService assignments, CancellationToken cancellationToken)
    {
        var claim = await assignments.ClaimNextAsync(new RuntimeWorkerId(Guid.NewGuid()),
            new RuntimeWorkerSessionId(Guid.NewGuid()), "microsoft-agent-framework",
            new HashSet<string>(StringComparer.Ordinal) { "1.0" },
            new HashSet<string>(StringComparer.Ordinal) { "1.0" }, 1, cancellationToken);
        Assert.IsNotNull(claim);
        return claim;
    }

    private static async Task<Guid> WriteAndReadAssignmentArtifactAsync(RuntimeWorkerExecutionService worker,
        RuntimeAssignmentOwnershipProof ownership, CancellationToken cancellationToken)
    {
        var content = "artifact fixture"u8.ToArray();
        var stored = await worker.StoreArtifactAsync(ownership, "fixture.txt", "text/plain", content, cancellationToken);
        var read = await worker.GetArtifactAsync(ownership, stored.ArtifactId, cancellationToken);
        Assert.IsNotNull(read);
        CollectionAssert.AreEqual(content, read.Content);
        return stored.ArtifactId;
    }

    private static async Task AssertAssignmentArtifactsAreDeniedAsync(RuntimeWorkerExecutionService worker,
        RuntimeAssignmentOwnershipProof ownership, Guid artifactId, string code, CancellationToken cancellationToken)
    {
        var read = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
            worker.GetArtifactAsync(ownership, artifactId, cancellationToken));
        Assert.AreEqual(code, read.Code);
        var write = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
            worker.StoreArtifactAsync(ownership, "fixture.txt", "text/plain", "fixture"u8.ToArray(), cancellationToken));
        Assert.AreEqual(code, write.Code);
    }

    private sealed class RecordingArtifactCapture : IFlowStepArtifactCapture
    {
        public int Captures { get; private set; }
        public int Cleanups { get; private set; }

        public Task<FlowStepArtifactReference> CaptureAsync(FlowStepArtifactCaptureRequest request, CancellationToken cancellationToken)
        {
            Captures++;
            return Task.FromResult(new FlowStepArtifactReference(Guid.NewGuid().ToString("D"),
                request.Definition.FileName!, request.Definition.MediaType));
        }

        public Task CleanupAsync(FlowRunScope scope, string flowRunId, string stepName, FlowStepArtifactReference artifact,
            CancellationToken cancellationToken)
        {
            Cleanups++;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingFlowTool : IFlowToolExecutor
    {
        public int Calls { get; private set; }

        public Task<FlowToolExecutionResult> ExecuteAsync(FlowToolExecutionRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new FlowToolExecutionResult(null, "test-tool", ResourceNamespace.Default,
                Guid.NewGuid(), 1, "test-provider", ResourceNamespace.Default, "test", "test-tool"));
        }
    }

    private sealed class PausedFlowQueue : IFlowRunQueue
    {
        public ValueTask EnqueueAsync(FlowRunQueueItem item, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
