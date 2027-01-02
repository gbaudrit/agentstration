using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

using static Agentstration.Management.Tests.BootstrapApplicationTestFixture;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    private const string DestinationRoute = "/api/bootstrap/workspace-destination/preview";

    [TestMethod]
    public async Task WorkspaceDestinationPreviewUsesExplicitTenantAndNeverAllocatesTarget()
    {
        using var catalog = EmptyDestinationCatalog();
        await using var host = LoadTestFactory(catalogPath: catalog.Path);
        var caller = await host.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        using var client = host.CreateClient();
        await using var services = host.Services.CreateAsyncScope();
        var identities = services.ServiceProvider.GetRequiredService<IIdentityStore>();
        var current = (await identities.GetWorkspaceAsync(caller.TenantId, caller.WorkspaceId, default))!;
        var target = new Tenant(Guid.NewGuid(), "bootstrap-destination", "Destination Tenant", TenantStatus.Active, DateTimeOffset.UnixEpoch);
        await identities.AddTenantAsync(target, default);
        await services.ServiceProvider.GetRequiredService<IOperationalTopologyProvisioner>().EnsureTenantAsync(target, default);

        var resources = services.ServiceProvider.GetRequiredService<IResourceStore>();
        using (services.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var permissions = services.ServiceProvider.GetRequiredService<IResourceAccessPolicyService>();
            foreach (var (owner, name) in new[]
            {
                (ResourceScopeRef.Tenant(target.Id), "tenant-service"),
                (ResourceScopeRef.Tenant(caller.TenantId), "other-tenant-service"),
                (ResourceScopeRef.Instance, "shared-service"),
                (ResourceScopeRef.Instance, "private-service")
            })
            {
                var service = (await resources.PutExactAsync(owner, new ConnectedServiceResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ConnectedServiceResourceKinds.ConnectedService,
                    ScopeRef = owner,
                    Metadata = new() { Name = name },
                    Definition = new()
                    {
                        DisplayName = name,
                        Type = new() { Type = new("test-type"), TypeUid = Guid.NewGuid(), Version = "1.0.0", SchemaDigest = "test-digest" },
                        Options = JsonSerializer.SerializeToElement(new { })
                    }
                }, null, true, default)).Value;
                if (name == "shared-service")
                    await permissions.PutAsync(new(new(service.Uid, owner, service.Namespace, service.Kind),
                        [new(ResourceScopeRef.Tenant(target.Id), [ResourceAccessAction.Discover], IncludeDescendants: true)]), null, default);
            }
        }

        using var response = await client.PostAsJsonAsync(DestinationRoute,
            new BootstrapWorkspaceDestinationRequest(target.Id, $" {current.Name.ToUpperInvariant()} ", " New Workspace "));
        response.EnsureSuccessStatusCode();
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        var preview = (await response.Content.ReadFromJsonAsync<BootstrapWorkspaceDestination>())!;
        Assert.AreEqual(target.Id, preview.TenantId);
        Assert.AreEqual(new BootstrapPlannedTarget(target.Name, current.Name), preview.Target);
        Assert.AreEqual("New Workspace", preview.DisplayName);
        CollectionAssert.AreEquivalent(new[] { "tenant-service", "shared-service" }, preview.InheritedCandidates.Select(item => item.Name).ToArray());
        Assert.AreEqual(ResourceScopeKind.Tenant, preview.InheritedCandidates.Single(item => item.Name == "tenant-service").Owner);
        Assert.AreEqual(ResourceScopeKind.Instance, preview.InheritedCandidates.Single(item => item.Name == "shared-service").Owner);
        Assert.IsNull(await identities.FindWorkspaceByNameAsync(target.Id, current.Name, default));
        var view = (await client.GetFromJsonAsync<BootstrapManagementView>("/api/bootstrap/profiles"))!;
        Assert.IsEmpty(view.Applications);
        Assert.IsFalse(view.Workspaces.Any(item => item.TenantId == target.Id));
    }

    [TestMethod]
    public async Task WorkspaceDestinationRejectsInactiveTenantReservedAndConflictingNames()
    {
        using var catalog = EmptyDestinationCatalog();
        await using var host = LoadTestFactory(catalogPath: catalog.Path);
        var caller = await host.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        using var client = host.CreateClient();
        await using var services = host.Services.CreateAsyncScope();
        var identities = services.ServiceProvider.GetRequiredService<IIdentityStore>();
        var disabled = new Workspace(Guid.NewGuid(), caller.TenantId, "disabled-name", "Disabled Workspace",
            WorkspaceStatus.Disabled, DateTimeOffset.UnixEpoch);
        await identities.AddWorkspaceAsync(disabled, default);
        var inactiveTenant = new Tenant(Guid.NewGuid(), "inactive-target", "Inactive Tenant", TenantStatus.Disabled, DateTimeOffset.UnixEpoch);
        await identities.AddTenantAsync(inactiveTenant, default);
        var view = (await client.GetFromJsonAsync<BootstrapManagementView>("/api/bootstrap/profiles"))!;
        Assert.IsFalse(view.Tenants.Any(item => item.Id == inactiveTenant.Id || OperationalTopologyIdentities.IsReservedTenantName(item.Name)));
        Assert.IsFalse(view.Workspaces.Any(item => item.WorkspaceId == disabled.Id || OperationalTopologyIdentities.IsReservedWorkspaceName(item.WorkspaceName)));

        foreach (var (request, status, code) in new[]
        {
            (new BootstrapWorkspaceDestinationRequest(inactiveTenant.Id, "new-target", "New Workspace"),
                HttpStatusCode.BadRequest, "bootstrap_workspace_tenant_invalid"),
            (new BootstrapWorkspaceDestinationRequest(caller.TenantId, OperationalTopologyIdentities.TenantOperationsWorkspaceName, "New Workspace"),
                HttpStatusCode.BadRequest, "bootstrap_workspace_name_invalid"),
            (new BootstrapWorkspaceDestinationRequest(caller.TenantId, "new-target", " "),
                HttpStatusCode.BadRequest, "bootstrap_workspace_display_name_invalid"),
            (new BootstrapWorkspaceDestinationRequest(caller.TenantId, disabled.Name, "New Workspace"),
                HttpStatusCode.Conflict, "bootstrap_workspace_name_conflict")
        })
        {
            using var response = await client.PostAsJsonAsync(DestinationRoute, request);
            Assert.AreEqual(status, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), code);
        }
    }

    [TestMethod]
    public async Task WorkspaceOwnershipAloneDoesNotAllowBootstrapDestinationPreview()
    {
        await using var host = LoadTestFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "false"));
        var caller = await host.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        using var client = host.CreateClient();
        using var response = await client.PostAsJsonAsync(DestinationRoute,
            new BootstrapWorkspaceDestinationRequest(caller.TenantId, "new-target", "New Workspace"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static PlanCatalog EmptyDestinationCatalog()
    {
        var catalog = new PlanCatalog();
        Directory.CreateDirectory(catalog.Path);
        return catalog;
    }
}
