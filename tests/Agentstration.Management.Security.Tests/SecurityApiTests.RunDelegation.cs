using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task WorkspaceRunDelegationIsCheckedAgainAfterRevocation()
    {
        await using var factory = Factory("Local");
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
        var scope = FlowRunScope.Workspace(context.Context.TenantId, new WorkspaceId(context.Context.WorkspaceId), context.Context.PrincipalId)
            with
        { DelegatingCredentialId = tokenId };
        var execution = factory.Services.GetRequiredService<IFlowRunExecutionScope>();
        await execution.ValidateAsync(scope, default);

        using var delegated = UnredirectedClient(factory);
        delegated.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pat);
        using var denied = await delegated.PostAsJsonAsync("/api/work/workitems", new
        {
            type = "text",
            instruction = "The Workspace-only mandate cannot select Instance.",
            executionScopeRef = "/instance"
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);

        using var revoke = await owner.DeleteAsync($"/api/identity/pat/{tokenId:D}");
        Assert.AreEqual(HttpStatusCode.NoContent, revoke.StatusCode);
        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => execution.ValidateAsync(scope, default).AsTask());
        Assert.AreEqual("flow_run_authorization_denied", error.Code);
    }
}
