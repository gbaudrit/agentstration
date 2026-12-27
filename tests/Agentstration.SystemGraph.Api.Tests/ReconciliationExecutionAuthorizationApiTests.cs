using System.Net;
using System.Net.Http.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Reconciliation;
using Agentstration.Reconciliation.Contracts;
using Agentstration.Resources;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class ReconciliationExecutionAuthorizationApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReconciliationMutationsRequireCurrentResourceWritePermission(bool canWrite)
    {
        var probe = new ExecutionProbe();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "SystemGraphTest";
                options.DefaultChallengeScheme = "SystemGraphTest";
            }).AddScheme<AuthenticationSchemeOptions, SystemGraphApiTests.GraphTestAuthenticationHandler>("SystemGraphTest", _ => { });
            services.AddSingleton<IReconciliationExecutionService>(probe);
        }));
        var bootstrap = await GetBootstrapContextAsync(factory);
        var identities = factory.Services.GetRequiredService<IIdentityStore>();
        var now = DateTimeOffset.UnixEpoch;
        var principal = new Principal(Guid.NewGuid(), PrincipalKind.Human, "Reconciliation operator", null, PrincipalStatus.Active, now);
        var permissions = new List<string> { AuthorizationPermissions.WorkspacesRead, AuthorizationPermissions.ResourcesRead };
        if (canWrite) permissions.Add(AuthorizationPermissions.ResourcesWrite);
        var role = new RoleDefinition(Guid.NewGuid(), "reconciliation-operator", "Reconciliation operator", permissions, false);
        var assignment = new RoleAssignment(Guid.NewGuid(), bootstrap.TenantId, principal.Id, PrincipalType.User, role.Id, AuthorizationScopes.Workspace(bootstrap.WorkspaceId));
        await identities.AddPrincipalAsync(principal, default);
        await identities.AddExternalIdentityAsync(new(Guid.NewGuid(), "system-graph-test", principal.Id.ToString(), principal.Id, now), default);
        await identities.AddMembershipAsync(new(Guid.NewGuid(), bootstrap.TenantId, principal.Id, MembershipStatus.Active, now), default);
        await identities.AddWorkspaceMembershipAsync(new(Guid.NewGuid(), bootstrap.WorkspaceId, principal.Id, MembershipStatus.Active, now), default);
        await identities.AddRoleDefinitionAsync(role, default);
        await identities.AddRoleAssignmentAsync(assignment, default);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-SystemGraph-Test-Subject", principal.Id.ToString());
        client.DefaultRequestHeaders.Add("X-Agentstration-Workspace", bootstrap.WorkspaceId.ToString());
        var route = $"/api/system-reconciliation/operations/{probe.OperationId:D}";
        using var read = await client.GetAsync(route);
        Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
        Assert.IsTrue(read.Headers.CacheControl?.NoStore);
        using var missing = await client.GetAsync($"/api/system-reconciliation/operations/{Guid.NewGuid():D}");
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);

        var request = new ReconciliationExecutionRequest(probe.OperationId,
            new("older-profile", "current-profile", ["agent-revision", "flow-version"]), new string('A', 64));
        async Task AssertMutationsAsync(bool permitted)
        {
            var expected = permitted ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
            using var execute = await client.PostAsJsonAsync("/api/system-reconciliation/execute", request);
            using var resume = await client.PostAsync(route + "/resume", null);
            using var cancel = await client.PostAsync(route + "/cancel", null);
            foreach (var response in new[] { execute, resume, cancel })
            {
                Assert.AreEqual(expected, response.StatusCode);
                if (permitted) Assert.IsTrue(response.Headers.CacheControl?.NoStore);
            }
        }

        await AssertMutationsAsync(canWrite);
        Assert.AreEqual(canWrite ? 3 : 0, probe.Mutations);
        await identities.RemoveRoleAssignmentAsync(assignment.Id, default);
        await AssertMutationsAsync(false);
        using var revoked = await client.GetAsync(route);
        Assert.AreEqual(HttpStatusCode.Forbidden, revoked.StatusCode);
        Assert.AreEqual(canWrite ? 3 : 0, probe.Mutations);
    }

    [TestMethod]
    public async Task TenantAdministrationRequiresTheCurrentTenantGrantForTheExactActorAndOwner()
    {
        await using var factory = Factory();
        var bootstrap = await GetBootstrapContextAsync(factory);
        var services = factory.Services;
        var identities = services.GetRequiredService<IIdentityStore>();
        var operations = await services.GetRequiredService<IOperationalTopologyProvisioner>()
            .GetTenantOperationsWorkspaceAsync(bootstrap.TenantId, default);
        var principal = new Principal(Guid.NewGuid(), PrincipalKind.Human, "Reconciliation tenant operator", null,
            PrincipalStatus.Active, DateTimeOffset.UnixEpoch);
        var writer = new RoleDefinition(Guid.NewGuid(), "reconciliation-writer", "Reconciliation writer",
            [AuthorizationPermissions.ResourcesWrite], false);
        var assignment = new RoleAssignment(Guid.NewGuid(), bootstrap.TenantId, principal.Id, PrincipalType.User,
            writer.Id, AuthorizationScopes.Workspace(operations.Id));
        await identities.AddPrincipalAsync(principal, default);
        await identities.AddMembershipAsync(new(Guid.NewGuid(), bootstrap.TenantId, principal.Id, MembershipStatus.Active, DateTimeOffset.UnixEpoch), default);
        await identities.AddRoleDefinitionAsync(writer, default);
        await identities.AddRoleAssignmentAsync(assignment, default);

        var requestContext = new RequestContext(principal.Id, bootstrap.TenantId, operations.Id);
        var scopes = services.GetRequiredService<IRequestContextScopeFactory>();
        var families = services.GetRequiredService<IReconciliationExecutionFamilies>();
        var operationId = Guid.NewGuid();
        var workspaceKey = new ReconciliationExecutionKey(principal.Id, ResourceScopeRef.Workspace(operations.Id).Value, operationId);
        using (scopes.Push(requestContext))
            Assert.IsTrue(await families.HasCurrentWritePermissionAsync(workspaceKey, default));

        using var tenant = scopes.PushTenantAdministration(requestContext);
        var tenantKey = new ReconciliationExecutionKey(principal.Id, ResourceScopeRef.Tenant(bootstrap.TenantId).Value, operationId);
        Assert.IsFalse(await families.HasCurrentWritePermissionAsync(tenantKey, default));

        var tenantAssignment = assignment with { Id = Guid.NewGuid(), Scope = AuthorizationScopes.Tenant(bootstrap.TenantId) };
        await identities.AddRoleAssignmentAsync(tenantAssignment, default);
        Assert.IsTrue(await families.HasCurrentWritePermissionAsync(tenantKey, default));
        Assert.IsFalse(await families.HasCurrentWritePermissionAsync(tenantKey with { ActorId = bootstrap.PrincipalId }, default));
        Assert.IsFalse(await families.HasCurrentWritePermissionAsync(workspaceKey, default));

        await identities.RemoveRoleAssignmentAsync(tenantAssignment.Id, default);
        Assert.IsFalse(await families.HasCurrentWritePermissionAsync(tenantKey, default));
    }

    private sealed class ExecutionProbe : IReconciliationExecutionService
    {
        public Guid OperationId { get; } = Guid.NewGuid();
        public int Mutations { get; private set; }
        public Task<ReconciliationExecutionResult> ExecuteAsync(ReconciliationExecutionRequest request, CancellationToken cancellationToken)
        {
            Mutations++;
            return Task.FromResult(new ReconciliationExecutionResult(request.OperationId, "running", []));
        }
        public Task<ReconciliationExecutionResult?> ResumeAsync(Guid operationId, CancellationToken cancellationToken) => MutateAsync(operationId);
        public Task<ReconciliationExecutionResult?> CancelAsync(Guid operationId, CancellationToken cancellationToken) => MutateAsync(operationId);
        public Task<ReconciliationExecutionResult?> GetAsync(Guid operationId, CancellationToken cancellationToken) =>
            Task.FromResult<ReconciliationExecutionResult?>(operationId == OperationId ? new(operationId, "running", []) : null);
        private Task<ReconciliationExecutionResult?> MutateAsync(Guid operationId)
        {
            Mutations++;
            return GetAsync(operationId, default);
        }
    }
}
