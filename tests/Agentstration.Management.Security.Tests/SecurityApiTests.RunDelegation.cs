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
        await using var factory = Factory("Local").WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IFlowRunQueue>();
            services.AddSingleton<IFlowRunQueue, PausedFlowQueue>();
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

        using var started = await delegated.PostAsJsonAsync("/api/flows/delegated-flow/runs", new { input = new { } });
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync());
        var acceptedRun = await started.Content.ReadFromJsonAsync<FlowRun>();
        Assert.IsNotNull(acceptedRun);
        var scope = FlowRunScope.Workspace(context.Context.TenantId, new WorkspaceId(context.Context.WorkspaceId), context.Context.PrincipalId);
        var stored = await factory.Services.GetRequiredService<IFlowRepository>().GetRunAsync(scope, acceptedRun.Id, default);
        Assert.IsNotNull(stored);
        Assert.AreEqual(tokenId, stored.Value.Scope.DelegatingCredentialId);
        var execution = factory.Services.GetRequiredService<IFlowRunExecutionScope>();
        await execution.ValidateAsync(stored.Value.Scope, default);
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

        using var revoke = await owner.DeleteAsync($"/api/identity/pat/{tokenId:D}");
        Assert.AreEqual(HttpStatusCode.NoContent, revoke.StatusCode);
        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => execution.ValidateAsync(stored.Value.Scope, default).AsTask());
        Assert.AreEqual("flow_run_authorization_denied", error.Code);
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

        using var revoked = await owner.DeleteAsync($"/api/identity/pat/{tokenId:D}");
        Assert.AreEqual(HttpStatusCode.NoContent, revoked.StatusCode);
        var denied = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(
            () => materials.ResolveAsync(assignment.Value, wait.Token));
        Assert.AreEqual("runtime_run_authorization_denied", denied.Code);
        await factory.Services.GetRequiredService<IRuntimeRunExecutionScope>().ValidateAsync(
            run.Value.Scope with { DelegatingCredentialId = null }, wait.Token);
    }

    private sealed class PausedFlowQueue : IFlowRunQueue
    {
        public ValueTask EnqueueAsync(FlowRunQueueItem item, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
