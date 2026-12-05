using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task InstanceAndTenantTokensKeepTheirExactAdministrativeScope()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "administrative-pat-owner");
        var console = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(console);
        using var tenant = await TokenClientAsync($"/tenants/{console.Context.TenantId:D}", "agents/list");
        using var workspaceRead = await tenant.GetAsync("/api/agents");
        Assert.AreEqual(HttpStatusCode.OK, workspaceRead.StatusCode);
        using var blockedContext = await tenant.GetAsync("/api/agents?context=%2Finstance");
        Assert.AreEqual(HttpStatusCode.Forbidden, blockedContext.StatusCode);
        using var blockedTenantCreate = await tenant.PostAsJsonAsync("/api/identity/tenants", new { name = "forbidden", displayName = "Forbidden" });
        Assert.AreEqual(HttpStatusCode.Forbidden, blockedTenantCreate.StatusCode);

        using var instance = await TokenClientAsync("/instance", "tenants/create");
        using var created = await instance.PostAsJsonAsync("/api/identity/tenants", new { name = "scoped-token-tenant", displayName = "Scoped token tenant" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        using var deniedAudit = await instance.GetAsync("/api/identity/audit-events");
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedAudit.StatusCode);
        using var deniedPlatformPrivilege = await instance.GetAsync("/api/modelproviders");
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedPlatformPrivilege.StatusCode);

        async Task<HttpClient> TokenClientAsync(string scopeRef, string permission)
        {
            using var issued = await owner.PostAsJsonAsync("/api/identity/pat", new
            {
                name = "Administrative scope client",
                scopeRef,
                permissions = new[] { permission },
                expiresAt = DateTimeOffset.UtcNow.AddDays(1)
            });
            Assert.AreEqual(HttpStatusCode.Created, issued.StatusCode);
            using var token = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            var metadata = token.RootElement.GetProperty("metadata");
            Assert.AreEqual(scopeRef, metadata.GetProperty("scopeRef").GetString());
            Assert.IsFalse(metadata.TryGetProperty("workspaceId", out var anchor) && anchor.ValueKind != JsonValueKind.Null);

            var client = UnredirectedClient(factory);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.RootElement.GetProperty("token").GetString());
            return client;
        }
    }

    [TestMethod]
    public async Task DelegatedTokensAreBoundByTheIssuingTokenAndItsRevocation()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "delegated-pat-owner");
        var console = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(console);
        var workspaceId = console.Context.WorkspaceId;
        var expiresAt = DateTimeOffset.UtcNow.AddDays(2);
        using var issuedParent = await owner.PostAsJsonAsync("/api/identity/pat", new
        {
            name = "Issuing token",
            workspaceId,
            permissions = new[] { "agents/list", "pats/issue-self" },
            expiresAt
        });
        Assert.AreEqual(HttpStatusCode.Created, issuedParent.StatusCode);
        using var parent = JsonDocument.Parse(await issuedParent.Content.ReadAsStringAsync());
        var parentId = parent.RootElement.GetProperty("metadata").GetProperty("id").GetGuid();
        using var delegateClient = UnredirectedClient(factory);
        delegateClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", parent.RootElement.GetProperty("token").GetString());

        using var deniedExpiry = await delegateClient.PostAsJsonAsync("/api/identity/pat", new
        {
            name = "Longer-lived token",
            workspaceId,
            permissions = new[] { "agents/list" },
            expiresAt = expiresAt.AddDays(1)
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedExpiry.StatusCode);
        using var deniedScope = await delegateClient.PostAsJsonAsync("/api/identity/pat", new
        {
            name = "Wider token",
            scopeRef = "/instance",
            permissions = new[] { "agents/list" },
            expiresAt
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedScope.StatusCode);

        using var issuedChild = await delegateClient.PostAsJsonAsync("/api/identity/pat", new
        {
            name = "Delegated token",
            workspaceId,
            permissions = new[] { "agents/list" },
            expiresAt = expiresAt.AddDays(-1)
        });
        Assert.AreEqual(HttpStatusCode.Created, issuedChild.StatusCode);
        using var child = JsonDocument.Parse(await issuedChild.Content.ReadAsStringAsync());
        Assert.AreEqual(parentId, child.RootElement.GetProperty("metadata").GetProperty("parentTokenId").GetGuid());
        using var childClient = UnredirectedClient(factory);
        childClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", child.RootElement.GetProperty("token").GetString());
        using var allowed = await childClient.GetAsync("/api/agents");
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);

        using var revoked = await owner.DeleteAsync($"/api/identity/pat/{parentId:D}");
        Assert.AreEqual(HttpStatusCode.NoContent, revoked.StatusCode);
        using var denied = await childClient.GetAsync("/api/agents");
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    [TestMethod]
    public async Task AnInstanceAuditRoleDoesNotConferPlatformAdministration()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "scoped-audit-owner");
        var console = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(console);
        var user = await CreateAccountAsync(owner, console.Context.WorkspaceId, "scoped-audit-reader", BuiltInIdentityRoles.Viewer);
        using var viewer = UnredirectedClient(factory);
        await LoginAsync(viewer, "scoped-audit-reader", LocalPassword);
        using var before = await viewer.GetAsync("/api/identity/audit-events");
        Assert.AreEqual(HttpStatusCode.Forbidden, before.StatusCode);

        using var role = await owner.PutAsJsonAsync("/api/identity/roles/audit-reader?scopeRef=%2Finstance",
            new PutScopedRole("Security audit reader", [SecurityAuditService.ListPermission.Name]));
        Assert.AreEqual(HttpStatusCode.OK, role.StatusCode);
        var assignment = $"/api/identity/roles/audit-reader/assignments/{user.PrincipalId:D}?scopeRef=%2Finstance";
        using var assigned = await owner.PutAsync(assignment, null);
        Assert.AreEqual(HttpStatusCode.NoContent, assigned.StatusCode);

        using var permitted = await viewer.GetAsync("/api/identity/audit-events");
        Assert.AreEqual(HttpStatusCode.OK, permitted.StatusCode);
        using var platform = await viewer.GetAsync("/api/identity/platform");
        Assert.AreEqual(HttpStatusCode.Forbidden, platform.StatusCode);
        using var createTenant = await viewer.PostAsJsonAsync("/api/identity/tenants", new { name = "unavailable", displayName = "Unavailable" });
        Assert.AreEqual(HttpStatusCode.Forbidden, createTenant.StatusCode);
    }
}
