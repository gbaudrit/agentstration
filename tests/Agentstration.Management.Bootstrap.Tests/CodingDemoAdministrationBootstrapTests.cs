using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task CodingDemoCatalogProfileAdministersOnlyTheSelectedWorkspaceAndPreservesExplicitChoices()
    {
        using var directory = new TemporaryDirectory();
        var initial = Directory.CreateDirectory(Path.Combine(directory.Path, "installation"));
        await File.WriteAllTextAsync(Path.Combine(initial.FullName, "00-topology.yaml"), Tenant("product", "Product") + "\n---\n"
            + Workspace("demo", "Demo", "product") + "\n---\n" + Workspace("other", "Other", "product"));
        var profile = Directory.CreateDirectory(Path.Combine(directory.Path, "coding-demo-extensions"));
        foreach (var path in Directory.GetFiles(Path.Combine(FindRepositoryRoot(), "deploy/bootstrap/profiles/coding-demo-extensions"), "*.yaml"))
            File.Copy(path, Path.Combine(profile.FullName, Path.GetFileName(path)));
        await using var factory = Factory(initial.FullName, InitialPassword);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var store = services.GetRequiredService<IResourceStore>();
        // The API-only factory also provisions a configured Git Source registration.
        // This scenario models one newly enrolled installation per public extension ID.
        foreach (var registration in await store.ListExactAsync<Agentstration.Extensions.Contracts.ExtensionRegistrationResource>(
            ResourceScopeRef.Instance, "ExtensionRegistration", 0, 100, default))
            if (registration.Value.Definition.ExpectedExtensionId is "Agentstration.Extensions.Git" or "Agentstration.Extensions.GitHub")
                await store.DeleteExactAsync(new(ResourceScopeRef.Instance, registration.Value.Namespace, "ExtensionRegistration", registration.Value.Name), registration.ETag, default);
        var git = await SeedBootstrapFeaturesAsync(services, "local-git", "Agentstration.Extensions.Git");
        var github = await SeedBootstrapFeaturesAsync(services, "local-github", "Agentstration.Extensions.GitHub");
        var resolver = services.GetRequiredService<BootstrapAdministrationResources>();
        Assert.AreEqual(git.Registration.Uid, (await resolver.RegistrationAsync(new(Id: "Agentstration.Extensions.Git"), ResourceScopeRef.Instance, default)).Uid);
        Assert.AreEqual(github.Registration.Uid, (await resolver.RegistrationAsync(new(Id: "Agentstration.Extensions.GitHub"), ResourceScopeRef.Instance, default)).Uid);
        var identities = services.GetRequiredService<IIdentityStore>();
        var tenant = await identities.FindTenantByNameAsync("product", default);
        var demo = await identities.FindWorkspaceByNameAsync(tenant!.Id, "demo", default);
        var other = await identities.FindWorkspaceByNameAsync(tenant.Id, "other", default);
        var consumer = ResourceScopeRef.Workspace(demo!.Id);
        var bootstrap = services.GetRequiredService<DeclarativeBootstrapService>();
        var selection = new BootstrapProfileSelection(["coding-demo-extensions"]);
        Assert.IsFalse((await bootstrap.PreviewAsync(selection, default)).CanApply, "A target Workspace is an explicit reviewed input.");
        selection = selection with { Inputs = [new("coding-demo-extensions", "Agentstration:Bootstrap:Parameters:DemoWorkspaceLevel",
            "literal", JsonSerializer.SerializeToElement($"/tenants/{tenant.Id}/workspaces/{demo.Id}"))] };
        var preview = await bootstrap.PreviewAsync(selection, default);
        Assert.IsTrue(preview.CanApply, string.Join(";", preview.Resources.Select(value => value.Name + ": " + value.Message)));
        Assert.HasCount(6, preview.Resources);
        var access = services.GetRequiredService<ToolAccessService>();
        var policies = services.GetRequiredService<IResourceAccessPolicyService>();
        Assert.IsFalse(await access.IsEnabledAsync(git.Tool.Value, default));
        Assert.IsNull(await policies.GetAsync(github.Registration.Uid, default));
        var changed = selection with { Inputs = [new("coding-demo-extensions", "Agentstration:Bootstrap:Parameters:DemoWorkspaceLevel",
            "literal", JsonSerializer.SerializeToElement($"/tenants/{tenant.Id}/workspaces/{other!.Id}"))] };
        Assert.IsNotNull((await bootstrap.ExecuteAsync(changed, default, expectedDigest: preview.Digest)).Error,
            "A preview for one consumer cannot authorize another Workspace.");
        Assert.IsNull(await policies.GetAsync(github.Registration.Uid, default));
        var applied = await bootstrap.ExecuteAsync(selection, default, expectedDigest: preview.Digest);
        Assert.IsNull(applied.Error, applied.Error);
        foreach (var fixture in new[] { git, github })
        {
            var identity = ToolAccessService.Identity(fixture.Tool.Value);
            Assert.IsTrue(await access.IsEnabledAsync(fixture.Tool.Value, default));
            Assert.IsTrue((await policies.EvaluateAsync(identity, consumer, ResourceAccessAction.Use, default)).Allowed);
            Assert.IsFalse((await policies.EvaluateAsync(identity, ResourceScopeRef.Workspace(other!.Id), ResourceAccessAction.Use, default)).Allowed);
            Assert.IsEmpty((await policies.GetAsync(fixture.Registration.Uid, default))!.Policy.AllDescendantActions);
            var saved = await store.GetExactAsync<ToolResource>(new(ResourceScopeRef.Instance, default, "Tool", fixture.Tool.Value.Name), default);
            Assert.AreEqual(fixture.Tool.ETag, saved!.ETag);
            Assert.IsFalse(saved.Value.Definition.Enabled, "Activation must not rewrite managed definitions or execution pins.");
        }
        StoredResource<ToolResource> future;
        using (services.GetRequiredService<IResourceGovernanceContext>().Push(git.Authority))
            future = await store.PutExactAsync(ResourceScopeRef.Instance, git.Tool.Value with
            { Uid = Guid.Empty, ETag = null, Metadata = new() { Name = "future-git-tool" }, Definition = git.Tool.Value.Definition with { ExternalId = "future" } }, null, true, default);
        Assert.IsFalse(await access.IsEnabledAsync(future.Value, default));
        Assert.IsFalse((await policies.EvaluateAsync(ToolAccessService.Identity(future.Value), consumer, ResourceAccessAction.Use, default)).Allowed);
        var states = services.GetRequiredService<IResourceOperationalStateStore>();
        await states.PutAsync(ToolAccessService.Identity(git.Tool.Value), false, null, default);
        await policies.PutAsync(new(ToolAccessService.Identity(git.Tool.Value),
            [new(consumer, []) { DeniedActions = [ResourceAccessAction.Use] }]), null, default);
        var replay = await bootstrap.ExecuteAsync(selection, default);
        Assert.IsNull(replay.Error, replay.Error);
        Assert.IsTrue(replay.Resources.All(value => value.Disposition == BootstrapResourceDisposition.Skip));
        Assert.IsFalse(await access.IsEnabledAsync(git.Tool.Value, default));
        Assert.IsFalse((await policies.EvaluateAsync(ToolAccessService.Identity(git.Tool.Value), consumer, ResourceAccessAction.Use, default)).Allowed);
        Assert.IsFalse(await access.IsEnabledAsync(future.Value, default));
    }
}
