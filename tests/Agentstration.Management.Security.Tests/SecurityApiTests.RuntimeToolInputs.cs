using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task RuntimeToolInputPermissionsSeparateListingAndRespondingInTheExactScope()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "tool-input-permissions");
        var console = (await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context"))!;
        var scope = RuntimeRunScope.Workspace(console.Context.TenantId, new(console.Context.WorkspaceId), console.Context.PrincipalId);
        var run = new RuntimeRun
        {
            Id = "approval-permission-test",
            Name = "approval-permission-test",
            Scope = scope,
            WorkspaceId = scope.WorkspaceId,
            Properties = new()
            {
                Scope = scope,
                Agent = new("test-agent", 1),
                Input = new() { Messages = [new(RuntimeMessageRole.User, "Check tool approval access")] },
                Execution = new(),
                Initiator = "fixture",
                Origin = RuntimeRunOrigin.Api
            },
            Status = new() { State = RuntimeRunState.Succeeded, CreatedAt = DateTimeOffset.UtcNow }
        };
        var store = factory.Services.GetRequiredService<IRuntimeRunStore>();
        await store.CreateAsync(run, default);
        await store.CreateAsync(run with
        {
            Id = "other-logical-scope",
            Name = "other-logical-scope",
            Scope = scope with { LogicalScopeRef = ResourceScopeRef.Tenant(scope.TenantId) }
        }, default);

        var inputs = $"/api/runtime/runs/{run.Id}/inputs";
        var response = $"{inputs}/{Guid.NewGuid()}/response";
        using var reader = await IssueAsync("runtime-tool-inputs/list");
        using var responder = await IssueAsync("runtime-tool-inputs/respond");
        using var runner = await IssueAsync(AuthorizationPermissions.RunsRead, AuthorizationPermissions.RunsExecute);
        using var list = await reader.GetAsync(inputs);
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        Assert.IsEmpty((await list.Content.ReadFromJsonAsync<RuntimeToolApprovalInput[]>())!);
        using var forbiddenAnswer = await reader.PostAsJsonAsync(response, new { value = true });
        Assert.AreEqual(HttpStatusCode.Forbidden, forbiddenAnswer.StatusCode);
        using var forbiddenList = await responder.GetAsync(inputs);
        Assert.AreEqual(HttpStatusCode.Forbidden, forbiddenList.StatusCode);
        using var absentInput = await responder.PostAsJsonAsync(response, new { value = true });
        Assert.AreEqual(HttpStatusCode.BadRequest, absentInput.StatusCode);
        using var foreignRun = await reader.GetAsync("/api/runtime/runs/other-logical-scope/inputs");
        Assert.AreEqual(HttpStatusCode.NotFound, foreignRun.StatusCode);
        using var runnerList = await runner.GetAsync(inputs);
        using var runnerResponse = await runner.PostAsJsonAsync(response, new { value = true });
        Assert.AreEqual(HttpStatusCode.Forbidden, runnerList.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, runnerResponse.StatusCode);

        using var proposal = await IssueAsync(KnowledgePermissions.ReadToolProposal);
        const string knowledge = "/api/knowledgesources/not-published";
        using var reviewed = await proposal.GetAsync($"{knowledge}/tool-proposal");
        Assert.AreEqual(HttpStatusCode.NotFound, reviewed.StatusCode);
        using var publisher = await IssueAsync(KnowledgePermissions.PublishToolExposure);
        using var noSource = await publisher.PostAsJsonAsync($"{knowledge}/tool-exposure", new { version = "1.0.0" });
        Assert.AreEqual(HttpStatusCode.NotFound, noSource.StatusCode);
        using var deniedPublication = await proposal.PostAsJsonAsync($"{knowledge}/tool-exposure", new { version = "1.0.0" });
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedPublication.StatusCode);
        using var deniedExposure = await proposal.GetAsync($"{knowledge}/tool-exposure");
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedExposure.StatusCode);

        async Task<HttpClient> IssueAsync(params string[] permissions)
        {
            using var issued = await owner.PostAsJsonAsync("/api/identity/pat", new
            {
                name = "Tool input permission test",
                workspaceId = console.Context.WorkspaceId,
                permissions,
                expiresAt = DateTimeOffset.UtcNow.AddDays(1)
            });
            Assert.AreEqual(HttpStatusCode.Created, issued.StatusCode, await issued.Content.ReadAsStringAsync());
            var credential = await issued.Content.ReadFromJsonAsync<JsonElement>();
            var client = UnredirectedClient(factory);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential.GetProperty("token").GetString());
            return client;
        }
    }
}
