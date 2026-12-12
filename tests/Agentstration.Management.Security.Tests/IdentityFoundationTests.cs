using System.Net;
using System.Net.Http.Json;
using Agentstration.Agents;
using Agentstration.Flows.Application;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Profiles;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class IdentityFoundationTests
{
    [TestMethod]
    public async Task ResourceWritesRequireTheExactOwnerContext()
    {
        await using var fixture = await IdentityFixture.CreateAsync(grantPlatformAdministrator: true);
        var operations = fixture.Services.GetRequiredService<ResourceScopeOperationService>();
        var executed = 0;

        using (fixture.OpenScope())
        {
            await Assert.ThrowsAsync<ResourceScopeAccessDeniedException>(() => operations.WriteAsync(
                AgentResourceKinds.Agent,
                ResourceScopeRef.Instance,
                AuthorizationPermissions.ResourcesWrite,
                _ => Task.FromResult(++executed),
                default));
            await Assert.ThrowsAsync<ResourceScopeAccessDeniedException>(() => operations.WriteAsync(
                AgentResourceKinds.Agent,
                ResourceScopeRef.Tenant(fixture.InitialContext.TenantId),
                AuthorizationPermissions.ResourcesWrite,
                _ => Task.FromResult(++executed),
                default));

            var workspaceResult = await operations.WriteAsync(
                AgentResourceKinds.Agent,
                ResourceScopeRef.Workspace(fixture.InitialContext.WorkspaceId),
                AuthorizationPermissions.ResourcesWrite,
                _ => Task.FromResult(++executed),
                default);
            Assert.AreEqual(1, workspaceResult);
        }

        using (fixture.Context.PushTenantAdministration(fixture.InitialContext))
        {
            var tenantResult = await operations.WriteAsync(
                AgentResourceKinds.Agent,
                ResourceScopeRef.Tenant(fixture.InitialContext.TenantId),
                AuthorizationPermissions.ResourcesWrite,
                _ => Task.FromResult(++executed),
                default);
            Assert.AreEqual(2, tenantResult);
        }

        using (fixture.Context.PushInstance(fixture.InitialContext))
        {
            var instanceResult = await operations.WriteAsync(
                AgentResourceKinds.Agent,
                ResourceScopeRef.Instance,
                AuthorizationPermissions.ResourcesWrite,
                _ => Task.FromResult(++executed),
                default);
            Assert.AreEqual(3, instanceResult);
        }
    }

    [TestMethod]
    public async Task BootstrapReturnsOwnerContextWithoutPublishingItGlobally()
    {
        await using var fixture = await IdentityFixture.CreateAsync();

        Assert.AreEqual(ControlPlaneAccessMode.Unavailable, fixture.Context.AccessMode);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = fixture.Context.Current);

        var context = await fixture.Bootstrap.EnsureInitializedAsync(default);

        Assert.AreEqual(fixture.InitialContext, context);
        Assert.AreEqual(ControlPlaneAccessMode.Unavailable, fixture.Context.AccessMode);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = fixture.Context.Current);
    }

    [TestMethod]
    public async Task EmptyDatabaseBootstrapsOnceAndUsesStableIds()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var first = fixture.Context.Current;
        var store = fixture.Services.GetRequiredService<IIdentityStore>();

        await fixture.Bootstrap.EnsureInitializedAsync(default);

        Assert.AreEqual(first, fixture.Context.Current);
        Assert.AreEqual(1, (await store.ListTenantsAsync(default)).Count);
        var workspaces = await store.ListWorkspacesAsync(first.TenantId, default);
        Assert.AreEqual(2, workspaces.Count);
        Assert.IsTrue(workspaces.Any(value => value.Kind == WorkspaceKind.TenantOperations));
        Assert.IsNotNull(await store.FindMembershipAsync(first.TenantId, first.UserId, default));
        Assert.IsNotNull(await store.FindWorkspaceMembershipAsync(first.WorkspaceId, first.PrincipalId, default));
        Assert.AreEqual(1, (await store.ListRoleAssignmentsAsync(first.TenantId, first.UserId, default)).Count);
    }

    [TestMethod]
    public async Task DevelopmentBootstrapCanGrantStablePlatformAdministration()
    {
        await using var fixture = await IdentityFixture.CreateAsync(grantPlatformAdministrator: true);
        var store = fixture.Services.GetRequiredService<IIdentityStore>();

        Assert.IsTrue(await store.IsPlatformAdministratorAsync(fixture.InitialContext.PrincipalId, default));

        await fixture.Bootstrap.EnsureInitializedAsync(default);
        Assert.AreEqual(1, (await store.ListPlatformAdministratorsAsync(default)).Count);
    }

    [TestMethod]
    public async Task OperationalTopologyIsStableIdempotentAndBackfillsEveryTenant()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var store = fixture.Services.GetRequiredService<IIdentityStore>();
        var topology = fixture.Services.GetRequiredService<IOperationalTopologyProvisioner>();
        var now = DateTimeOffset.UtcNow;
        var secondTenant = new Tenant(Guid.NewGuid(), "customer", "Customer", TenantStatus.Active, now);
        await store.AddTenantAsync(secondTenant, default);

        await topology.EnsureAllAsync(default);
        await topology.EnsureAllAsync(default);

        var systemTenant = (await store.ListTenantsAsync(default)).Single(value => value.Kind == TenantKind.System);
        Assert.IsNotNull(systemTenant);
        Assert.AreEqual(OperationalTopologyIdentities.SystemTenantName, systemTenant.Name);
        var instanceOperations = await topology.GetInstanceOperationsWorkspaceAsync(default);
        Assert.AreEqual(systemTenant.Id, instanceOperations.TenantId);
        Assert.AreEqual(WorkspaceKind.InstanceOperations, instanceOperations.Kind);
        var firstTenantOperations = await topology.GetTenantOperationsWorkspaceAsync(
            fixture.InitialContext.TenantId, default);
        var secondTenantOperations = await topology.GetTenantOperationsWorkspaceAsync(secondTenant.Id, default);
        Assert.AreEqual(WorkspaceKind.TenantOperations, firstTenantOperations.Kind);
        Assert.AreEqual(WorkspaceKind.TenantOperations, secondTenantOperations.Kind);
        Assert.AreNotEqual(firstTenantOperations.Id, secondTenantOperations.Id);
        var secondTenantWorkspaces = await store.ListWorkspacesAsync(secondTenant.Id, default);
        Assert.HasCount(1, secondTenantWorkspaces);
        Assert.IsTrue(OperationalTopologyIdentities.IsOperationalWorkspace(secondTenantWorkspaces[0]));
        using var systemScope = fixture.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var runtimeProfile = await fixture.Services.GetRequiredService<IResourceStore>()
            .GetExactAsync<RuntimeProfileResource>(ScopedResourceAddress.Create(
                ResourceScopeRef.Instance,
                ResourceNamespace.Default,
                RuntimeProfileResourceKinds.RuntimeProfile,
                "maf-builtin"), default);
        Assert.IsNotNull(runtimeProfile);
        var runtimePolicy = await fixture.Services.GetRequiredService<IResourceAccessPolicyService>()
            .GetAsync(runtimeProfile.Value.Uid, default);
        Assert.IsNotNull(runtimePolicy);
        Assert.IsFalse(runtimePolicy.Policy.Grants.Any(grant =>
            grant.TargetScopeRef == ResourceScopeRef.Workspace(instanceOperations.Id)
            || grant.TargetScopeRef == ResourceScopeRef.Workspace(firstTenantOperations.Id)
            || grant.TargetScopeRef == ResourceScopeRef.Workspace(secondTenantOperations.Id)));
        Assert.IsTrue(runtimePolicy.Policy.Grants.Any(grant =>
            grant.TargetScopeRef == ResourceScopeRef.Workspace(fixture.InitialContext.WorkspaceId)));
    }

    [TestMethod]
    public async Task ConsoleContextDiscoversAndSelectsEveryAuthorizedTenantWithoutPlatformAdministration()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var store = fixture.Services.GetRequiredService<IIdentityStore>();
        var experience = fixture.Services.GetRequiredService<IdentityExperienceService>();
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant(Guid.NewGuid(), "customer", "Customer", TenantStatus.Active, now);
        var workspace = new Workspace(Guid.NewGuid(), tenant.Id, "operations", "Operations", WorkspaceStatus.Active, now);
        await store.AddTenantAsync(tenant, default);
        await store.AddWorkspaceAsync(workspace, default);
        await store.AddMembershipAsync(new TenantMembership(
            Guid.NewGuid(), tenant.Id, fixture.InitialContext.PrincipalId, MembershipStatus.Active, now), default);
        await store.AddWorkspaceMembershipAsync(new WorkspaceMembership(
            Guid.NewGuid(), workspace.Id, fixture.InitialContext.PrincipalId, MembershipStatus.Active, now), default);
        await store.AddRoleAssignmentAsync(new RoleAssignment(
            Guid.NewGuid(), tenant.Id, fixture.InitialContext.PrincipalId, PrincipalType.User,
            LocalEnvironmentBootstrapper.OwnerRoleId, AuthorizationScopes.Tenant(tenant.Id)), default);
        _ = await fixture.Services.GetRequiredService<IOperationalTopologyProvisioner>()
            .EnsureTenantAsync(tenant, default);

        var context = await experience.GetContextAsync(default);
        var selected = await experience.ValidateConsoleContextSelectionAsync(
            fixture.InitialContext.PrincipalId, ResourceScopeRef.Tenant(tenant.Id), default);

        Assert.IsTrue(context.AvailableContexts.Any(value =>
            value.Kind == IdentityConsoleContextKind.Tenant && value.TenantId == tenant.Id));
        Assert.IsTrue(context.AvailableContexts.Any(value =>
            value.Kind == IdentityConsoleContextKind.Workspace && value.WorkspaceId == workspace.Id));
        Assert.AreEqual(IdentityConsoleContextKind.Tenant, selected.Kind);
        Assert.AreEqual(tenant.Id, selected.OperationalContext.TenantId);
        var tenantOperations = await fixture.Services.GetRequiredService<IOperationalTopologyProvisioner>()
            .GetTenantOperationsWorkspaceAsync(tenant.Id, default);
        Assert.AreEqual(tenantOperations.Id, selected.OperationalContext.WorkspaceId);
        Assert.IsFalse(context.AvailableContexts.Any(value =>
            value.Kind == IdentityConsoleContextKind.Workspace
            && value.WorkspaceId == selected.OperationalContext.WorkspaceId));
    }

    [TestMethod]
    public async Task PrincipalPreferencesArePersistedPerPrincipal()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var store = fixture.Services.GetRequiredService<IIdentityStore>();
        var firstPrincipalId = fixture.Context.Current.PrincipalId;
        var secondPrincipal = new Principal(
            Guid.NewGuid(),
            PrincipalKind.Human,
            "Second user",
            null,
            PrincipalStatus.Active,
            DateTimeOffset.UtcNow);
        await store.AddPrincipalAsync(secondPrincipal, default);

        await store.UpsertPrincipalPreferencesAsync(
            new PrincipalPreferences(firstPrincipalId, ThemePreference.Dark, DateTimeOffset.UtcNow, "fr-FR"),
            default);
        await store.UpsertPrincipalPreferencesAsync(
            new PrincipalPreferences(secondPrincipal.Id, ThemePreference.Light, DateTimeOffset.UtcNow),
            default);

        Assert.AreEqual(ThemePreference.Dark, (await store.GetPrincipalPreferencesAsync(firstPrincipalId, default))?.Theme);
        Assert.AreEqual("fr-FR", (await store.GetPrincipalPreferencesAsync(firstPrincipalId, default))?.Language);
        Assert.AreEqual(ThemePreference.Light, (await store.GetPrincipalPreferencesAsync(secondPrincipal.Id, default))?.Theme);
        Assert.IsNull((await store.GetPrincipalPreferencesAsync(secondPrincipal.Id, default))?.Language);
    }

    [TestMethod]
    public async Task PersonalAccessTokenStoresOnlyAHashAndRevocationIsDurable()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var service = fixture.Services.GetRequiredService<PersonalAccessTokenService>();
        var store = fixture.Services.GetRequiredService<IPersonalAccessTokenStore>();

        var created = await service.CreateAsync(
            new(
                "Test token",
                fixture.Context.Current.WorkspaceId,
                [AuthorizationPermissions.ResourcesRead],
                DateTimeOffset.UtcNow.AddDays(30)),
            default);
        var secret = created.Token[(created.Metadata.TokenPrefix.Length + 1)..];
        var credential = await store.GetCredentialAsync(created.Metadata.Id, default);

        Assert.IsNotNull(credential);
        CollectionAssert.AreEqual(PersonalAccessTokenService.HashSecret(secret), credential.SecretHash);
        Assert.IsFalse(System.Text.Encoding.UTF8.GetString(credential.SecretHash).Contains(secret, StringComparison.Ordinal));
        Assert.IsTrue(await service.RevokeCurrentAsync(created.Metadata.Id, default));
        Assert.IsNotNull((await store.GetCredentialAsync(created.Metadata.Id, default))?.Token.RevokedAt);
    }

    [TestMethod]
    public async Task PersonalAccessTokenRestrictionIntersectsLiveWorkspacePermissions()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var authorization = fixture.Services.GetRequiredService<IAuthorizationService>();
        var current = fixture.Context.Current;
        var restricted = current with
        {
            Restriction = new AuthorizationRestriction(
                Guid.NewGuid(),
                current.WorkspaceId,
                new HashSet<string>([AuthorizationPermissions.ResourcesRead], StringComparer.Ordinal))
        };

        var permissions = await authorization.GetPermissionsAsync(restricted, default);
        Assert.IsTrue(permissions.Contains(AuthorizationPermissions.ResourcesRead));
        Assert.IsFalse(permissions.Contains(AuthorizationPermissions.ResourcesWrite));

        var wrongWorkspace = restricted with { WorkspaceId = Guid.NewGuid() };
        Assert.AreEqual(0, (await authorization.GetPermissionsAsync(wrongWorkspace, default)).Count);
    }

    [TestMethod]
    public async Task PersonalAccessTokenCannotManagePersonalAccessTokens()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var service = fixture.Services.GetRequiredService<PersonalAccessTokenService>();
        var current = fixture.Context.Current;
        using var restrictedScope = fixture.Context.Push(current with
        {
            Restriction = new AuthorizationRestriction(
                Guid.NewGuid(),
                current.WorkspaceId,
                new HashSet<string>([AuthorizationPermissions.ResourcesRead], StringComparer.Ordinal))
        });

        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => service.ListCurrentAsync(default));
    }

    [TestMethod]
    public async Task PlatformAdministratorCanRevokeAnotherPrincipalsPersonalAccessToken()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var service = fixture.Services.GetRequiredService<PersonalAccessTokenService>();
        var store = fixture.Services.GetRequiredService<IPersonalAccessTokenStore>();
        var identities = fixture.Services.GetRequiredService<IIdentityStore>();
        var current = fixture.Context.Current;
        var now = DateTimeOffset.UtcNow;
        var principal = new Principal(
            Guid.NewGuid(),
            PrincipalKind.Human,
            "Token owner",
            null,
            PrincipalStatus.Active,
            now);
        var token = new PersonalAccessToken(
            Guid.NewGuid(),
            principal.Id,
            current.WorkspaceId,
            "Automation",
            $"{PersonalAccessTokenService.TokenPrefix}{Guid.NewGuid():N}",
            [AuthorizationPermissions.ResourcesRead],
            now,
            now.AddDays(30),
            null,
            null);
        await identities.AddPrincipalAsync(principal, default);
        await identities.AddPlatformAdministratorAsync(new PlatformAdministrator(current.PrincipalId, now), default);
        await store.AddAsync(
            new PersonalAccessTokenCredential(token, PersonalAccessTokenService.HashSecret("secret")),
            default);

        Assert.IsTrue(await service.RevokeAsPlatformAdministratorAsync(principal.Id, token.Id, default));
        Assert.IsNotNull((await store.GetCredentialAsync(token.Id, default))?.Token.RevokedAt);
    }

    [TestMethod]
    public async Task BootstrapRepairsMissingWorkspaceMembershipAndOwnerAssignment()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var original = fixture.Context.Current;
        await fixture.ExecuteSqlAsync("DELETE FROM RoleAssignments; DELETE FROM TenantMemberships; DELETE FROM Workspaces;");

        var repaired = await fixture.Bootstrap.EnsureInitializedAsync(default);

        var store = fixture.Services.GetRequiredService<IIdentityStore>();
        Assert.AreEqual(original.TenantId, repaired.TenantId);
        Assert.AreEqual(original.UserId, repaired.UserId);
        Assert.AreNotEqual(original.WorkspaceId, repaired.WorkspaceId);
        Assert.IsNotNull(await store.FindMembershipAsync(repaired.TenantId, repaired.UserId, default));
        Assert.AreEqual(1, (await store.ListRoleAssignmentsAsync(repaired.TenantId, repaired.UserId, default)).Count);
        Assert.AreEqual(original, fixture.Context.Current, "Bootstrap must not replace the ambient request scope.");
    }

    [TestMethod]
    public async Task DuplicateTenantMembershipIsRejected()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var context = fixture.Context.Current;
        var store = fixture.Services.GetRequiredService<IIdentityStore>();
        var duplicate = new TenantMembership(Guid.NewGuid(), context.TenantId, context.UserId, MembershipStatus.Active, DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<ResourceConcurrencyException>(() => store.AddMembershipAsync(duplicate, default));
    }

    [TestMethod]
    public async Task TenantOwnerInheritsWorkspaceAccessButReaderCannotWriteAndUnassignedUserCannotRead()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var context = fixture.Context.Current;
        var store = fixture.Services.GetRequiredService<IIdentityStore>();
        var authorization = fixture.Services.GetRequiredService<IAuthorizationService>();
        Assert.IsTrue(await authorization.HasPermissionAsync(context, AuthorizationPermissions.ResourcesWrite, default));

        var now = DateTimeOffset.UtcNow;
        var reader = new RoleDefinition(Guid.NewGuid(), "Reader-test", "Reader", [AuthorizationPermissions.ResourcesRead], false);
        await store.AddRoleDefinitionAsync(reader, default);
        var readerPrincipal = new Principal(Guid.NewGuid(), PrincipalKind.Human, "Reader", null, PrincipalStatus.Active, now);
        await store.AddPrincipalAsync(readerPrincipal, default);
        await store.AddMembershipAsync(new TenantMembership(Guid.NewGuid(), context.TenantId, readerPrincipal.Id, MembershipStatus.Active, now), default);
        await store.AddWorkspaceMembershipAsync(new WorkspaceMembership(Guid.NewGuid(), context.WorkspaceId, readerPrincipal.Id, MembershipStatus.Active, now), default);
        await store.AddRoleAssignmentAsync(new RoleAssignment(Guid.NewGuid(), context.TenantId, readerPrincipal.Id, PrincipalType.User, reader.Id, AuthorizationScopes.Workspace(context.WorkspaceId)), default);
        var readerContext = context with { PrincipalId = readerPrincipal.Id };
        Assert.IsTrue(await authorization.HasPermissionAsync(readerContext, AuthorizationPermissions.ResourcesRead, default));
        Assert.IsFalse(await authorization.HasPermissionAsync(readerContext, AuthorizationPermissions.ResourcesWrite, default));

        var unassigned = new Principal(Guid.NewGuid(), PrincipalKind.Human, "Unassigned", null, PrincipalStatus.Active, now);
        await store.AddPrincipalAsync(unassigned, default);
        await store.AddMembershipAsync(new TenantMembership(Guid.NewGuid(), context.TenantId, unassigned.Id, MembershipStatus.Active, now), default);
        await store.AddWorkspaceMembershipAsync(new WorkspaceMembership(Guid.NewGuid(), context.WorkspaceId, unassigned.Id, MembershipStatus.Active, now), default);
        Assert.IsFalse(await authorization.HasPermissionAsync(context with { PrincipalId = unassigned.Id }, AuthorizationPermissions.ResourcesRead, default));
    }

    [TestMethod]
    public async Task ResourceLookupIsExplicitlyWorkspaceAndTenantScoped()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var identity = fixture.Services.GetRequiredService<IIdentityStore>();
        var resources = fixture.Services.GetRequiredService<IResourceStore>();
        var first = fixture.Context.Current;
        var now = DateTimeOffset.UtcNow;
        var secondWorkspace = new Workspace(Guid.NewGuid(), first.TenantId, "finance", "Finance", WorkspaceStatus.Active, now);
        await identity.AddWorkspaceAsync(secondWorkspace, default);

        var key = new ResourceKey(RuntimeProfileResourceKinds.RuntimeProfile, "shared");
        await resources.PutAsync(Profile("shared", first), null, true, default);
        var second = first with { WorkspaceId = secondWorkspace.Id };
        using (fixture.Context.Push(second))
        {
            await resources.PutAsync(Profile("shared", second), null, true, default);
            Assert.IsNotNull(await resources.GetAsync<RuntimeProfileResource>(key, default));
        }

        var otherTenant = new Tenant(Guid.NewGuid(), "other", "Other", TenantStatus.Active, now);
        await identity.AddTenantAsync(otherTenant, default);
        var otherWorkspace = new Workspace(Guid.NewGuid(), otherTenant.Id, "default", "Default", WorkspaceStatus.Active, now);
        await identity.AddWorkspaceAsync(otherWorkspace, default);
        using (fixture.Context.Push(second with { TenantId = otherTenant.Id, WorkspaceId = otherWorkspace.Id }))
            Assert.IsNull(await resources.GetAsync<RuntimeProfileResource>(key, default));
    }

    [TestMethod]
    public void RequestContextScopeIsAmbientAndRestoresUnavailableState()
    {
        var accessor = new CurrentRequestContext();
        var selected = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using (accessor.Push(selected))
        {
            Assert.AreEqual(selected, accessor.Current);
            Assert.AreEqual(selected.PrincipalId, accessor.ActorPrincipalId);
        }
        Assert.AreEqual(ControlPlaneAccessMode.Unavailable, accessor.AccessMode);
        Assert.IsFalse(accessor.IsInitialized);
        Assert.IsNull(accessor.ActorPrincipalId);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = accessor.Current);
    }

    [TestMethod]
    public void AdministrativeRequestContextsKeepTheActorWithoutBecomingWorkspaceContexts()
    {
        var accessor = new CurrentRequestContext();
        var operational = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        using (accessor.PushInstance(operational))
        {
            Assert.AreEqual(ControlPlaneAccessMode.Instance, accessor.AccessMode);
            Assert.IsFalse(accessor.IsInitialized);
            Assert.AreEqual(operational.PrincipalId, accessor.ActorPrincipalId);
        }

        using (accessor.PushTenantAdministration(operational))
        {
            Assert.AreEqual(ControlPlaneAccessMode.TenantAdministration, accessor.AccessMode);
            Assert.IsFalse(accessor.IsInitialized);
            Assert.AreEqual(operational.PrincipalId, accessor.ActorPrincipalId);
        }
    }

    [TestMethod]
    public void ExplicitSystemScopeRestoresUnavailableState()
    {
        var accessor = new CurrentRequestContext();

        using (accessor.PushSystem())
        {
            Assert.AreEqual(ControlPlaneAccessMode.System, accessor.AccessMode);
            Assert.IsFalse(accessor.IsInitialized);
            Assert.ThrowsExactly<InvalidOperationException>(() => _ = accessor.Current);
        }

        Assert.AreEqual(ControlPlaneAccessMode.Unavailable, accessor.AccessMode);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = accessor.Current);
    }

    [TestMethod]
    public async Task WorkspaceCreationDoesNotRequireAResourceGroup()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var administration = fixture.Services.GetRequiredService<IdentityAdministrationService>();
        var store = fixture.Services.GetRequiredService<IIdentityStore>();

        var workspace = await administration.CreateWorkspaceAsync("support", "Customer support", default);

        Assert.AreEqual(fixture.Context.Current.TenantId, workspace.TenantId);
        Assert.AreEqual("support", workspace.Name);
    }

    [TestMethod]
    public async Task ReservedOperationalWorkspaceCannotBeCreatedOrSelectedAsBusinessWorkspace()
    {
        await using var fixture = await IdentityFixture.CreateAsync(grantPlatformAdministrator: true);
        using var requestScope = fixture.OpenScope();
        var administration = fixture.Services.GetRequiredService<IdentityAdministrationService>();
        var experience = fixture.Services.GetRequiredService<IdentityExperienceService>();

        await Assert.ThrowsAsync<ArgumentException>(() => administration.CreateWorkspaceAsync(
            OperationalTopologyIdentities.TenantOperationsWorkspaceName,
            "Reserved collision",
            default));
        var tenantOperations = await fixture.Services.GetRequiredService<IOperationalTopologyProvisioner>()
            .GetTenantOperationsWorkspaceAsync(fixture.InitialContext.TenantId, default);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => experience.ValidateWorkspaceSelectionAsync(
            tenantOperations.Id,
            default));
    }

    [TestMethod]
    public async Task ContextApiSelectsAnAuthorizedWorkspaceAndRejectsAnUnknownOne()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var created = await client.PostAsJsonAsync("/api/identity/workspaces", new { name = "finance", displayName = "Finance" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var workspace = await created.Content.ReadFromJsonAsync<Workspace>();
        Assert.IsNotNull(workspace);

        var selected = await client.PostAsJsonAsync("/api/identity/context/workspace", new { workspaceId = workspace.Id });
        Assert.AreEqual(HttpStatusCode.OK, selected.StatusCode);
        var context = await client.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.AreEqual(workspace.Id, context?.Context.WorkspaceId);

        using var staleCookieClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        staleCookieClient.DefaultRequestHeaders.Add(
            "Cookie",
            $"{RequestContextMiddleware.WorkspaceCookie}={Guid.NewGuid():D}");
        var recovered = await staleCookieClient.PostAsJsonAsync(
            "/bff/identity/context/workspace",
            new { workspaceId = workspace.Id });
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);

        var denied = await client.PostAsJsonAsync("/api/identity/context/workspace", new { workspaceId = Guid.NewGuid() });
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [TestMethod]
    public async Task ConsoleContextSelectionValidatesExactAuthorizedHierarchyWithoutPersistingNavigationCookies()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true");
            });
        using var client = factory.CreateClient();
        var initial = await client.GetFromJsonAsync<IdentityConsoleContextResponse>("/api/identity/context");
        Assert.IsNotNull(initial);
        var instance = initial.AvailableContexts.Single(value => value.Kind == IdentityConsoleContextKind.Instance);
        var tenant = initial.AvailableContexts.Single(value => value.Kind == IdentityConsoleContextKind.Tenant);
        Assert.IsTrue(initial.AvailableContexts.Any(value => value.Kind == IdentityConsoleContextKind.Workspace));

        var selectedInstance = await client.PostAsJsonAsync("/api/identity/context/selection",
            new SelectConsoleContextRequest(instance.ScopeRef));
        Assert.AreEqual(HttpStatusCode.OK, selectedInstance.StatusCode);
        Assert.IsFalse(selectedInstance.Headers.TryGetValues("Set-Cookie", out _));
        using var instanceContextRequest = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
        instanceContextRequest.Headers.Add(RequestContextMiddleware.ConsoleContextHeader, instance.ScopeRef);
        using var instanceContextResponse = await client.SendAsync(instanceContextRequest);
        var instanceContext = await instanceContextResponse.Content.ReadFromJsonAsync<IdentityConsoleContextResponse>();
        Assert.AreEqual(IdentityConsoleContextKind.Instance, instanceContext?.SelectedKind);
        Assert.AreEqual("/instance", instanceContext?.SelectedScopeRef);
        Assert.Contains(AuthorizationPermissions.RunsExecute, instanceContext!.Permissions);
        Assert.Contains(AuthorizationPermissions.RunsRead, instanceContext.Permissions);
        var topology = factory.Services.GetRequiredService<IOperationalTopologyProvisioner>();
        var instanceOperations = await topology.GetInstanceOperationsWorkspaceAsync(default);
        Assert.AreEqual(instanceOperations.Id, instanceContext?.Context.WorkspaceId);

        var selectedTenant = await client.PostAsJsonAsync("/api/identity/context/selection",
            new SelectConsoleContextRequest(tenant.ScopeRef));
        Assert.AreEqual(HttpStatusCode.OK, selectedTenant.StatusCode);
        using var tenantContextRequest = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
        tenantContextRequest.Headers.Add(RequestContextMiddleware.ConsoleContextHeader, tenant.ScopeRef);
        using var tenantContextResponse = await client.SendAsync(tenantContextRequest);
        var tenantContext = await tenantContextResponse.Content.ReadFromJsonAsync<IdentityConsoleContextResponse>();
        Assert.AreEqual(IdentityConsoleContextKind.Tenant, tenantContext?.SelectedKind);
        Assert.AreEqual(tenant.ScopeRef, tenantContext?.SelectedScopeRef);
        Assert.Contains(AuthorizationPermissions.RunsExecute, tenantContext!.Permissions);
        Assert.Contains(AuthorizationPermissions.RunsRead, tenantContext.Permissions);
        var tenantOperations = await topology.GetTenantOperationsWorkspaceAsync(tenant.TenantId!.Value, default);
        Assert.AreEqual(tenantOperations.Id, tenantContext?.Context.WorkspaceId);
        Assert.IsFalse(initial.AvailableContexts.Any(value =>
            value.Kind == IdentityConsoleContextKind.Workspace
            && (value.WorkspaceId == instanceOperations.Id
                || value.WorkspaceId == tenantOperations.Id)));

        using var delegatedContextRequest = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
        delegatedContextRequest.Headers.Add(RequestContextMiddleware.ConsoleContextHeader, instance.ScopeRef);
        using var delegatedContextResponse = await client.SendAsync(delegatedContextRequest);
        delegatedContextResponse.EnsureSuccessStatusCode();
        var delegatedContext = await delegatedContextResponse.Content
            .ReadFromJsonAsync<IdentityConsoleContextResponse>();
        Assert.AreEqual(IdentityConsoleContextKind.Instance, delegatedContext?.SelectedKind);
        Assert.AreEqual(instance.ScopeRef, delegatedContext?.SelectedScopeRef);

        using var requestScopedContext = new HttpRequestMessage(
            HttpMethod.Get, "/api/identity/administration-capabilities");
        requestScopedContext.Headers.Add(RequestContextMiddleware.ConsoleContextHeader, instance.ScopeRef);
        using var requestScopedResponse = await client.SendAsync(requestScopedContext);
        requestScopedResponse.EnsureSuccessStatusCode();
        Assert.IsFalse(requestScopedResponse.Headers.TryGetValues("Set-Cookie", out var requestScopedCookies)
            && requestScopedCookies.Any(value => value.StartsWith(
                $"{RequestContextMiddleware.ConsoleContextCookie}=", StringComparison.OrdinalIgnoreCase)));

        var denied = await client.PostAsJsonAsync("/api/identity/context/selection",
            new SelectConsoleContextRequest(ResourceScopeRef.Tenant(Guid.NewGuid()).Value));
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);

        using var unavailableRequest = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
        unavailableRequest.Headers.Add(
            RequestContextMiddleware.ConsoleContextHeader,
            ResourceScopeRef.Tenant(Guid.NewGuid()).Value);
        using var unavailableResponse = await client.SendAsync(unavailableRequest);
        Assert.AreEqual(HttpStatusCode.Forbidden, unavailableResponse.StatusCode);
    }

    [TestMethod]
    public async Task TenantAdministratorSessionRevalidatesThroughItsOperationalWorkspace()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var initial = await client.GetFromJsonAsync<IdentityConsoleContextResponse>("/api/identity/context");
        Assert.IsNotNull(initial);
        var tenant = initial.AvailableContexts.Single(value => value.Kind == IdentityConsoleContextKind.Tenant);

        using var selected = await client.PostAsJsonAsync("/api/identity/context/selection",
            new SelectConsoleContextRequest(tenant.ScopeRef));
        selected.EnsureSuccessStatusCode();
        using var revalidatedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/identity/context");
        revalidatedRequest.Headers.Add(RequestContextMiddleware.ConsoleContextHeader, tenant.ScopeRef);
        using var revalidatedResponse = await client.SendAsync(revalidatedRequest);
        var revalidated = await revalidatedResponse.Content.ReadFromJsonAsync<IdentityConsoleContextResponse>();

        Assert.AreEqual(IdentityConsoleContextKind.Tenant, revalidated?.SelectedKind);
        Assert.AreEqual(tenant.ScopeRef, revalidated?.SelectedScopeRef);
        var tenantOperations = await factory.Services.GetRequiredService<IOperationalTopologyProvisioner>()
            .GetTenantOperationsWorkspaceAsync(tenant.TenantId!.Value, default);
        Assert.AreEqual(tenantOperations.Id, revalidated?.Context.WorkspaceId);
    }

    [TestMethod]
    public async Task ExternalIdentityUsesIssuerAndSubjectAndIgnoresEmailChanges()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var requestScope = fixture.OpenScope();
        var store = fixture.Services.GetRequiredService<IIdentityStore>();
        var resolver = fixture.Services.GetRequiredService<IPrincipalResolver>();
        var now = DateTimeOffset.UtcNow;
        var first = new Principal(Guid.NewGuid(), PrincipalKind.Human, "First", "before@example.test", PrincipalStatus.Active, now);
        var second = new Principal(Guid.NewGuid(), PrincipalKind.Human, "Second", null, PrincipalStatus.Active, now);
        await store.AddPrincipalAsync(first, default);
        await store.AddPrincipalAsync(second, default);
        await store.AddExternalIdentityAsync(new ExternalIdentity(Guid.NewGuid(), "https://issuer-a.test", "same-subject", first.Id, now), default);
        await store.AddExternalIdentityAsync(new ExternalIdentity(Guid.NewGuid(), "https://issuer-b.test", "same-subject", second.Id, now), default);

        Assert.AreEqual(first.Id, (await resolver.ResolveAsync("https://issuer-a.test", "same-subject", default))?.Id);
        Assert.AreEqual(second.Id, (await resolver.ResolveAsync("https://issuer-b.test", "same-subject", default))?.Id);

        await store.UpdatePrincipalAsync(first with { Email = "after@example.test" }, default);
        Assert.AreEqual(first.Id, (await resolver.ResolveAsync("https://issuer-a.test", "same-subject", default))?.Id);
    }

    private static RuntimeProfileResource Profile(string id, RequestContext context) => new()
    {
        Metadata = new ResourceMetadata { Name = id },
        Kind = RuntimeProfileResourceKinds.RuntimeProfile,
        ApiVersion = ResourceApiVersions.CoreV1,
        ScopeRef = ResourceScopeRef.Workspace(context.WorkspaceId),
        Definition = new RuntimeProfileProperties { DisplayName = "Shared", RuntimeType = "Local" }
    };

    [TestMethod]
    public async Task OrganizationStructureApiCreatesUnderAnExplicitTenantFromInstanceContext()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(RequestContextMiddleware.ConsoleContextHeader, "/instance");
        using var tenantResponse = await client.PostAsJsonAsync("/api/identity/tenants", new CreateTenantRequest("structure-api", "Structure API"));
        Assert.AreEqual(HttpStatusCode.Created, tenantResponse.StatusCode);
        var tenant = await tenantResponse.Content.ReadFromJsonAsync<Tenant>();
        Assert.IsNotNull(tenant);
        using var workspaceResponse = await client.PostAsJsonAsync("/api/identity/organization/workspaces", new CreateTenantWorkspaceRequest(tenant.Id, "production", "Production"));
        Assert.AreEqual(HttpStatusCode.Created, workspaceResponse.StatusCode);
        var workspace = await workspaceResponse.Content.ReadFromJsonAsync<Workspace>();
        Assert.IsNotNull(workspace);
        Assert.AreEqual(tenant.Id, workspace.TenantId);
        var structure = await client.GetFromJsonAsync<OrganizationStructureResponse>("/api/identity/organization/structure");
        Assert.IsNotNull(structure);
        Assert.AreEqual(workspace.Id, structure.Tenants.Single(entry => entry.Tenant.Id == tenant.Id).Workspaces.Single().Id);
        client.DefaultRequestHeaders.Remove(RequestContextMiddleware.ConsoleContextHeader);
        client.DefaultRequestHeaders.Add(RequestContextMiddleware.ConsoleContextHeader, $"/workspaces/{workspace.Id:D}");
        using var denied = await client.PostAsJsonAsync("/api/identity/organization/workspaces", new CreateTenantWorkspaceRequest(Guid.NewGuid(), "forbidden", "Forbidden"));
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [TestMethod]
    public async Task OrganizationStructureRespectsAllThreeContextsAndProtectsOperationalTopology()
    {
        await using var fixture = await IdentityFixture.CreateAsync(grantPlatformAdministrator: true);
        var administration = fixture.Services.GetRequiredService<IdentityAdministrationService>();
        var topology = fixture.Services.GetRequiredService<IOperationalTopologyProvisioner>();
        await topology.EnsureAllAsync(default);
        var operations = await topology.GetInstanceOperationsWorkspaceAsync(default);
        var instanceContext = fixture.InitialContext with { TenantId = operations.TenantId, WorkspaceId = operations.Id };
        Tenant tenant;
        Workspace created;
        using (fixture.Context.PushInstance(instanceContext))
        {
            tenant = await administration.CreateTenantAsync("structure-tenant", "Structure Tenant", default);
            var tenantOperations = await topology.GetTenantOperationsWorkspaceAsync(tenant.Id, default);
            Assert.AreEqual(WorkspaceKind.TenantOperations, tenantOperations.Kind);
            created = await administration.CreateWorkspaceAsync(tenant.Id, "production", "Production", default);
            var view = await administration.GetStructureAsync(default);
            Assert.IsTrue(view.CanCreateTenant);
            Assert.IsTrue(view.Tenants.All(entry => entry.Tenant.Kind == TenantKind.Standard));
            Assert.IsTrue(view.Tenants.SelectMany(entry => entry.Workspaces).All(workspace => workspace.Kind == WorkspaceKind.Business));
            Assert.AreEqual(created.Id, view.Tenants.Single(entry => entry.Tenant.Id == tenant.Id).Workspaces.Single().Id);
            await Assert.ThrowsAsync<ResourceConcurrencyException>(() => administration.CreateTenantAsync(tenant.Name, "Duplicate", default));
            await Assert.ThrowsAsync<ArgumentException>(() => administration.CreateTenantAsync(OperationalTopologyIdentities.SystemTenantName, "Reserved", default));
            await Assert.ThrowsAsync<ArgumentException>(() => administration.CreateWorkspaceAsync(operations.TenantId, "forbidden", "Forbidden", default));
            await Assert.ThrowsAsync<ArgumentException>(() => administration.CreateWorkspaceAsync(tenant.Id, OperationalTopologyIdentities.TenantOperationsWorkspaceName, "Reserved", default));
        }
        using (fixture.Context.PushTenantAdministration(fixture.InitialContext))
        {
            var view = await administration.GetStructureAsync(default);
            Assert.IsFalse(view.CanCreateTenant);
            Assert.AreEqual(fixture.InitialContext.TenantId, view.Tenants.Single().Tenant.Id);
            Assert.IsTrue(view.Tenants.Single().Workspaces.All(workspace => workspace.TenantId == fixture.InitialContext.TenantId));
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => administration.CreateTenantAsync("forbidden", "Forbidden", default));
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => administration.CreateWorkspaceAsync(tenant.Id, "forbidden", "Forbidden", default));
        }
        using (fixture.OpenScope())
        {
            var sibling = await administration.CreateWorkspaceAsync("sibling", "Sibling", default);
            var view = await administration.GetStructureAsync(default);
            Assert.IsFalse(view.CanCreateTenant);
            Assert.AreEqual(fixture.InitialContext.WorkspaceId, view.Tenants.Single().Workspaces.Single().Id);
            Assert.IsFalse(view.Tenants.Single().Workspaces.Any(workspace => workspace.Id == sibling.Id));
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => administration.CreateWorkspaceAsync(tenant.Id, "forbidden", "Forbidden", default));
        }
    }

    [TestMethod]
    public async Task TenantAdministratorCannotUseInstanceStructureOrCreateOtherTenantWorkspaces()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var administration = fixture.Services.GetRequiredService<IdentityAdministrationService>();
        using (fixture.Context.PushTenantAdministration(fixture.InitialContext))
        {
            var view = await administration.GetStructureAsync(default);
            Assert.IsFalse(view.CanCreateTenant);
            Assert.IsTrue(view.Tenants.Single().CanCreateWorkspace);
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => administration.CreateWorkspaceAsync(Guid.NewGuid(), "forbidden", "Forbidden", default));
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => administration.CreateTenantAsync("forbidden", "Forbidden", default));
        }
        using (fixture.Context.PushInstance(fixture.InitialContext))
        {
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => administration.GetStructureAsync(default));
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => administration.CreateTenantAsync("forbidden", "Forbidden", default));
        }
    }

    private sealed class IdentityFixture : IAsyncDisposable
    {
        private readonly string directory;
        private IdentityFixture(string directory, ServiceProvider services, RequestContext initialContext)
        {
            this.directory = directory;
            Services = services;
            InitialContext = initialContext;
        }

        public ServiceProvider Services { get; }
        public RequestContext InitialContext { get; }
        public CurrentRequestContext Context => Services.GetRequiredService<CurrentRequestContext>();
        public ILocalEnvironmentBootstrapper Bootstrap => Services.GetRequiredService<ILocalEnvironmentBootstrapper>();
        public IDisposable OpenScope() => Context.Push(InitialContext);

        public static async Task<IdentityFixture> CreateAsync(bool grantPlatformAdministrator = false)
        {
            var directory = Path.Combine(Path.GetTempPath(), $"agentstration-identity-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(new LocalBootstrapOptions
            {
                GrantPlatformAdministrator = grantPlatformAdministrator
            });
            services.AddAgentstration(
                directory,
                controlPlaneConnectionString: $"Data Source={Path.Combine(directory, "control-plane.db")}");
            var provider = services.BuildServiceProvider();
            await provider.GetRequiredService<IResourceStore>().InitializeAsync(default);
            await provider.GetRequiredService<FlowService>().InitializeAsync(default);
            var initialContext = await provider.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            return new IdentityFixture(directory, provider, initialContext);
        }

        public async Task ExecuteSqlAsync(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "control-plane.db")}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }
}
