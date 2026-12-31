using System.IO.Compression;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IncompleteStartupApplicationsAreRetriedUntilTheySucceed(bool fail)
    {
        using var directory = new TemporaryDirectory();
        await ProbeProfileAsync(directory.Path, "bootstrap-probe");
        var probe = new StartupProbeHandler
        {
            ApplyOverride = fail ? () => throw new InvalidOperationException("Startup probe failed.")
                : () => BootstrapResourceApplyResult.Conflict
        };
        await using var factory = new BootstrapApiOnlyWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Authentication:Mode", "Local");
            builder.UseSetting("Agentstration:Extensions:DiscoverOnStartup", "false");
            builder.UseSetting("Agentstration:Bootstrap:Path", directory.Path);
            builder.UseSetting("Agentstration:Bootstrap:InitialProfiles:0", "bootstrap-probe");
            builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "false");
            builder.ConfigureServices(services => services.AddSingleton<IBootstrapResourceHandler>(probe));
        });
        var services = factory.Services;
        services.GetRequiredService<IConfiguration>()["Agentstration:Bootstrap:InitialBootstrapEnabled"] = "true";
        var startup = services.GetRequiredService<BootstrapStartupState>();

        if (fail)
            await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => RunStartupAttemptAsync(services, startup));
        else
            await RunStartupAttemptAsync(services, startup);

        var snapshot = startup.Read();
        Assert.AreEqual(!fail, snapshot.Ready);
        Assert.AreEqual(fail ? 1 : 0, snapshot.Failed);
        Assert.AreEqual(fail ? 0 : 1, snapshot.Conflicts);
        Assert.HasCount(1, probe.Attempts);

        probe.ApplyOverride = null;
        await RunStartupAttemptAsync(services, startup);
        snapshot = startup.Read();
        Assert.IsTrue(snapshot.Ready);
        Assert.AreEqual(1, snapshot.Created);

        await RunStartupAttemptAsync(services, startup);
        snapshot = startup.Read();
        Assert.IsTrue(snapshot.Ready);
        Assert.IsFalse(snapshot.AdministrationReady);
        Assert.AreEqual(0, startup.ReadResources(new(snapshot.AttemptId))!.Total);
        Assert.HasCount(2, probe.Attempts);
    }

    [TestMethod]
    [Timeout(180_000)]
    public async Task StartupRemembersDirectProfilesPerWorkspaceAndRefusesAnUnapprovedPack()
    {
        using var directory = new TemporaryDirectory();
        var topology = Directory.CreateDirectory(Path.Combine(directory.Path, "topology")).FullName;
        await File.WriteAllTextAsync(Path.Combine(topology, "profile.yaml"), Profile("topology", "instance"));
        await File.WriteAllTextAsync(Path.Combine(topology, "10-topology.yaml"), string.Join("\n---\n",
            PlatformAdministrator(), Tenant("pack-tenant", "Pack Tenant"),
            Workspace("first", "First", "pack-tenant"), Workspace("second", "Second", "pack-tenant")));
        var profile = Directory.CreateDirectory(Path.Combine(directory.Path, "workspace-direct")).FullName;
        var descriptor = Path.Combine(profile, "profile.yaml");
        await File.WriteAllTextAsync(descriptor, Profile("workspace-direct", "workspace") + "\n  version: 1.0.0");
        var manifest = Path.Combine(profile, "10-schema.yaml");
        await File.WriteAllTextAsync(manifest, StartupSchema("Startup fixture"));
        var bundle = Directory.CreateDirectory(Path.Combine(directory.Path, "workspace-pack")).FullName;
        await File.WriteAllTextAsync(Path.Combine(bundle, "profile.yaml"), Profile("workspace-pack", "workspace") + "\n  version: 1.0.0");
        await File.WriteAllTextAsync(Path.Combine(bundle, "10-pack.yaml"), """
            apiVersion: agentstration.io/v1
            kind: PackInstallation
            metadata: {name: startup-fixture}
            definition:
              source: {path: pack.zip}
            """);
        await WriteStartupPackAsync(Path.Combine(bundle, "pack.zip"));
        WebApplicationFactory<Program> CreateFactory(bool addSecondWorkspace = false) =>
            new BootstrapApiOnlyWebApplicationFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Data:Directory", Path.Combine(directory.Path, "data"));
                builder.UseSetting("Data:ControlPlanePath", Path.Combine(directory.Path, "control-plane.db"));
                builder.UseSetting("Data:FlowPath", Path.Combine(directory.Path, "flow-plane.db"));
                builder.UseSetting("ConnectionStrings:Identity", $"Data Source={Path.Combine(directory.Path, "identity.db")}");
                builder.UseSetting("Agentstration:Authentication:Mode", "Local");
                builder.UseSetting("Agentstration:Authentication:DataProtectionKeysPath", Path.Combine(directory.Path, "keys"));
                builder.UseSetting("Agentstration:Extensions:DiscoverOnStartup", "false");
                builder.UseSetting("Agentstration:Bootstrap:Secrets:AdminPassword", InitialPassword);
                builder.UseSetting("Agentstration:Bootstrap:Path", directory.Path);
                builder.UseSetting("Agentstration:Bootstrap:InitialProfiles:0", "topology");
                builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "true");
                builder.UseSetting("Agentstration:Bootstrap:InitialApplications:0:Profiles:0", "workspace-direct");
                builder.UseSetting("Agentstration:Bootstrap:InitialApplications:0:TargetLevel", "/tenants/pack-tenant/workspaces/first");
                if (addSecondWorkspace)
                {
                    builder.UseSetting("Agentstration:Bootstrap:InitialApplications:1:Profiles:0", "workspace-direct");
                    builder.UseSetting("Agentstration:Bootstrap:InitialApplications:1:TargetLevel", "/tenants/pack-tenant/workspaces/second");
                }
            });

        await using (var first = CreateFactory())
        {
            var firstSnapshot = first.Services.GetRequiredService<BootstrapStartupState>().Read();
            Assert.IsTrue(firstSnapshot.Ready, firstSnapshot.Failure?.Code);
            Assert.AreEqual(1, firstSnapshot.Created);
            await AssertDirectApplicationAsync(first, "first", "1.0.0", BootstrapResourceDisposition.Create);
        }

        await using var restart = CreateFactory(addSecondWorkspace: true);
        var services = restart.Services;
        var startup = services.GetRequiredService<BootstrapStartupState>();
        var snapshot = startup.Read();
        Assert.IsTrue(snapshot.Ready, snapshot.Failure?.Code);
        var resource = startup.ReadResources(new(snapshot.AttemptId))!.Items.Single();
        Assert.AreEqual("/tenants/pack-tenant/workspaces/second", resource.TargetLevel);
        Assert.AreEqual("created", resource.State);

        await RunStartupAttemptAsync(services, startup);
        snapshot = startup.Read();
        Assert.IsTrue(snapshot.Ready);
        Assert.IsFalse(snapshot.AdministrationReady);
        Assert.AreEqual(0, startup.ReadResources(new(snapshot.AttemptId))!.Total);
        await AssertDirectApplicationAsync(restart, "first", "1.0.0", BootstrapResourceDisposition.Create);
        await AssertDirectApplicationAsync(restart, "second", "1.0.0", BootstrapResourceDisposition.Create);

        await File.WriteAllTextAsync(manifest, StartupSchema("Changed startup fixture"));
        var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => RunStartupAttemptAsync(services, startup));
        StringAssert.Contains(failure.Message, "version '1.0.0' already has different content");

        await File.WriteAllTextAsync(descriptor, Profile("workspace-direct", "workspace") + "\n  version: 1.0.1");
        await RunStartupAttemptAsync(services, startup);
        snapshot = startup.Read();
        Assert.IsTrue(snapshot.Ready);
        Assert.AreEqual(2, snapshot.Skipped);
        Assert.AreEqual(2, startup.ReadResources(new(snapshot.AttemptId))!.Total);
        await AssertDirectApplicationAsync(restart, "first", "1.0.1", BootstrapResourceDisposition.Skip);
        await AssertDirectApplicationAsync(restart, "second", "1.0.1", BootstrapResourceDisposition.Skip);
        await AssertDirectApplicationAsync(restart, "first", "1.0.0", BootstrapResourceDisposition.Create);
        await AssertDirectApplicationAsync(restart, "second", "1.0.0", BootstrapResourceDisposition.Create);

        services.GetRequiredService<IConfiguration>()["Agentstration:Bootstrap:InitialApplications:1:Profiles:0"] = "workspace-pack";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var refused = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => RunStartupAttemptAsync(services, startup));
            Assert.AreEqual("bootstrap_pack_declarative_plan_required", refused.Message);
        }

        await using var scope = services.CreateAsyncScope();
        using var system = scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var target = await WorkspaceScopeAsync(scope.ServiceProvider, "second");
        var store = scope.ServiceProvider.GetRequiredService<IResourceStore>();
        Assert.IsEmpty(await store.ListExactAsync<InstalledPackResource>(target, PackKinds.InstalledPack, 0, 10, default));
        Assert.IsEmpty(await store.ListExactAsync<PackDeploymentResource>(target, PackDeploymentResource.ResourceKind, 0, 10, default));
        var packNamespace = new PackIdentity("fixture", "startup-fixture").Namespace;
        Assert.IsNull(await store.GetExactAsync<SchemaResource>(new(target, packNamespace, SchemaResourceKinds.Schema, "startup-fixture"), default));
        var history = scope.ServiceProvider.GetRequiredService<IBootstrapVersionHistory>();
        Assert.IsFalse((await history.ListProfilesAsync(default)).Any(item => item.Name == "workspace-pack"));
    }

    private static async Task RunStartupAttemptAsync(IServiceProvider services, BootstrapStartupState startup)
    {
        startup.Begin();
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BootstrapStartupCoordinator>().ExecuteAsync(_ => Task.CompletedTask, default);
        startup.Complete();
    }

    private static async Task AssertDirectApplicationAsync(WebApplicationFactory<Program> factory, string workspaceName,
        string version, BootstrapResourceDisposition disposition)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        using var system = scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var target = await WorkspaceScopeAsync(scope.ServiceProvider, workspaceName);
        var store = scope.ServiceProvider.GetRequiredService<IResourceStore>();
        var schema = await store.GetExactAsync<SchemaResource>(new(target, ResourceNamespace.Default, SchemaResourceKinds.Schema, "startup-fixture"), default);
        Assert.IsNotNull(schema);
        Assert.AreEqual("Startup fixture", schema.Value.Definition.DisplayName);

        var history = scope.ServiceProvider.GetRequiredService<IBootstrapVersionHistory>();
        var profile = (await history.ListProfilesAsync(default)).Single(item => item.Name == "workspace-direct");
        var application = (await history.ListHistoryAsync(target, profile.Id, version, default)).Single();
        Assert.AreEqual(BootstrapApplicationSource.Startup, application.Source);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, application.Status);
        Assert.AreEqual(disposition, application.Resources.Single(item => item.Kind == SchemaResourceKinds.Schema).Disposition);
    }

    private static async Task<ResourceScopeRef> WorkspaceScopeAsync(IServiceProvider services, string workspaceName)
    {
        var identities = services.GetRequiredService<IIdentityStore>();
        var tenant = await identities.FindTenantByNameAsync("pack-tenant", default);
        Assert.IsNotNull(tenant);
        var workspace = await identities.FindWorkspaceByNameAsync(tenant.Id, workspaceName, default);
        Assert.IsNotNull(workspace);
        return ResourceScopeRef.Workspace(workspace.Id);
    }

    private static string StartupSchema(string displayName) => $$"""
        apiVersion: agentstration.io/v1
        kind: Schema
        metadata: {name: startup-fixture}
        definition:
          displayName: {{displayName}}
          format: json-schema
          content: {type: object}
        """;

    private static async Task WriteStartupPackAsync(string path)
    {
        await using var file = File.Create(path);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
        await using (var manifest = new StreamWriter(archive.CreateEntry("pack.yaml").Open()))
            await manifest.WriteAsync("""
                apiVersion: agentstration.io/v1
                kind: Pack
                metadata: {publisher: fixture, name: startup-fixture, version: 1.0.0}
                definition:
                  resources: [schema.yaml]
                """);
        await using var schema = new StreamWriter(archive.CreateEntry("schema.yaml").Open());
        await schema.WriteAsync(StartupSchema("Pack fixture"));
    }
}
