using System.Net.Http.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

using static Agentstration.Management.Tests.BootstrapApplicationTestFixture;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task CatalogDriftInvalidatesTheWholePlanBeforeAnyTargetIsCreated()
    {
        using var catalog = new PlanCatalog();
        await catalog.WriteAsync();
        await using var factory = PlanFactory(catalog);
        using var client = factory.CreateClient();
        var applications = FuturePlan();
        using var previewResponse = await client.PostAsJsonAsync("/api/bootstrap/profiles/preview", new BootstrapProfilePreviewRequest([], Applications: applications));
        previewResponse.EnsureSuccessStatusCode();
        var preview = (await previewResponse.Content.ReadFromJsonAsync<BootstrapCompositionPreview>())!;
        await File.AppendAllTextAsync(System.IO.Path.Combine(catalog.Path, "tenant", "10.yaml"), "\n# Changed after preview\n");
        using var accepted = await client.PostAsJsonAsync("/api/bootstrap/applications", new ApplyBootstrapProfilesRequest([], preview.Digest, RequestId: Guid.NewGuid(), Applications: applications));
        accepted.EnsureSuccessStatusCode();
        var application = (await accepted.Content.ReadFromJsonAsync<BootstrapApplicationResource>())!;
        var done = await WaitForApplicationAsync(client, application.Metadata.Name);
        Assert.AreEqual(BootstrapApplicationStatus.Failed, done.Definition.Status);
        Assert.AreEqual("bootstrap_application_invalid", done.Definition.Error);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.IsNull(await scope.ServiceProvider.GetRequiredService<IIdentityStore>().FindTenantByNameAsync("plan-tenant", default));
    }

    [TestMethod]
    public async Task ProfilesAtTheSameLevelCanHaveDifferentTargetsAndRetainTheirChosenOrder()
    {
        using var catalog = new PlanCatalog();
        await catalog.WriteAsync();
        await catalog.ProfileAsync("tenant-second", "tenant", "apiVersion: agentstration.io/v1\nkind: Parameter\nmetadata: { name: plan-second }\ndefinition: { displayName: Plan second, valueType: integer, value: 9 }\n");
        await using var factory = PlanFactory(catalog);
        using var client = factory.CreateClient();
        var context = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        BootstrapProfileApplication[] applications = [new("tenant-second", new(context.TenantId)), new("tenant", PlannedTarget: new("plan-tenant")), new("instance")];
        using var response = await client.PostAsJsonAsync("/api/bootstrap/profiles/preview", new BootstrapProfilePreviewRequest([], Applications: applications));
        response.EnsureSuccessStatusCode();
        var preview = (await response.Content.ReadFromJsonAsync<BootstrapCompositionPreview>())!;
        CollectionAssert.AreEqual(new[] { "instance", "tenant-second", "tenant" }, preview.Profiles.Select(item => item.Name).ToArray());
        using var accepted = await client.PostAsJsonAsync("/api/bootstrap/applications", new ApplyBootstrapProfilesRequest([], preview.Digest, RequestId: Guid.NewGuid(), Applications: applications));
        accepted.EnsureSuccessStatusCode();
        var done = await WaitForApplicationAsync(client, (await accepted.Content.ReadFromJsonAsync<BootstrapApplicationResource>())!.Metadata.Name);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, done.Definition.Status, done.Definition.Error);
        CollectionAssert.AreEqual(new[] { "plan-tenant", "plan-second", "plan-workspace", "plan-origin" },
            done.Definition.Resources.Select(item => item.Name).ToArray());
        await using var scope = factory.Services.CreateAsyncScope();
        using var system = scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var parameters = scope.ServiceProvider.GetRequiredService<ParameterManagementService>();
        var tenant = (await scope.ServiceProvider.GetRequiredService<IIdentityStore>().FindTenantByNameAsync("plan-tenant", default))!;
        Assert.IsNotNull(await parameters.GetExactAsync(ResourceScopeRef.Tenant(context.TenantId), "plan-second", default));
        Assert.IsNull(await parameters.GetExactAsync(ResourceScopeRef.Tenant(tenant.Id), "plan-second", default));
    }

    [TestMethod]
    public async Task WorkspaceCollisionAfterPreviewDoesNotAdoptTheWorkspaceOrAdmitAnApplication()
    {
        using var catalog = new PlanCatalog();
        await catalog.ProfileAsync("nantes-marker", "workspace", """
            apiVersion: agentstration.io/v1
            kind: Parameter
            metadata: { name: marker }
            definition: { displayName: Nantes marker, valueType: integer, value: 42 }
            """);
        await using var factory = PlanFactory(catalog);
        var caller = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        using var client = factory.CreateClient();
        var before = (await client.GetFromJsonAsync<BootstrapManagementView>("/api/bootstrap/profiles"))!;
        var profile = before.Catalog.Profiles.Single(value => value.Name == "nantes-marker");
        var selection = new BootstrapProfileSelection([])
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace,
                [new(profile.Version, profile.Digest, LocalProfile: profile.Name)], []),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 2,
                new(caller.TenantId, "nantes-b", "Nantes B"))
        };

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var scopes = services.GetRequiredService<IRequestContextScopeFactory>();
        var identities = services.GetRequiredService<IIdentityStore>();
        var planner = services.GetRequiredService<BootstrapProfileManagementService>();
        using var actor = scopes.Push(caller);
        var preview = await planner.PreviewAsync(selection, caller.PrincipalId, default);
        Assert.IsTrue(preview.CanApply);
        Assert.AreEqual(BootstrapDeclarativeActionKind.CreateWorkspace, preview.DeclarativePlan!.Actions[0].Kind);
        Assert.IsNull(await identities.FindWorkspaceByNameAsync(caller.TenantId, "nantes-b", default));

        var occupied = new Workspace(Guid.NewGuid(), caller.TenantId, "nantes-b", "Independently created",
            WorkspaceStatus.Active, DateTimeOffset.UnixEpoch);
        using (scopes.PushSystem()) await identities.AddWorkspaceAsync(occupied, default);

        var approval = new ApplyBootstrapProfilesRequest([], preview.Digest, RequestId: Guid.NewGuid())
        {
            Composition = selection.Composition,
            DeclarativePlanOptions = selection.DeclarativePlanOptions
        };
        var collision = await Assert.ThrowsExactlyAsync<BootstrapWorkspaceDestinationException>(
            () => planner.StartAsync(approval, caller.PrincipalId, default));
        Assert.AreEqual(BootstrapWorkspaceDestinationError.NameConflict, collision.Error);

        var surviving = await identities.FindWorkspaceByNameAsync(caller.TenantId, occupied.Name, default);
        Assert.AreEqual(occupied, surviving);
        using (scopes.PushSystem())
        {
            var parameters = services.GetRequiredService<ParameterManagementService>();
            Assert.IsNull(await parameters.GetExactAsync(ResourceScopeRef.Workspace(occupied.Id), "marker", default));
        }
        var after = (await client.GetFromJsonAsync<BootstrapManagementView>("/api/bootstrap/profiles"))!;
        CollectionAssert.AreEquivalent(before.Applications.Select(item => item.Uid).ToArray(), after.Applications.Select(item => item.Uid).ToArray());
    }
}
