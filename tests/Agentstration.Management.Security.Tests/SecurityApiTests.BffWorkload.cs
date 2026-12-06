using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Security.AspNetCoreIdentity;
using Agentstration.Security.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task DevelopmentAuthenticationDoesNotAcceptAnInvalidInternalDelegation()
    {
        await using var factory = Factory("Development");
        using var client = UnredirectedClient(factory);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
        request.Headers.Authorization = new("Bearer", "agd_invalid");
        using var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task RegisteredBffCredentialAuthenticatesWithoutLeakingCredentialMaterial()
    {
        var fixture = BffFixture.Create();
        try
        {
            await using var factory = fixture.Factory();
            using var client = UnredirectedClient(factory);
            using var request = fixture.SignedRequest("primary");
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            StringAssert.Contains(body, "console-bff");
            StringAssert.Contains(body, "instance-a");
            Assert.IsFalse(body.Contains(fixture.Secret, StringComparison.Ordinal));
            Assert.IsFalse(body.Contains(fixture.Directory, StringComparison.OrdinalIgnoreCase));
        }
        finally { fixture.Dispose(); }
    }

    [TestMethod]
    public async Task BffLocalSessionAuthenticationReturnsAuthoritativePrincipalAndRevalidatesContext()
    {
        var fixture = BffFixture.Create();
        try
        {
            await using var factory = fixture.Factory();
            using var client = UnredirectedClient(factory);
            await BootstrapAsync(client, "bff-session-user");
            using var login = fixture.SignedRequest(
                "primary",
                "/api/internal/bff/sessions/local",
                method: HttpMethod.Post,
                json: JsonSerializer.Serialize(new BffLocalSessionRequest("bff-session-user", LocalPassword)));
            using var loginResponse = await client.SendAsync(login);
            var identity = await loginResponse.Content.ReadFromJsonAsync<BffSessionIdentityResponse>();

            Assert.AreEqual(HttpStatusCode.OK, loginResponse.StatusCode);
            Assert.IsNotNull(identity);
            Assert.AreEqual(BffSessionAuthenticationMethods.Local, identity.AuthenticationMethod);
            Assert.AreNotEqual(Guid.Empty, identity.TenantId);
            Assert.AreNotEqual(Guid.Empty, identity.WorkspaceId);

            using var validate = fixture.SignedRequest(
                "primary",
                "/api/internal/bff/sessions/validate",
                method: HttpMethod.Post,
                json: JsonSerializer.Serialize(new BffSessionValidationRequest(
                    identity.PrincipalId,
                    identity.TenantId,
                    identity.WorkspaceId,
                    identity.AuthenticationMethod,
                    identity.Provider,
                    identity.AuthenticationVersion)));
            using var validateResponse = await client.SendAsync(validate);
            var validation = await validateResponse.Content.ReadFromJsonAsync<BffSessionValidationResponse>();
            Assert.AreEqual(HttpStatusCode.OK, validateResponse.StatusCode);
            Assert.IsTrue(validation?.Active);

            using (var scope = factory.Services.CreateScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<LocalIdentityUser>>();
                var account = await users.FindByNameAsync("bff-session-user")
                    ?? throw new AssertFailedException("The local account was not created.");
                var revoked = await users.UpdateSecurityStampAsync(account);
                Assert.IsTrue(revoked.Succeeded);
            }
            using var revokedSession = fixture.SignedRequest(
                "primary",
                "/api/internal/bff/sessions/validate",
                method: HttpMethod.Post,
                json: JsonSerializer.Serialize(new BffSessionValidationRequest(
                    identity.PrincipalId,
                    identity.TenantId,
                    identity.WorkspaceId,
                    identity.AuthenticationMethod,
                    identity.Provider,
                    identity.AuthenticationVersion)));
            using var revokedResponse = await client.SendAsync(revokedSession);
            var revokedValidation = await revokedResponse.Content.ReadFromJsonAsync<BffSessionValidationResponse>();
            Assert.AreEqual(HttpStatusCode.OK, revokedResponse.StatusCode);
            Assert.IsFalse(revokedValidation?.Active);

            using var invalid = fixture.SignedRequest(
                "primary",
                "/api/internal/bff/sessions/local",
                method: HttpMethod.Post,
                json: JsonSerializer.Serialize(new BffLocalSessionRequest("bff-session-user", "wrong-password")));
            using var invalidResponse = await client.SendAsync(invalid);
            Assert.AreEqual(HttpStatusCode.Unauthorized, invalidResponse.StatusCode);
        }
        finally { fixture.Dispose(); }
    }

    [TestMethod]
    public async Task BffDelegationIsAudienceBoundAndRechecksCurrentPrincipalState()
    {
        var fixture = BffFixture.Create();
        try
        {
            await using var factory = fixture.Factory();
            using var client = UnredirectedClient(factory);
            await BootstrapAsync(client, "delegated-user");
            using var login = fixture.SignedRequest("primary", "/api/internal/bff/sessions/local",
                method: HttpMethod.Post,
                json: JsonSerializer.Serialize(new BffLocalSessionRequest("delegated-user", LocalPassword)));
            using var loginResponse = await client.SendAsync(login);
            var identity = await loginResponse.Content.ReadFromJsonAsync<BffSessionIdentityResponse>();
            Assert.AreEqual(HttpStatusCode.OK, loginResponse.StatusCode);
            Assert.IsNotNull(identity);

            var sessionId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var delegationRequest = new BffDelegationRequest(
                identity.PrincipalId, identity.TenantId, identity.WorkspaceId, sessionId,
                identity.AuthenticationMethod, identity.Provider, identity.AuthenticationVersion,
                InternalDelegationAudiences.Management);
            using var humanOnly = await client.PostAsJsonAsync("/api/internal/bff/delegations", delegationRequest);
            Assert.AreEqual(HttpStatusCode.Unauthorized, humanOnly.StatusCode);
            using var issue = fixture.SignedRequest("primary", "/api/internal/bff/delegations",
                method: HttpMethod.Post,
                json: JsonSerializer.Serialize(delegationRequest));
            using var issuedResponse = await client.SendAsync(issue);
            var issued = await issuedResponse.Content.ReadFromJsonAsync<BffDelegationResponse>();
            Assert.AreEqual(HttpStatusCode.OK, issuedResponse.StatusCode);
            Assert.IsNotNull(issued);
            StringAssert.StartsWith(issued.AccessToken, "agd_");
            var tokenClaims = new JsonWebTokenHandler().ReadJsonWebToken(issued.AccessToken[4..]).Claims
                .Select(value => value.Type).ToHashSet(StringComparer.Ordinal);
            Assert.IsFalse(tokenClaims.Contains("agentstration_provider"));
            Assert.IsFalse(tokenClaims.Contains("agentstration_authentication_version"));
            Assert.IsFalse(tokenClaims.Contains("email"));
            Assert.IsFalse(tokenClaims.Contains("role"));
            Assert.IsFalse(tokenClaims.Contains("permission"));
            using var keyRequest = fixture.SignedRequest("primary", "/api/internal/bff/delegation-keys");
            using var keyResponse = await client.SendAsync(keyRequest);
            Assert.AreEqual(HttpStatusCode.OK, keyResponse.StatusCode);
            using var keyDocument = JsonDocument.Parse(await keyResponse.Content.ReadAsStringAsync());
            var publishedKey = keyDocument.RootElement.GetProperty("keys")[0];
            Assert.IsTrue(publishedKey.TryGetProperty("n", out _));
            Assert.IsTrue(publishedKey.TryGetProperty("e", out _));
            Assert.IsFalse(publishedKey.TryGetProperty("d", out _));

            using var management = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
            management.Headers.Authorization = new("Bearer", issued.AccessToken);
            using var managementResponse = await client.SendAsync(management);
            Assert.AreEqual(HttpStatusCode.OK, managementResponse.StatusCode);
            var sibling = new Workspace(Guid.NewGuid(), identity.TenantId, "signed-scope-sibling", "Sibling",
                WorkspaceStatus.Active, DateTimeOffset.UtcNow);
            await factory.Services.GetRequiredService<IIdentityStore>().AddWorkspaceAsync(sibling, default);
            using var scopedClient = UnredirectedClient(factory);
            scopedClient.DefaultRequestHeaders.Authorization = new("Bearer", issued.AccessToken);
            using var roles = await scopedClient.PutAsJsonAsync(
                $"/api/identity/roles/workspace-reader?scopeRef=%2Fworkspaces%2F{sibling.Id:D}",
                new PutScopedRole("Sibling reader", ["agents/list"]));
            Assert.AreEqual(HttpStatusCode.Forbidden, roles.StatusCode);
            using var pat = await scopedClient.PostAsJsonAsync("/api/identity/pat", new
            {
                name = "Signed scope",
                workspaceId = sibling.Id,
                permissions = new[] { "agents/list" },
                expiresAt = DateTimeOffset.UtcNow.AddDays(1)
            });
            Assert.AreEqual(HttpStatusCode.Forbidden, pat.StatusCode);
            var localToken = await IssueForScopeAsync($"/workspaces/{identity.WorkspaceId:D}");
            var secondLocalToken = await IssueForScopeAsync($"/workspaces/{identity.WorkspaceId:D}");
            var siblingToken = await IssueForScopeAsync($"/workspaces/{sibling.Id:D}");
            var instanceToken = await IssueForScopeAsync("/instance");
            const string ownPatPath = "/api/identity/pat";
            var managedPatPath = $"/api/identity/principals/{identity.PrincipalId:D}/pat";
            foreach (var path in new[] { ownPatPath, managedPatPath })
            {
                var metadata = await scopedClient.GetFromJsonAsync<JsonElement[]>(path);
                Assert.IsNotNull(metadata);
                CollectionAssert.AreEquivalent(new[] { localToken, secondLocalToken },
                    metadata.Select(value => value.GetProperty("id").GetGuid()).ToArray());
                foreach (var outside in new[] { siblingToken, instanceToken })
                {
                    using var refused = await scopedClient.DeleteAsync($"{path}/{outside:D}");
                    Assert.AreEqual(HttpStatusCode.NotFound, refused.StatusCode);
                }
            }

            using var localRevocation = await scopedClient.DeleteAsync($"{ownPatPath}/{localToken:D}");
            Assert.AreEqual(HttpStatusCode.NoContent, localRevocation.StatusCode);
            using var bulk = await scopedClient.DeleteAsync(ownPatPath);
            Assert.AreEqual(HttpStatusCode.OK, bulk.StatusCode);
            Assert.AreEqual(1, (await bulk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revoked").GetInt32());
            var thirdLocalToken = await IssueForScopeAsync($"/workspaces/{identity.WorkspaceId:D}");
            using var managedBulk = await scopedClient.DeleteAsync(managedPatPath);
            Assert.AreEqual(HttpStatusCode.OK, managedBulk.StatusCode);
            Assert.AreEqual(1, (await managedBulk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revoked").GetInt32());
            var accountTokens = await client.GetFromJsonAsync<JsonElement[]>(ownPatPath);
            Assert.IsNotNull(accountTokens);
            CollectionAssert.AreEquivalent(new[] { localToken, secondLocalToken, thirdLocalToken, siblingToken, instanceToken },
                accountTokens.Select(value => value.GetProperty("id").GetGuid()).ToArray());
            CollectionAssert.AreEquivalent(new[] { siblingToken, instanceToken },
                accountTokens.Where(value => value.GetProperty("revokedAt").ValueKind == JsonValueKind.Null)
                    .Select(value => value.GetProperty("id").GetGuid()).ToArray());
            using var accountRevocation = await client.DeleteAsync(ownPatPath);
            Assert.AreEqual(HttpStatusCode.OK, accountRevocation.StatusCode);
            Assert.AreEqual(2, (await accountRevocation.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revoked").GetInt32());

            async Task<Guid> IssueForScopeAsync(string scopeRef)
            {
                using var response = await client.PostAsJsonAsync("/api/identity/pat", new
                {
                    name = "Account fixture token",
                    scopeRef,
                    permissions = new[] { "agents/list" },
                    expiresAt = DateTimeOffset.UtcNow.AddDays(1)
                });
                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
                var issuedToken = await response.Content.ReadFromJsonAsync<JsonElement>();
                return issuedToken.GetProperty("metadata").GetProperty("id").GetGuid();
            }

            using var lowerCaseScheme = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
            lowerCaseScheme.Headers.Authorization = new("bearer", issued.AccessToken);
            using var lowerCaseResponse = await client.SendAsync(lowerCaseScheme);
            Assert.AreEqual(HttpStatusCode.OK, lowerCaseResponse.StatusCode);

            using var wrongAudience = new HttpRequestMessage(HttpMethod.Get, "/api/work/workitems");
            wrongAudience.Headers.Authorization = new("Bearer", issued.AccessToken);
            using var wrongAudienceResponse = await client.SendAsync(wrongAudience);
            Assert.AreEqual(HttpStatusCode.Unauthorized, wrongAudienceResponse.StatusCode);

            var audienceRoutes = new[]
            {
                (InternalDelegationAudiences.Management, "/api/identity/context"),
                (InternalDelegationAudiences.Work, "/api/work/workitems"),
                (InternalDelegationAudiences.Flow, "/api/flows"),
                (InternalDelegationAudiences.Runtime, "/api/runtime/runs")
            };
            foreach (var (_, path) in audienceRoutes.Skip(2))
            {
                using var mismatch = new HttpRequestMessage(HttpMethod.Get, path);
                mismatch.Headers.Authorization = new("Bearer", issued.AccessToken);
                using var mismatchResponse = await client.SendAsync(mismatch);
                Assert.AreEqual(HttpStatusCode.Unauthorized, mismatchResponse.StatusCode, path);
            }
            foreach (var (audience, path) in audienceRoutes.Skip(1))
            {
                using var audienceIssue = fixture.SignedRequest("primary", "/api/internal/bff/delegations",
                    method: HttpMethod.Post,
                    json: JsonSerializer.Serialize(new BffDelegationRequest(
                        identity.PrincipalId, identity.TenantId, identity.WorkspaceId, sessionId,
                        identity.AuthenticationMethod, identity.Provider, identity.AuthenticationVersion, audience)));
                using var audienceIssueResponse = await client.SendAsync(audienceIssue);
                Assert.AreEqual(HttpStatusCode.OK, audienceIssueResponse.StatusCode, audience);
                var audienceToken = await audienceIssueResponse.Content.ReadFromJsonAsync<BffDelegationResponse>();
                Assert.IsNotNull(audienceToken);
                using var business = new HttpRequestMessage(HttpMethod.Get, path);
                business.Headers.Authorization = new("Bearer", audienceToken.AccessToken);
                using var businessResponse = await client.SendAsync(business);
                Assert.AreNotEqual(HttpStatusCode.Unauthorized, businessResponse.StatusCode, audience);
                foreach (var (otherAudience, otherPath) in audienceRoutes.Where(value => value.Item1 != audience))
                {
                    using var mismatch = new HttpRequestMessage(HttpMethod.Get, otherPath);
                    mismatch.Headers.Authorization = new("Bearer", audienceToken.AccessToken);
                    using var mismatchResponse = await client.SendAsync(mismatch);
                    Assert.AreEqual(HttpStatusCode.Unauthorized, mismatchResponse.StatusCode,
                        $"{audience} must not authorize {otherAudience}.");
                }
            }

            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
                var principal = await store.GetPrincipalAsync(identity.PrincipalId, CancellationToken.None);
                Assert.IsNotNull(principal);
                await store.UpdatePrincipalAsync(principal with { Status = PrincipalStatus.Disabled }, CancellationToken.None);
            }
            using var disabled = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
            disabled.Headers.Authorization = new("Bearer", issued.AccessToken);
            using var disabledResponse = await client.SendAsync(disabled);
            Assert.AreEqual(HttpStatusCode.Unauthorized, disabledResponse.StatusCode);

        }
        finally { fixture.Dispose(); }
    }

    [TestMethod]
    public async Task PlatformAdministratorMutationsRequireAnInstanceDelegation()
    {
        using var fixture = BffFixture.Create();
        await using var factory = fixture.Factory();
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "platform-delegation-owner");
        using var login = fixture.SignedRequest("primary", "/api/internal/bff/sessions/local",
            method: HttpMethod.Post,
            json: JsonSerializer.Serialize(new BffLocalSessionRequest("platform-delegation-owner", LocalPassword)));
        using var response = await owner.SendAsync(login);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var identity = await response.Content.ReadFromJsonAsync<BffSessionIdentityResponse>();
        Assert.IsNotNull(identity);
        var target = await CreateAccountAsync(owner, identity.WorkspaceId, "platform-delegation-target", BuiltInIdentityRoles.Viewer);
        using var targetLogin = fixture.SignedRequest("primary", "/api/internal/bff/sessions/local",
            method: HttpMethod.Post,
            json: JsonSerializer.Serialize(new BffLocalSessionRequest("platform-delegation-target", LocalPassword)));
        using var targetAuthenticated = await owner.SendAsync(targetLogin);
        Assert.AreEqual(HttpStatusCode.OK, targetAuthenticated.StatusCode);
        var targetIdentity = await targetAuthenticated.Content.ReadFromJsonAsync<BffSessionIdentityResponse>();
        Assert.IsNotNull(targetIdentity);
        using var targetSelectInstance = fixture.SignedRequest("primary", "/api/internal/bff/sessions/validate",
            method: HttpMethod.Post, json: JsonSerializer.Serialize(new BffSessionValidationRequest(
                targetIdentity.PrincipalId, targetIdentity.TenantId, targetIdentity.WorkspaceId, targetIdentity.AuthenticationMethod,
                targetIdentity.Provider, targetIdentity.AuthenticationVersion)
            { RequestedScope = ResourceScopeRef.Instance }));
        using var targetSelected = await owner.SendAsync(targetSelectInstance);
        var unprivilegedSelection = await targetSelected.Content.ReadFromJsonAsync<BffSessionValidationResponse>();
        Assert.IsNotNull(unprivilegedSelection);
        Assert.IsTrue(unprivilegedSelection.Active);
        Assert.AreEqual(BffSessionValidationResponse.ScopeDenied, unprivilegedSelection.ReasonCode);
        Assert.AreEqual(targetIdentity, unprivilegedSelection.Identity);
        Assert.IsNull(unprivilegedSelection.ValidatedScope);

        var identities = factory.Services.GetRequiredService<IIdentityStore>();
        var tenantRole = new RoleDefinition(Guid.NewGuid(), "tenant-operator", "Tenant operator",
            [AuthorizationPermissions.TenantsRead, AuthorizationPermissions.WorkspacesRead], false);
        await identities.AddRoleDefinitionAsync(tenantRole, default);
        await identities.AddRoleAssignmentAsync(new RoleAssignment(Guid.NewGuid(), identity.TenantId,
            target.PrincipalId, PrincipalType.User, tenantRole.Id, AuthorizationScopes.Tenant(identity.TenantId)), default);
        var tenantWorkspace = await identities.FindTenantOperationsWorkspaceAsync(identity.TenantId, default);
        Assert.IsNotNull(tenantWorkspace);
        Assert.IsNull(await identities.FindWorkspaceMembershipAsync(tenantWorkspace.Id, target.PrincipalId, default));
        var tenantScope = ResourceScopeRef.Tenant(identity.TenantId);
        using var selectTenant = fixture.SignedRequest("primary", "/api/internal/bff/sessions/validate",
            method: HttpMethod.Post, json: JsonSerializer.Serialize(new BffSessionValidationRequest(
                target.PrincipalId, targetIdentity.TenantId, targetIdentity.WorkspaceId,
                targetIdentity.AuthenticationMethod, targetIdentity.Provider, targetIdentity.AuthenticationVersion)
            {
                RequestedScope = tenantScope
            }));
        using var tenantSelected = await owner.SendAsync(selectTenant);
        var tenantContext = await tenantSelected.Content.ReadFromJsonAsync<BffSessionValidationResponse>();
        Assert.AreEqual(tenantScope, tenantContext?.ValidatedScope);
        Assert.AreEqual(tenantWorkspace.Id, tenantContext?.Identity?.WorkspaceId);
        using var tenantMember = await DelegatedClientAsync(identity.TenantId, tenantWorkspace.Id, targetIdentity);
        tenantMember.DefaultRequestHeaders.Add(RequestContextMiddleware.ConsoleContextHeader, tenantScope.Value);
        var tenantConsole = await tenantMember.GetFromJsonAsync<IdentityConsoleContextResponse>("/api/identity/context");
        Assert.AreEqual(IdentityConsoleContextKind.Tenant, tenantConsole?.SelectedKind);

        using var selectInstance = fixture.SignedRequest("primary", "/api/internal/bff/sessions/validate",
            method: HttpMethod.Post, json: JsonSerializer.Serialize(new BffSessionValidationRequest(
                identity.PrincipalId, identity.TenantId, identity.WorkspaceId, identity.AuthenticationMethod,
                identity.Provider, identity.AuthenticationVersion)
            { RequestedScope = ResourceScopeRef.Instance }));
        using var selected = await owner.SendAsync(selectInstance);
        Assert.AreEqual(HttpStatusCode.OK, selected.StatusCode);
        var selectedContext = await selected.Content.ReadFromJsonAsync<BffSessionValidationResponse>();
        Assert.IsNotNull(selectedContext?.Identity);
        Assert.IsTrue(selectedContext.Active);
        Assert.AreEqual(ResourceScopeRef.Instance, selectedContext.ValidatedScope);

        using var workspace = await DelegatedClientAsync(identity.TenantId, identity.WorkspaceId);
        using var instance = await DelegatedClientAsync(selectedContext.Identity.TenantId, selectedContext.Identity.WorkspaceId);
        instance.DefaultRequestHeaders.Add(RequestContextMiddleware.ConsoleContextHeader, ResourceScopeRef.Instance.Value);
        var consoleContext = await instance.GetFromJsonAsync<IdentityConsoleContextResponse>("/api/identity/context");
        Assert.IsNotNull(consoleContext);
        Assert.AreEqual(IdentityConsoleContextKind.Instance, consoleContext.SelectedKind);
        Assert.AreEqual(ResourceScopeRef.Instance.Value, consoleContext.SelectedScopeRef);
        var viewPath = $"/api/identity/principals/{target.PrincipalId:D}/instance-administration";
        using var workspaceView = await workspace.GetAsync(viewPath);
        Assert.AreEqual(HttpStatusCode.Forbidden, workspaceView.StatusCode);
        var instanceView = await instance.GetFromJsonAsync<InstancePrincipalAdministrationResponse>(viewPath);
        Assert.AreEqual(target.PrincipalId, instanceView?.Principal.Id);
        var path = $"/api/identity/platform-administrators/{target.PrincipalId:D}";
        using var workspaceGrant = await workspace.PutAsync(path, null);
        Assert.AreEqual(HttpStatusCode.Forbidden, workspaceGrant.StatusCode);
        using var instanceGrant = await instance.PutAsync(path, null);
        Assert.AreEqual(HttpStatusCode.OK, instanceGrant.StatusCode);

        using var workspaceRevoke = await workspace.DeleteAsync(path);
        Assert.AreEqual(HttpStatusCode.Forbidden, workspaceRevoke.StatusCode);
        Assert.IsTrue(await identities.IsPlatformAdministratorAsync(target.PrincipalId, default));

        var identityPath = $"/api/identity/principals/{target.PrincipalId:D}/external-identities";
        var link = new Agentstration.Identity.Contracts.LinkExternalIdentityRequest("https://accounts.example.test", "principal-fixture");
        using var workspaceLink = await workspace.PostAsJsonAsync(identityPath, link);
        Assert.AreEqual(HttpStatusCode.Forbidden, workspaceLink.StatusCode);
        using var instanceLink = await instance.PostAsJsonAsync(identityPath, link);
        Assert.AreEqual(HttpStatusCode.OK, instanceLink.StatusCode);
        var linked = await instanceLink.Content.ReadFromJsonAsync<ExternalIdentity>();
        Assert.IsNotNull(linked);
        var unlinkPath = $"{identityPath}/{linked.Id:D}";
        using var workspaceUnlink = await workspace.DeleteAsync(unlinkPath);
        Assert.AreEqual(HttpStatusCode.Forbidden, workspaceUnlink.StatusCode);
        Assert.HasCount(1, await identities.ListExternalIdentitiesAsync(target.PrincipalId, default));
        using var instanceUnlink = await instance.DeleteAsync(unlinkPath);
        Assert.AreEqual(HttpStatusCode.NoContent, instanceUnlink.StatusCode);

        using var workspaceAccounts = await workspace.GetAsync("/api/identity/accounts/");
        Assert.AreEqual(HttpStatusCode.Forbidden, workspaceAccounts.StatusCode);
        var instanceAccounts = await instance.GetFromJsonAsync<LocalAccountResponse[]>("/api/identity/accounts/");
        Assert.IsTrue(instanceAccounts?.Any(account => account.AccountId == target.AccountId) == true);

        var accountStatusPath = $"/api/identity/accounts/{target.AccountId:D}/status";
        using var workspaceDisable = await workspace.PutAsJsonAsync(accountStatusPath, new { enabled = false });
        Assert.AreEqual(HttpStatusCode.Forbidden, workspaceDisable.StatusCode);
        Assert.AreEqual(PrincipalStatus.Active, (await identities.GetPrincipalAsync(target.PrincipalId, default))?.Status);
        using var instanceDisable = await instance.PutAsJsonAsync(accountStatusPath, new { enabled = false });
        Assert.AreEqual(HttpStatusCode.OK, instanceDisable.StatusCode);
        using var workspaceEnable = await workspace.PutAsJsonAsync(accountStatusPath, new { enabled = true });
        Assert.AreEqual(HttpStatusCode.Forbidden, workspaceEnable.StatusCode);
        using var instanceEnable = await instance.PutAsJsonAsync(accountStatusPath, new { enabled = true });
        Assert.AreEqual(HttpStatusCode.OK, instanceEnable.StatusCode);
        Assert.AreEqual(PrincipalStatus.Active, (await identities.GetPrincipalAsync(target.PrincipalId, default))?.Status);

        var now = DateTimeOffset.UtcNow;
        var otherTenant = new Tenant(Guid.NewGuid(), "other-tenant", "Other tenant", TenantStatus.Active, now);
        var sibling = new Workspace(Guid.NewGuid(), identity.TenantId, "sibling", "Sibling", WorkspaceStatus.Active, now);
        var foreign = new Workspace(Guid.NewGuid(), otherTenant.Id, "foreign", "Foreign", WorkspaceStatus.Active, now);
        var disabled = new Workspace(Guid.NewGuid(), identity.TenantId, "disabled", "Disabled", WorkspaceStatus.Disabled, now);
        await identities.AddTenantAsync(otherTenant, default);
        await identities.AddWorkspaceAsync(sibling, default);
        await identities.AddWorkspaceAsync(foreign, default);
        await identities.AddWorkspaceAsync(disabled, default);
        using var tenantAdministrator = await DelegatedClientAsync(identity.TenantId, tenantWorkspace.Id);
        await AssertAccountCreationDeniedAsync(workspace, sibling.Id, "delegated-sibling");
        await AssertAccountCreationDeniedAsync(workspace, foreign.Id, "delegated-foreign");
        await AssertAccountCreationDeniedAsync(tenantAdministrator, foreign.Id, "delegated-foreign");
        await AssertAccountCreationDeniedAsync(instance, selectedContext.Identity.WorkspaceId, "instance-operations-account");
        await AssertAccountCreationDeniedAsync(instance, tenantWorkspace.Id, "tenant-operations-account");
        await AssertAccountCreationDeniedAsync(owner, tenantWorkspace.Id, "tenant-operations-account");
        using var inactiveTarget = await instance.PostAsJsonAsync("/api/identity/accounts/",
            new Agentstration.Identity.Contracts.CreateLocalAccountRequest(
                "inactive-workspace-account", LocalPassword, "Inactive Workspace account", null, disabled.Id, BuiltInIdentityRoles.Owner));
        Assert.AreEqual(HttpStatusCode.BadRequest, inactiveTarget.StatusCode);
        var workspaceAccount = await CreateAccountAsync(workspace, identity.WorkspaceId, "delegated-sibling", BuiltInIdentityRoles.Owner);
        var tenantAccount = await CreateAccountAsync(tenantAdministrator, sibling.Id, "delegated-tenant", BuiltInIdentityRoles.Owner);
        var instanceAccount = await CreateAccountAsync(instance, foreign.Id, "delegated-foreign", BuiltInIdentityRoles.Owner);
        await CreateAccountAsync(instance, sibling.Id, "instance-operations-account", BuiltInIdentityRoles.Owner);
        await CreateAccountAsync(instance, sibling.Id, "tenant-operations-account", BuiltInIdentityRoles.Owner);
        await CreateAccountAsync(instance, sibling.Id, "inactive-workspace-account", BuiltInIdentityRoles.Owner);
        Assert.IsNotNull(await identities.FindWorkspaceMembershipAsync(identity.WorkspaceId, workspaceAccount.PrincipalId, default));
        Assert.IsNotNull(await identities.FindWorkspaceMembershipAsync(sibling.Id, tenantAccount.PrincipalId, default));
        Assert.IsNotNull(await identities.FindWorkspaceMembershipAsync(foreign.Id, instanceAccount.PrincipalId, default));

        using var instanceRevoke = await instance.DeleteAsync(path);
        Assert.AreEqual(HttpStatusCode.NoContent, instanceRevoke.StatusCode);
        Assert.IsFalse(await identities.IsPlatformAdministratorAsync(target.PrincipalId, default));

        static async Task AssertAccountCreationDeniedAsync(HttpClient client, Guid workspaceId, string userName)
        {
            using var refused = await client.PostAsJsonAsync("/api/identity/accounts/",
                new Agentstration.Identity.Contracts.CreateLocalAccountRequest(
                    userName, LocalPassword, userName, null, workspaceId, BuiltInIdentityRoles.Owner));
            Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        async Task<HttpClient> DelegatedClientAsync(Guid tenantId, Guid workspaceId, BffSessionIdentityResponse? actor = null)
        {
            actor ??= identity;
            var sessionId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            using var issue = fixture.SignedRequest("primary", "/api/internal/bff/delegations",
                method: HttpMethod.Post, json: JsonSerializer.Serialize(new BffDelegationRequest(
                    actor.PrincipalId, tenantId, workspaceId, sessionId, actor.AuthenticationMethod,
                    actor.Provider, actor.AuthenticationVersion, InternalDelegationAudiences.Management)));
            using var issuedResponse = await owner.SendAsync(issue);
            Assert.AreEqual(HttpStatusCode.OK, issuedResponse.StatusCode);
            var delegation = await issuedResponse.Content.ReadFromJsonAsync<BffDelegationResponse>();
            Assert.IsNotNull(delegation);
            var client = UnredirectedClient(factory);
            client.DefaultRequestHeaders.Authorization = new("Bearer", delegation.AccessToken);
            return client;
        }
    }

    [TestMethod]
    public async Task BffRejectsDisabledWorkspaceSelectionAndDelegationWithoutInvalidatingTheOriginalSession()
    {
        using var fixture = BffFixture.Create();
        await using var factory = fixture.Factory();
        using var owner = UnredirectedClient(factory);
        const string userName = "disabled-bookmark-owner";
        await BootstrapAsync(owner, userName);
        using var login = fixture.SignedRequest("primary", "/api/internal/bff/sessions/local",
            method: HttpMethod.Post, json: JsonSerializer.Serialize(new BffLocalSessionRequest(userName, LocalPassword)));
        using var loginResponse = await owner.SendAsync(login);
        Assert.AreEqual(HttpStatusCode.OK, loginResponse.StatusCode);
        var identity = await loginResponse.Content.ReadFromJsonAsync<BffSessionIdentityResponse>();
        Assert.IsNotNull(identity);
        var store = factory.Services.GetRequiredService<IIdentityStore>();
        var workspace = new Workspace(Guid.NewGuid(), identity.TenantId, "bookmark-target", "Bookmark target", WorkspaceStatus.Active, DateTimeOffset.UtcNow);
        await store.AddWorkspaceAsync(workspace, default);
        var validation = new BffSessionValidationRequest(identity.PrincipalId, identity.TenantId, identity.WorkspaceId,
            identity.AuthenticationMethod, identity.Provider, identity.AuthenticationVersion)
        { RequestedScope = ResourceScopeRef.Workspace(workspace.Id) };

        var available = await ValidateAsync(validation);
        Assert.AreEqual(validation.RequestedScope, available.ValidatedScope);
        Assert.AreEqual(workspace.Id, available.Identity?.WorkspaceId);
        await store.UpdateWorkspaceAsync(workspace with { Status = WorkspaceStatus.Disabled }, default);

        var refused = await ValidateAsync(validation);
        Assert.IsTrue(refused.Active);
        Assert.AreEqual(BffSessionValidationResponse.ScopeDenied, refused.ReasonCode);
        Assert.AreEqual(identity, refused.Identity);
        Assert.IsNull(refused.ValidatedScope);

        var sessionId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var issue = new BffDelegationRequest(identity.PrincipalId, identity.TenantId, workspace.Id, sessionId,
            identity.AuthenticationMethod, identity.Provider, identity.AuthenticationVersion, InternalDelegationAudiences.Management);
        Assert.AreEqual(HttpStatusCode.Forbidden, await IssueStatusAsync(issue));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await IssueStatusAsync(issue with { AuthenticationVersion = "stale-version" }));
        Assert.AreEqual(HttpStatusCode.OK, await IssueStatusAsync(issue with { WorkspaceId = identity.WorkspaceId }));

        async Task<BffSessionValidationResponse> ValidateAsync(BffSessionValidationRequest request)
        {
            using var signed = fixture.SignedRequest("primary", "/api/internal/bff/sessions/validate",
                method: HttpMethod.Post, json: JsonSerializer.Serialize(request));
            using var response = await owner.SendAsync(signed);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<BffSessionValidationResponse>())!;
        }

        async Task<HttpStatusCode> IssueStatusAsync(BffDelegationRequest request)
        {
            using var signed = fixture.SignedRequest("primary", "/api/internal/bff/delegations",
                method: HttpMethod.Post, json: JsonSerializer.Serialize(request));
            using var response = await owner.SendAsync(signed);
            return response.StatusCode;
        }
    }

    [TestMethod]
    public async Task BffDelegationExpiresWithoutClockSkew()
    {
        var fixture = BffFixture.Create();
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        try
        {
            await using var factory = fixture.Factory(timeProvider: time);
            using var client = UnredirectedClient(factory);
            await BootstrapAsync(client, "delegation-expiry-user");
            using var login = fixture.SignedRequest("primary", "/api/internal/bff/sessions/local",
                method: HttpMethod.Post,
                json: JsonSerializer.Serialize(new BffLocalSessionRequest("delegation-expiry-user", LocalPassword)));
            using var loginResponse = await client.SendAsync(login);
            var identity = await loginResponse.Content.ReadFromJsonAsync<BffSessionIdentityResponse>();
            Assert.AreEqual(HttpStatusCode.OK, loginResponse.StatusCode);
            Assert.IsNotNull(identity);
            var sessionId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            using var issue = fixture.SignedRequest("primary", "/api/internal/bff/delegations",
                method: HttpMethod.Post,
                json: JsonSerializer.Serialize(new BffDelegationRequest(identity.PrincipalId, identity.TenantId,
                    identity.WorkspaceId, sessionId, identity.AuthenticationMethod, identity.Provider,
                    identity.AuthenticationVersion, InternalDelegationAudiences.Management)));
            using var issuedResponse = await client.SendAsync(issue);
            var issued = await issuedResponse.Content.ReadFromJsonAsync<BffDelegationResponse>();
            Assert.AreEqual(HttpStatusCode.OK, issuedResponse.StatusCode);
            Assert.IsNotNull(issued);
            using var before = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
            before.Headers.Authorization = new("Bearer", issued.AccessToken);
            using var beforeResponse = await client.SendAsync(before);
            Assert.AreEqual(HttpStatusCode.OK, beforeResponse.StatusCode);

            time.Advance(TimeSpan.FromSeconds(121));
            using var after = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
            after.Headers.Authorization = new("Bearer", issued.AccessToken);
            using var afterResponse = await client.SendAsync(after);
            Assert.AreEqual(HttpStatusCode.Unauthorized, afterResponse.StatusCode);
        }
        finally { fixture.Dispose(); }
    }

    [TestMethod]
    public async Task BffDelegationLosesAccessWhenWorkspaceMembershipIsRemoved()
    {
        var fixture = BffFixture.Create();
        try
        {
            await using var factory = fixture.Factory();
            using var administrator = UnredirectedClient(factory);
            await BootstrapAsync(administrator, "delegation-owner");
            var context = await administrator.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
            Assert.IsNotNull(context);
            var member = await CreateAccountAsync(administrator, context.Context.WorkspaceId,
                "delegation-member", BuiltInIdentityRoles.Viewer);
            using var login = fixture.SignedRequest("primary", "/api/internal/bff/sessions/local",
                method: HttpMethod.Post,
                json: JsonSerializer.Serialize(new BffLocalSessionRequest("delegation-member", LocalPassword)));
            using var loginResponse = await administrator.SendAsync(login);
            var identity = await loginResponse.Content.ReadFromJsonAsync<BffSessionIdentityResponse>();
            Assert.AreEqual(HttpStatusCode.OK, loginResponse.StatusCode);
            Assert.IsNotNull(identity);
            var sessionId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            using var issue = fixture.SignedRequest("primary", "/api/internal/bff/delegations",
                method: HttpMethod.Post,
                json: JsonSerializer.Serialize(new BffDelegationRequest(identity.PrincipalId, identity.TenantId,
                    identity.WorkspaceId, sessionId, identity.AuthenticationMethod, identity.Provider,
                    identity.AuthenticationVersion, InternalDelegationAudiences.Management)));
            using var issuedResponse = await administrator.SendAsync(issue);
            var issued = await issuedResponse.Content.ReadFromJsonAsync<BffDelegationResponse>();
            Assert.AreEqual(HttpStatusCode.OK, issuedResponse.StatusCode);
            Assert.IsNotNull(issued);
            using var before = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
            before.Headers.Authorization = new("Bearer", issued.AccessToken);
            using var beforeResponse = await administrator.SendAsync(before);
            Assert.AreEqual(HttpStatusCode.OK, beforeResponse.StatusCode);

            using var removal = await administrator.DeleteAsync(
                $"/api/identity/workspaces/{context.Context.WorkspaceId:D}/memberships/{member.PrincipalId:D}");
            Assert.AreEqual(HttpStatusCode.NoContent, removal.StatusCode);
            using var after = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
            after.Headers.Authorization = new("Bearer", issued.AccessToken);
            using var afterResponse = await administrator.SendAsync(after);
            Assert.AreEqual(HttpStatusCode.Unauthorized, afterResponse.StatusCode);
        }
        finally { fixture.Dispose(); }
    }

    [TestMethod]
    public async Task BffAuthenticationRejectsReplayCrossInstanceAndHumanCredentials()
    {
        var fixture = BffFixture.Create();
        try
        {
            await using var factory = fixture.Factory();
            using var client = UnredirectedClient(factory);
            const string nonce = "fixed-replay-nonce";
            using var first = fixture.SignedRequest("primary", nonce: nonce);
            using var firstResponse = await client.SendAsync(first);
            using var replay = fixture.SignedRequest("primary", nonce: nonce);
            using var replayResponse = await client.SendAsync(replay);
            using var wrongInstance = fixture.SignedRequest("primary", targetInstance: "instance-b");
            using var wrongInstanceResponse = await client.SendAsync(wrongInstance);
            using var anonymousResponse = await client.GetAsync("/api/internal/bff/trust");
            using var bearer = new HttpRequestMessage(HttpMethod.Get, "/api/internal/bff/trust");
            bearer.Headers.Authorization = new("Bearer", "agt_not-a-bff-credential");
            using var bearerResponse = await client.SendAsync(bearer);

            Assert.AreEqual(HttpStatusCode.OK, firstResponse.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, replayResponse.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, wrongInstanceResponse.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, bearerResponse.StatusCode);
        }
        finally { fixture.Dispose(); }
    }

    [TestMethod]
    public async Task OverlappingCredentialsAuthenticateAndRevocationIsExplicit()
    {
        var fixture = BffFixture.Create(includeNext: true);
        try
        {
            await using (var factory = fixture.Factory())
            {
                using var client = UnredirectedClient(factory);
                using var primary = fixture.SignedRequest("primary");
                using var next = fixture.SignedRequest("next");
                var responses = await Task.WhenAll(client.SendAsync(primary), client.SendAsync(next));
                using var primaryResponse = responses[0];
                using var nextResponse = responses[1];
                Assert.AreEqual(HttpStatusCode.OK, primaryResponse.StatusCode);
                Assert.AreEqual(HttpStatusCode.OK, nextResponse.StatusCode);
            }

            await using var revokedFactory = fixture.Factory(revokePrimary: true);
            using var revokedClient = UnredirectedClient(revokedFactory);
            using var revoked = fixture.SignedRequest("primary");
            using var revokedResponse = await revokedClient.SendAsync(revoked);
            using var active = fixture.SignedRequest("next");
            using var activeResponse = await revokedClient.SendAsync(active);
            Assert.AreEqual(HttpStatusCode.Unauthorized, revokedResponse.StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, activeResponse.StatusCode);
            var audit = await revokedFactory.Services.GetRequiredService<ISecurityAuditStore>()
                .ListLatestAsync(100, CancellationToken.None);
            Assert.IsTrue(audit.Any(value => value.Action == SecurityAuditActions.BffWorkloadCredentialRevoked));
        }
        finally { fixture.Dispose(); }
    }

    [TestMethod]
    public async Task BffCredentialDoesNotAuthorizeBusinessApisAndActionsAreAudited()
    {
        var fixture = BffFixture.Create(includeNext: true);
        try
        {
            await using var factory = fixture.Factory();
            using var client = UnredirectedClient(factory);
            using var trust = fixture.SignedRequest("primary");
            using var trustResponse = await client.SendAsync(trust);
            using var business = fixture.SignedRequest("primary", "/api/identity/principals");
            using var businessResponse = await client.SendAsync(business);
            using var invalid = fixture.SignedRequest("primary", signatureOverride: "invalid");
            using var invalidResponse = await client.SendAsync(invalid);

            var events = await factory.Services.GetRequiredService<ISecurityAuditStore>()
                .ListLatestAsync(100, CancellationToken.None);
            Assert.AreEqual(HttpStatusCode.OK, trustResponse.StatusCode);
            Assert.IsTrue(businessResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
            Assert.AreEqual(HttpStatusCode.Unauthorized, invalidResponse.StatusCode);
            Assert.IsTrue(events.Any(value => value.Action == SecurityAuditActions.BffWorkloadEnrolled));
            Assert.IsTrue(events.Any(value => value.Action == SecurityAuditActions.BffWorkloadCredentialRotated));
            Assert.IsTrue(events.Any(value => value.Action == SecurityAuditActions.BffWorkloadAuthenticated));
            Assert.IsTrue(events.Any(value => value.Action == SecurityAuditActions.BffWorkloadAuthenticationFailed));
            Assert.IsFalse(events.Any(value => value.ReasonCode?.Contains(fixture.Secret, StringComparison.Ordinal) == true));
        }
        finally { fixture.Dispose(); }
    }

    private sealed class BffFixture : IDisposable
    {
        private readonly string nextSecret;

        private BffFixture(string directory, string secret, string nextSecret, bool includeNext)
        {
            Directory = directory;
            Secret = secret;
            this.nextSecret = nextSecret;
            IncludeNext = includeNext;
            File.WriteAllText(Path.Combine(directory, "primary.key"), secret);
            File.WriteAllText(Path.Combine(directory, "next.key"), nextSecret);
        }

        public string Directory { get; }
        public string Secret { get; }
        private bool IncludeNext { get; }

        public static BffFixture Create(bool includeNext = false)
        {
            var directory = Path.Combine(Path.GetTempPath(), $"agentstration-bff-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(directory);
            return new(directory, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), includeNext);
        }

        public WebApplicationFactory<Program> Factory(bool revokePrimary = false, TimeProvider? timeProvider = null) =>
            SecurityApiTests.Factory("Local").WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Agentstration:BffWorkloadTrust:Enabled", "true");
                builder.UseSetting("Agentstration:BffWorkloadTrust:InstanceId", "instance-a");
                Credential(builder, 0, "primary", Path.Combine(Directory, "primary.key"), revokePrimary);
                if (IncludeNext) Credential(builder, 1, "next", Path.Combine(Directory, "next.key"), false);
                if (timeProvider is not null)
                    builder.ConfigureTestServices(services => services.AddSingleton(timeProvider));
            });

        public HttpRequestMessage SignedRequest(
            string credentialId,
            string path = "/api/internal/bff/trust",
            string? nonce = null,
            string targetInstance = "instance-a",
            string? signatureOverride = null,
            HttpMethod? method = null,
            string? json = null)
        {
            method ??= HttpMethod.Get;
            var content = json is null ? [] : Encoding.UTF8.GetBytes(json);
            var request = new HttpRequestMessage(method, path);
            if (json is not null)
                request.Content = new ByteArrayContent(content)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") }
                };
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            nonce ??= BffWorkloadAuthentication.CreateNonce();
            var hash = BffWorkloadAuthentication.HashContent(content);
            var canonical = BffWorkloadAuthentication.Canonicalize(method.Method, path, targetInstance, timestamp, nonce, hash);
            var key = Encoding.UTF8.GetBytes(credentialId == "primary" ? Secret : nextSecret);
            request.Headers.Add(BffWorkloadAuthentication.WorkloadHeader, "console-bff");
            request.Headers.Add(BffWorkloadAuthentication.CredentialHeader, credentialId);
            request.Headers.Add(BffWorkloadAuthentication.InstanceHeader, targetInstance);
            request.Headers.Add(BffWorkloadAuthentication.TimestampHeader, timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.Add(BffWorkloadAuthentication.NonceHeader, nonce);
            request.Headers.Add(BffWorkloadAuthentication.ContentHashHeader, hash);
            request.Headers.Add(BffWorkloadAuthentication.SignatureHeader,
                signatureOverride ?? BffWorkloadAuthentication.Sign(key, canonical));
            return request;
        }

        private static void Credential(IWebHostBuilder builder, int index, string id, string path, bool revoked)
        {
            var prefix = $"Agentstration:BffWorkloadTrust:Credentials:{index}";
            builder.UseSetting($"{prefix}:WorkloadId", "console-bff");
            builder.UseSetting($"{prefix}:CredentialId", id);
            builder.UseSetting($"{prefix}:SharedKeyFile", path);
            builder.UseSetting($"{prefix}:Revoked", revoked.ToString());
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }

    private sealed class ManualTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset now = initial;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }
}
