using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Security.Contracts;
using Microsoft.Extensions.DependencyInjection;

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
    public async Task RemovingInstanceIssuanceAuthorityDisablesDelegatedTokensAndRotation()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "platform-delegation-owner");
        var console = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(console);
        var account = await CreateAccountAsync(owner, console.Context.WorkspaceId, "platform-delegate", BuiltInIdentityRoles.Viewer);
        using var viewer = UnredirectedClient(factory);
        await LoginAsync(viewer, "platform-delegate", LocalPassword);

        const string roleScope = "?scopeRef=%2Finstance";
        var issuerAssignment = await GrantAsync("token-issuer", "pats/issue-self");
        _ = await GrantAsync("catalog-reader", "agents/list");
        var root = await IssueAsync(viewer, ["agents/list", "pats/issue-self"], DateTimeOffset.UtcNow.AddDays(2));
        using var parent = Client(root.Value);
        var delegated = await IssueAsync(parent, ["agents/list"], DateTimeOffset.UtcNow.AddDays(1));
        using var child = Client(delegated.Value);
        using var initiallyAllowed = await child.GetAsync("/api/agents");
        Assert.AreEqual(HttpStatusCode.OK, initiallyAllowed.StatusCode);

        using var revoked = await owner.DeleteAsync(issuerAssignment);
        Assert.AreEqual(HttpStatusCode.NoContent, revoked.StatusCode);
        using var denied = await child.GetAsync("/api/agents");
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var parentRead = await parent.GetAsync("/api/agents");
        Assert.AreEqual(HttpStatusCode.OK, parentRead.StatusCode);
        using var rotation = await viewer.PostAsync($"/api/identity/pat/{root.Id:D}/rotate", null);
        Assert.AreEqual(HttpStatusCode.Forbidden, rotation.StatusCode);

        async Task<string> GrantAsync(string name, string permission)
        {
            var path = $"/api/identity/roles/{name}";
            using var role = await owner.PutAsJsonAsync(path + roleScope, new PutScopedRole("Delegation role", [permission]));
            Assert.AreEqual(HttpStatusCode.OK, role.StatusCode);
            var assignment = $"{path}/assignments/{account.PrincipalId:D}" + roleScope;
            using var grant = await owner.PutAsync(assignment, null);
            Assert.AreEqual(HttpStatusCode.NoContent, grant.StatusCode);
            return assignment;
        }

        static async Task<(Guid Id, string Value)> IssueAsync(HttpClient client, string[] permissions, DateTimeOffset expiresAt)
        {
            using var response = await client.PostAsJsonAsync("/api/identity/pat", new
            { name = "Scoped delegation", scopeRef = "/instance", permissions, expiresAt });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            using var token = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return (token.RootElement.GetProperty("metadata").GetProperty("id").GetGuid(), token.RootElement.GetProperty("token").GetString()!);
        }

        HttpClient Client(string value)
        {
            var client = UnredirectedClient(factory);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", value);
            return client;
        }
    }

    [TestMethod]
    public async Task OrganizationMemberProjectionHidesRolesFromSiblingWorkspaces()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "organization-role-owner");
        var console = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(console);
        var store = factory.Services.GetRequiredService<IIdentityStore>();
        var local = await CreateAccountAsync(owner, console.Context.WorkspaceId, "workspace-role-reader", BuiltInIdentityRoles.Admin);
        var sibling = new Workspace(Guid.NewGuid(), console.Context.TenantId, "hidden-roles", "Sibling",
            WorkspaceStatus.Active, DateTimeOffset.UtcNow);
        await store.AddWorkspaceAsync(sibling, default);
        var other = await CreateAccountAsync(owner, sibling.Id, "sibling-role-user", BuiltInIdentityRoles.Viewer);
        var now = DateTimeOffset.UtcNow;
        var foreignTenant = new Tenant(Guid.NewGuid(), "foreign-role-visibility", "Foreign", TenantStatus.Active, now);
        await store.AddTenantAsync(foreignTenant, default);
        var foreignWorkspace = new Workspace(Guid.NewGuid(), foreignTenant.Id, "foreign", "Foreign", WorkspaceStatus.Active, now);
        await store.AddWorkspaceAsync(foreignWorkspace, default);
        await store.AddWorkspaceMembershipAsync(new(Guid.NewGuid(), foreignWorkspace.Id, local.PrincipalId, MembershipStatus.Active, now), default);
        await store.AddWorkspaceMembershipAsync(new(Guid.NewGuid(), sibling.Id, local.PrincipalId, MembershipStatus.Suspended, now), default);
        var activeMemberships = await store.ListActiveWorkspaceMembershipIdsAsync(console.Context.TenantId, local.PrincipalId, default);
        CollectionAssert.AreEqual(new[] { console.Context.WorkspaceId }, activeMemberships.ToArray());
        var hidden = new RoleDefinition(Guid.NewGuid(), $"/workspaces/{sibling.Id:D}/roles/hidden-reader", "Hidden reader", ["agents/list"], false);
        await store.AddRoleDefinitionAsync(hidden, default);
        await store.AddRoleAssignmentAsync(new(Guid.NewGuid(), sibling.TenantId, other.PrincipalId, PrincipalType.User,
            hidden.Id, AuthorizationScopes.Workspace(sibling.Id)), default);

        using var reader = UnredirectedClient(factory);
        await LoginAsync(reader, "workspace-role-reader", LocalPassword);
        var workspaces = await reader.GetFromJsonAsync<Workspace[]>("/api/identity/workspaces");
        Assert.IsNotNull(workspaces);
        CollectionAssert.AreEquivalent(new[] { console.Context.WorkspaceId, sibling.Id }, workspaces.Select(value => value.Id).ToArray());
        var members = await reader.GetFromJsonAsync<OrganizationMemberResponse[]>("/api/identity/members");
        Assert.IsNotNull(members);
        Assert.IsTrue(members.Single(member => member.Principal.Id == local.PrincipalId).Roles.Any());
        Assert.IsEmpty(members.Single(member => member.Principal.Id == other.PrincipalId).Roles);
        var ownerView = await owner.GetFromJsonAsync<OrganizationAdministrationResponse>("/api/identity/organization");
        Assert.IsNotNull(ownerView);
        Assert.IsTrue(ownerView.Members.Single(member => member.Principal.Id == other.PrincipalId).Roles.Any(grant => grant.Role.Id == hidden.Id));
    }

    [TestMethod]
    public async Task TokenIssuanceAndRotationAuditTheTargetTenant()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "cross-tenant-audit-owner");
        var store = factory.Services.GetRequiredService<IIdentityStore>();
        var now = DateTimeOffset.UtcNow;
        var target = new Tenant(Guid.NewGuid(), "token-audit-target", "Target", TenantStatus.Active, now);
        await store.AddTenantAsync(target, default);
        var workspace = new Workspace(Guid.NewGuid(), target.Id, "audit-destination", "Destination", WorkspaceStatus.Active, now);
        await store.AddWorkspaceAsync(workspace, default);
        using var issued = await owner.PostAsJsonAsync("/api/identity/pat", new
        {
            name = "Audit target",
            workspaceId = workspace.Id,
            permissions = new[] { "agents/list" },
            expiresAt = now.AddDays(1)
        });
        Assert.AreEqual(HttpStatusCode.Created, issued.StatusCode, await issued.Content.ReadAsStringAsync());
        using var token = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        var id = token.RootElement.GetProperty("metadata").GetProperty("id").GetGuid();
        using var rotated = await owner.PostAsync($"/api/identity/pat/{id:D}/rotate", null);
        Assert.AreEqual(HttpStatusCode.Created, rotated.StatusCode);
        var events = await owner.GetFromJsonAsync<SecurityAuditEvent[]>("/api/identity/audit-events");
        Assert.IsNotNull(events);
        var tokenEvents = events.Where(entry => entry.Action is SecurityAuditActions.PersonalAccessTokenCreated or SecurityAuditActions.PersonalAccessTokenRevoked).ToArray();
        Assert.HasCount(3, tokenEvents);
        Assert.IsTrue(tokenEvents.All(entry => entry.WorkspaceId == workspace.Id && entry.TenantId == target.Id));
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
