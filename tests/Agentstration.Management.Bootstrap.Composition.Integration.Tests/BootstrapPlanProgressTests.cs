using System.Net.Http.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

using static Agentstration.Management.Tests.BootstrapApplicationTestFixture;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task CancelledPlanKeepsEarlierTargetsAndDoesNotRunWorkspaceProfiles()
    {
        using var catalog = new PlanCatalog();
        await catalog.WriteAsync();
        var gate = new LoadTestGate { ResourceName = "plan-origin" };
        await using var factory = PlanFactory(catalog, gate);
        using var client = factory.CreateClient();
        var applications = FuturePlan();
        using var response = await client.PostAsJsonAsync("/api/bootstrap/profiles/preview", new BootstrapProfilePreviewRequest([], Applications: applications));
        response.EnsureSuccessStatusCode();
        var preview = (await response.Content.ReadFromJsonAsync<BootstrapCompositionPreview>())!;
        using var accepted = await client.PostAsJsonAsync("/api/bootstrap/applications", new ApplyBootstrapProfilesRequest([], preview.Digest, RequestId: Guid.NewGuid(), Applications: applications));
        accepted.EnsureSuccessStatusCode();
        var application = (await accepted.Content.ReadFromJsonAsync<BootstrapApplicationResource>())!;
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using var cancelled = await client.PostAsync($"/api/bootstrap/applications/{application.Metadata.Name}/cancel", null);
            cancelled.EnsureSuccessStatusCode();
        }
        finally { gate.Release.TrySetResult(); }
        var done = await WaitForApplicationAsync(client, application.Metadata.Name);
        Assert.AreEqual(BootstrapApplicationStatus.Cancelled, done.Definition.Status);
        Assert.IsTrue(done.Definition.Resources.Any(item => item.Profile == "instance"));
        Assert.IsFalse(done.Definition.Resources.Any(item => item.Profile == "workspace"));
    }

    [TestMethod]
    public async Task WorkspaceReaderCannotApproveObserveOrCancelTheOtherWorkspacePlan()
    {
        using var catalog = new PlanCatalog();
        const string echo = "bootstrap-echo";
        var flowManifest = Path.Combine(FindRepositoryRoot(), "deploy", "profiles", "previews",
            "2e65e8a4-0f73-49b6-ae24-636a65d7e793", "bootstrap", "echo", "10-flow.yaml");
        await catalog.ProfileAsync("nantes-marker", "workspace", await File.ReadAllTextAsync(flowManifest));
        var gate = new LoadTestGate { ResourceName = echo };
        await using var factory = PlanFactory(catalog).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            var flowHandler = services.Single(value => value.ServiceType == typeof(IBootstrapResourceHandler)
                && value.ImplementationType == typeof(FlowBootstrapResourceHandler));
            services.Remove(flowHandler);
            services.AddScoped<IBootstrapResourceHandler>(provider => new GatedBootstrapResourceHandler(
                ActivatorUtilities.CreateInstance<FlowBootstrapResourceHandler>(provider), gate));
        }));
        var admin = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        using var observer = factory.CreateClient();
        var before = (await observer.GetFromJsonAsync<BootstrapManagementView>("/api/bootstrap/profiles"))!;
        var profile = before.Catalog.Profiles.Single(value => value.Name == "nantes-marker");
        var selection = new BootstrapProfileSelection([], Target: new(admin.TenantId, admin.WorkspaceId))
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace,
                [new(profile.Version, profile.Digest, LocalProfile: profile.Name)], []),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 1)
        };

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var contexts = services.GetRequiredService<IRequestContextScopeFactory>();
        var identities = services.GetRequiredService<IIdentityStore>();
        var planner = services.GetRequiredService<BootstrapProfileManagementService>();
        var createdAt = DateTimeOffset.UnixEpoch;
        var sibling = new Workspace(Guid.NewGuid(), admin.TenantId, "nantes-b", "Nantes B", WorkspaceStatus.Initializing, createdAt);
        var reader = new Principal(Guid.NewGuid(), PrincipalKind.Human, "Nantes B reader", null, PrincipalStatus.Active, createdAt);
        var role = new RoleDefinition(Guid.NewGuid(), "nantes-reader", "Nantes reader", [AuthorizationPermissions.ResourcesRead], false);
        using (contexts.PushSystem())
        {
            await identities.AddWorkspaceAsync(sibling, default);
            await services.GetRequiredService<IWorkspaceProvisioner>().ProvisionAsync(sibling, default);
            await identities.AddPrincipalAsync(reader, default);
            await identities.AddMembershipAsync(new(Guid.NewGuid(), admin.TenantId, reader.Id, MembershipStatus.Active, createdAt), default);
            await identities.AddWorkspaceMembershipAsync(new(Guid.NewGuid(), sibling.Id, reader.Id, MembershipStatus.Active, createdAt), default);
            await identities.AddRoleDefinitionAsync(role, default);
            await identities.AddRoleAssignmentAsync(new(Guid.NewGuid(), admin.TenantId, reader.Id, PrincipalType.User, role.Id,
                AuthorizationScopes.Workspace(sibling.Id)), default);
        }
        var readerContext = new RequestContext(reader.Id, admin.TenantId, sibling.Id);
        await services.GetRequiredService<IAuthorizationService>().EnsurePermissionAsync(readerContext, AuthorizationPermissions.ResourcesRead, default);

        using var adminContext = contexts.Push(admin);
        var preview = await planner.PreviewAsync(selection, admin.PrincipalId, default);
        Assert.IsTrue(preview.CanApply);
        Assert.AreEqual(BootstrapDeclarativeActionKind.Create, preview.DeclarativePlan!.Actions.Single().Kind);
        var approval = new ApplyBootstrapProfilesRequest([], preview.Digest, selection.Target, RequestId: Guid.NewGuid())
        {
            Composition = selection.Composition,
            DeclarativePlanOptions = selection.DeclarativePlanOptions
        };
        using (contexts.Push(readerContext))
            await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => planner.StartAsync(approval, reader.Id, default));
        var denied = (await observer.GetFromJsonAsync<BootstrapManagementView>("/api/bootstrap/profiles"))!;
        CollectionAssert.AreEquivalent(before.Applications.Select(item => item.Uid).ToArray(), denied.Applications.Select(item => item.Uid).ToArray());

        var application = await planner.StartAsync(approval, admin.PrincipalId, default);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using (contexts.Push(readerContext))
            {
                await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => planner.GetApplicationAsync(application.Name, reader.Id, default));
                await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => planner.CancelAsync(application.Name, reader.Id, default));
            }
            var running = await planner.GetApplicationAsync(application.Name, admin.PrincipalId, default);
            Assert.IsNotNull(running);
            Assert.AreEqual(BootstrapApplicationStatus.Running, running.Definition.Status);
            Assert.IsFalse(running.Definition.CancellationRequested);
        }
        finally { gate.Release.TrySetResult(); }

        var done = await WaitForApplicationAsync(observer, application.Name);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, done.Definition.Status, done.Definition.Error);
        var journal = done.Definition.DeclarativeExecution;
        Assert.IsNotNull(journal);
        Assert.AreEqual(preview.Digest, journal.ApprovedPlan.Fingerprint);
        var step = journal.Steps.Single();
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State, step.Code);
        Assert.AreEqual(new ScopedResourceAddress(ResourceScopeRef.Workspace(admin.WorkspaceId), ResourceNamespace.Default, "Flow", echo),
            step.Receipt?.Address);
    }

    [TestMethod]
    public async Task DeferredValidationFailureStopsThePlanAndPreservesItsEarlierResources()
    {
        using var catalog = new PlanCatalog();
        await catalog.WriteAsync();
        var file = System.IO.Path.Combine(catalog.Path, "workspace", "10.yaml");
        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace("flowKind: workflow", "flowKind: unknown-kind", StringComparison.Ordinal));
        await using var factory = PlanFactory(catalog);
        using var client = factory.CreateClient();
        var applications = FuturePlan();
        using var response = await client.PostAsJsonAsync("/api/bootstrap/profiles/preview", new BootstrapProfilePreviewRequest([], Applications: applications));
        response.EnsureSuccessStatusCode();
        var preview = (await response.Content.ReadFromJsonAsync<BootstrapCompositionPreview>())!;
        Assert.IsTrue(preview.CanApply);
        Assert.IsTrue(preview.Applications.Single(item => item.Profile == "workspace").ValidationDeferred);
        using var accepted = await client.PostAsJsonAsync("/api/bootstrap/applications", new ApplyBootstrapProfilesRequest([], preview.Digest, RequestId: Guid.NewGuid(), Applications: applications));
        accepted.EnsureSuccessStatusCode();
        var done = await WaitForApplicationAsync(client, (await accepted.Content.ReadFromJsonAsync<BootstrapApplicationResource>())!.Metadata.Name);
        Assert.AreEqual(BootstrapApplicationStatus.PartiallyApplied, done.Definition.Status);
        Assert.IsTrue(done.Definition.Resources.Any(item => item.Kind == "Tenant" && item.Disposition == BootstrapResourceDisposition.Create));
        Assert.IsTrue(done.Definition.Resources.Any(item => item.Kind == "Flow" && item.Disposition == BootstrapResourceDisposition.Failed));
        Assert.IsFalse(done.Definition.Resources.Any(item => item.Kind == "Entry"));
    }
}
