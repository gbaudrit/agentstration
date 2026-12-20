using System.IO.Compression;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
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
        WebApplicationFactory<Program> CreateFactory() => PersistentStartupFactory(directory.Path, "bootstrap-probe",
            builder => builder.ConfigureServices(services => services.AddSingleton<IBootstrapResourceHandler>(probe)));

        await using (var first = CreateFactory())
        {
            using var client = first.CreateClient();
            var snapshot = first.Services.GetRequiredService<BootstrapStartupState>().Read();
            Assert.AreEqual(!fail, snapshot.Ready);
            Assert.AreEqual(fail ? 1 : 0, snapshot.Failed);
            Assert.AreEqual(fail ? 0 : 1, snapshot.Conflicts);
        }

        probe.ApplyOverride = null;
        await using (var retry = CreateFactory())
        {
            using var client = retry.CreateClient();
            var snapshot = retry.Services.GetRequiredService<BootstrapStartupState>().Read();
            Assert.IsTrue(snapshot.Ready);
            Assert.AreEqual(1, snapshot.Created);
        }
        await using (var unchanged = CreateFactory())
        {
            using var client = unchanged.CreateClient();
            var startup = unchanged.Services.GetRequiredService<BootstrapStartupState>();
            var snapshot = startup.Read();
            Assert.IsTrue(snapshot.Ready);
            Assert.IsFalse(snapshot.AdministrationReady);
            Assert.AreEqual(0, startup.ReadResources(new(snapshot.AttemptId))!.Total);
            Assert.HasCount(2, probe.Attempts);
        }
    }

    [TestMethod]
    [Timeout(180_000)]
    public async Task LargePackBootstrapIsRememberedPerWorkspaceAndRerunsWhenTheArchiveChanges()
    {
        using var directory = new TemporaryDirectory();
        var topology = Directory.CreateDirectory(Path.Combine(directory.Path, "topology")).FullName;
        await File.WriteAllTextAsync(Path.Combine(topology, "profile.yaml"), Profile("topology", "instance"));
        await File.WriteAllTextAsync(Path.Combine(topology, "10-topology.yaml"), string.Join("\n---\n",
            PlatformAdministrator(), Tenant("pack-tenant", "Pack Tenant"),
            Workspace("first", "First", "pack-tenant"), Workspace("second", "Second", "pack-tenant")));
        var profile = Directory.CreateDirectory(Path.Combine(directory.Path, "workspace-pack")).FullName;
        var descriptor = Path.Combine(profile, "profile.yaml");
        await File.WriteAllTextAsync(descriptor, Profile("workspace-pack", "workspace") + "\n  version: 1.0.0");
        await File.WriteAllTextAsync(Path.Combine(profile, "10-pack.yaml"), """
            apiVersion: agentstration.io/v1
            kind: PackInstallation
            metadata: {name: startup-fixture}
            definition:
              source: {path: pack.zip}
            """);
        var archivePath = Path.Combine(profile, "pack.zip");
        await WriteStartupPackAsync(archivePath, 0);
        WebApplicationFactory<Program> CreateFactory(bool addSecondWorkspace = false) =>
            PersistentStartupFactory(directory.Path, "topology", builder =>
            {
                builder.UseSetting("Agentstration:Bootstrap:InitialApplications:0:Profiles:0", "workspace-pack");
                builder.UseSetting("Agentstration:Bootstrap:InitialApplications:0:TargetLevel", "/tenants/pack-tenant/workspaces/first");
                if (addSecondWorkspace)
                {
                    builder.UseSetting("Agentstration:Bootstrap:InitialApplications:1:Profiles:0", "workspace-pack");
                    builder.UseSetting("Agentstration:Bootstrap:InitialApplications:1:TargetLevel", "/tenants/pack-tenant/workspaces/second");
                }
            });

        await using (var first = CreateFactory())
        {
            using var client = first.CreateClient();
            var snapshot = first.Services.GetRequiredService<BootstrapStartupState>().Read();
            Assert.IsTrue(snapshot.Ready, snapshot.Failure?.Code);
            Assert.AreEqual(1, snapshot.Created);
            await AssertPackApplicationAsync(first, "first", "1.0.0", BootstrapResourceDisposition.Create);
        }
        await using (var restart = CreateFactory(addSecondWorkspace: true))
        {
            using var client = restart.CreateClient();
            var startup = restart.Services.GetRequiredService<BootstrapStartupState>();
            var snapshot = startup.Read();
            Assert.IsTrue(snapshot.Ready, snapshot.Failure?.Code);
            var resource = startup.ReadResources(new(snapshot.AttemptId))!.Items.Single();
            Assert.AreEqual("/tenants/pack-tenant/workspaces/second", resource.TargetLevel);
            Assert.AreEqual("created", resource.State);
            await AssertPackApplicationAsync(restart, "second", "1.0.0", BootstrapResourceDisposition.Create);
        }
        await using (var unchanged = CreateFactory(addSecondWorkspace: true))
        {
            using var client = unchanged.CreateClient();
            var startup = unchanged.Services.GetRequiredService<BootstrapStartupState>();
            var snapshot = startup.Read();
            Assert.IsTrue(snapshot.Ready);
            Assert.AreEqual(0, startup.ReadResources(new(snapshot.AttemptId))!.Total);
            await AssertPackApplicationAsync(unchanged, "first", "1.0.0", BootstrapResourceDisposition.Create);
            await AssertPackApplicationAsync(unchanged, "second", "1.0.0", BootstrapResourceDisposition.Create);

            await WriteStartupPackAsync(archivePath, 1);
            await using var scope = unchanged.Services.CreateAsyncScope();
            var coordinator = scope.ServiceProvider.GetRequiredService<BootstrapStartupCoordinator>();
            var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(
                () => coordinator.ExecuteAsync(_ => Task.CompletedTask, default));
            StringAssert.Contains(failure.Message, "version '1.0.0' already has different content");
        }
        await File.WriteAllTextAsync(descriptor, Profile("workspace-pack", "workspace") + "\n  version: 1.0.1");
        await using (var changed = CreateFactory(addSecondWorkspace: true))
        {
            using var client = changed.CreateClient();
            var startup = changed.Services.GetRequiredService<BootstrapStartupState>();
            var snapshot = startup.Read();
            Assert.IsTrue(snapshot.Ready);
            Assert.AreEqual(2, snapshot.Skipped);
            Assert.AreEqual(2, startup.ReadResources(new(snapshot.AttemptId))!.Total);
            await AssertPackApplicationAsync(changed, "first", "1.0.1", BootstrapResourceDisposition.Skip);
            await AssertPackApplicationAsync(changed, "second", "1.0.1", BootstrapResourceDisposition.Skip);
        }
    }

    private static WebApplicationFactory<Program> PersistentStartupFactory(string root, string profile,
        Action<IWebHostBuilder> configure) =>
        new BootstrapApiOnlyWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Data:Directory", Path.Combine(root, "data"));
            builder.UseSetting("Agentstration:Authentication:Mode", "Local");
            builder.UseSetting("Agentstration:Bootstrap:Secrets:AdminPassword", InitialPassword);
            builder.UseSetting("Agentstration:Bootstrap:Path", root);
            builder.UseSetting("Agentstration:Bootstrap:InitialProfiles:0", profile);
            builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "true");
            configure(builder);
        });

    private static async Task AssertPackApplicationAsync(WebApplicationFactory<Program> factory, string workspaceName,
        string version, BootstrapResourceDisposition disposition)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        using var system = scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var identities = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
        var tenant = await identities.FindTenantByNameAsync("pack-tenant", default);
        var workspace = await identities.FindWorkspaceByNameAsync(tenant!.Id, workspaceName, default);
        var store = scope.ServiceProvider.GetRequiredService<IResourceStore>();
        var target = ResourceScopeRef.Workspace(workspace!.Id);
        var pack = (await store.ListExactAsync<InstalledPackResource>(target, PackKinds.InstalledPack, 0, 10, default)).Single();
        Assert.AreEqual(InstalledPackState.Installed, pack.Value.Definition.State);

        var history = scope.ServiceProvider.GetRequiredService<IBootstrapVersionHistory>();
        var profile = (await history.ListProfilesAsync(default)).Single(item => item.Name == "workspace-pack");
        var application = (await history.ListHistoryAsync(target, profile.Id, version, default)).Single();
        Assert.AreEqual(BootstrapApplicationSource.Startup, application.Source);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, application.Status);
        var kind = disposition == BootstrapResourceDisposition.Create ? PackKinds.InstalledPack : PackBootstrapKinds.PackInstallation;
        Assert.AreEqual(disposition, application.Resources.Single(item => item.Kind == kind).Disposition);
    }

    private static async Task WriteStartupPackAsync(string path, byte revision)
    {
        await using var file = File.Create(path);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
        await using (var manifest = new StreamWriter(archive.CreateEntry("pack.yaml").Open()))
            await manifest.WriteAsync("""
                apiVersion: agentstration.io/v1
                kind: Pack
                metadata: {publisher: fixture, name: startup-fixture, version: 1.0.0}
                definition:
                  resources: [parameter.yaml]
                """);
        await using (var parameter = new StreamWriter(archive.CreateEntry("parameter.yaml").Open()))
            await parameter.WriteAsync("""
                apiVersion: agentstration.io/v1
                kind: Parameter
                metadata: {name: startup-fixture}
                definition: {displayName: Startup fixture, valueType: string, value: fixture}
                """);

        var padding = new byte[64 * 1024];
        padding[0] = revision;
        for (var entry = 0; entry < 2; entry++)
        {
            await using var asset = archive.CreateEntry($"asset-{entry}.bin", CompressionLevel.NoCompression).Open();
            for (var block = 0; block < 60; block++)
                await asset.WriteAsync(padding);
        }
    }
}
