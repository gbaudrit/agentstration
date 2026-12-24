using System.Net;
using System.Net.Http.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using static Agentstration.Management.Tests.BootstrapApplicationTestFixture;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task WorkspaceOwnershipAloneDoesNotGrantAccessToBootstrapHistory()
    {
        await using var host = LoadTestFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "false"));
        var context = await host.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        using var client = host.CreateClient();
        var scope = Uri.EscapeDataString(ResourceScopeRef.Workspace(context.WorkspaceId).Value);
        foreach (var route in new[]
        {
            "/api/bootstrap/applied-profiles",
            "/api/bootstrap/applied-profiles/example/versions",
            $"/api/bootstrap/applied-profiles/example/versions/1.0.0/applications?scope={scope}",
            $"/api/bootstrap/scoped-applications/{Guid.NewGuid():D}?scope={scope}"
        })
        {
            using var response = await client.GetAsync(route);
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, route);
        }
    }

    [TestMethod]
    [DataRow(BootstrapApplicationSource.Manual, false)]
    [DataRow(BootstrapApplicationSource.Manual, true)]
    [DataRow(BootstrapApplicationSource.Startup, false)]
    [DataRow(BootstrapApplicationSource.Startup, true)]
    public async Task ScopedOutcomesSurviveHostRestart(BootstrapApplicationSource source, bool partial)
    {
        using var catalog = new ApplicationCatalog();
        await catalog.ProfileAsync("history", "tenant", """
            apiVersion: agentstration.io/v1
            kind: Parameter
            metadata: { name: first }
            definition: { displayName: First, valueType: integer, value: 1 }
            ---
            apiVersion: agentstration.io/v1
            kind: Parameter
            metadata: { name: second }
            definition: { displayName: Second, valueType: integer, value: 2 }
            """, version: "3.2.1");
        var observeRegistration = source == BootstrapApplicationSource.Manual && !partial;
        var gate = new LoadTestGate { ResourceName = observeRegistration ? "first" : "second", Fail = partial };
        if (!observeRegistration) gate.Release.SetResult();

        WebApplicationFactory<Program> CreateHost() => LoadTestFactory(gate, catalog.Path).WithWebHostBuilder(builder =>
        {
            // Testing otherwise assigns new plane databases to every host, invalidating the built-in Flow pins.
            builder.UseSetting("Data:Directory", Path.Combine(catalog.Path, "data"));
            builder.UseSetting("Data:FlowPath", Path.Combine(catalog.Path, "flow-plane.db"));
            builder.UseSetting("Data:WorkPlanePath", Path.Combine(catalog.Path, "work-plane.db"));
            builder.UseSetting("Data:RuntimePath", Path.Combine(catalog.Path, "runtime-plane.db"));
            builder.UseSetting("Agentstration:Extensions:DiscoverOnStartup", "false");
            builder.UseSetting("Data:ControlPlanePath", Path.Combine(catalog.Path, "control-plane.db"));
            builder.UseSetting("ConnectionStrings:Identity", $"Data Source={Path.Combine(catalog.Path, "identity.db")}");
            builder.UseSetting("Agentstration:Authentication:DataProtectionKeysPath", Path.Combine(catalog.Path, "keys"));
        });

        var status = partial ? BootstrapApplicationStatus.PartiallyApplied : BootstrapApplicationStatus.Succeeded;
        ScopedBootstrapApplication recorded;
        await using (var first = CreateHost())
        {
            var context = await first.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            await using var scope = first.Services.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var target = ResourceScopeRef.Tenant(context.TenantId);
            var history = provider.GetRequiredService<IBootstrapVersionHistory>();
            var profile = (await provider.GetRequiredService<BootstrapProfileCatalog>().LoadAsync(["history"], default)).Single().Summary;
            Guid? manualId = null;
            if (source == BootstrapApplicationSource.Manual)
            {
                using var client = first.CreateClient();
                var selection = new BootstrapProfileSelection(["history"], new(context.TenantId));
                var preview = await provider.GetRequiredService<BootstrapProfileManagementService>().PreviewAsync(selection, context.PrincipalId, default);
                using var response = await client.PostAsJsonAsync("/api/bootstrap/applications",
                    new ApplyBootstrapProfilesRequest(selection.Profiles, preview.Digest, selection.Target, RequestId: Guid.NewGuid()));
                Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
                var accepted = (await response.Content.ReadFromJsonAsync<BootstrapApplicationResource>())!;
                manualId = Guid.Parse(accepted.Metadata.Name);
                if (observeRegistration)
                {
                    try
                    {
                        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
                        var pending = (await history.ListProfilesAsync(default)).Single();
                        var versionAtStart = (await history.ListVersionsAsync(pending.Id, default)).Single();
                        Assert.AreEqual(profile.Digest, versionAtStart.Digest);
                        var running = (await HistoryAsync(client, pending.Id, "3.2.1", target)).Single();
                        Assert.AreEqual(BootstrapApplicationStatus.Running, running.Status);
                        Assert.IsEmpty(running.Resources);
                    }
                    finally { gate.Release.TrySetResult(); }
                }
                var terminal = await WaitForApplicationAsync(client, accepted.Metadata.Name);
                Assert.AreEqual(status, terminal.Definition.Status, terminal.Definition.Error);
            }
            else
            {
                var tenant = await provider.GetRequiredService<IIdentityStore>().GetTenantAsync(context.TenantId, default);
                var configuration = provider.GetRequiredService<IConfiguration>();
                configuration["Agentstration:Bootstrap:InitialBootstrapEnabled"] = "true";
                configuration["Agentstration:Bootstrap:InitialApplications:0:Profiles:0"] = "history";
                configuration["Agentstration:Bootstrap:InitialApplications:0:TargetLevel"] = $"/tenants/{tenant!.Name}";
                var startup = provider.GetRequiredService<BootstrapStartupState>();
                startup.Begin();
                Task RunAsync() => provider.GetRequiredService<BootstrapStartupCoordinator>().ExecuteAsync(_ => Task.CompletedTask, default);
                if (partial)
                    startup.Fail(await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(RunAsync));
                else
                {
                    await RunAsync();
                    startup.Complete();
                }
            }

            var registered = (await history.ListProfilesAsync(default)).Single(item => item.Name == "history");
            recorded = (await history.ListHistoryAsync(target, registered.Id, "3.2.1", default)).Single();
            Assert.AreEqual(source, recorded.Source);
            Assert.AreEqual(status, recorded.Status);
            Assert.IsNotNull(recorded.CompletedAt);
            Assert.AreEqual(target, recorded.Scope);
            Assert.AreEqual(profile.Digest, recorded.Versions.Single().Digest);
            if (manualId.HasValue) Assert.AreEqual(manualId.Value, recorded.CorrelationId);
            Assert.HasCount(2, recorded.Resources);
            Assert.AreEqual("first", recorded.Resources[0].Name);
            Assert.AreEqual(BootstrapResourceDisposition.Create, recorded.Resources[0].Disposition);
            Assert.AreEqual("second", recorded.Resources[1].Name);
            Assert.AreEqual(partial ? BootstrapResourceDisposition.Failed : BootstrapResourceDisposition.Create, recorded.Resources[1].Disposition);
            Assert.IsTrue(recorded.Resources.All(row => row.OwnerScope == target && row.ProfileId == registered.Id && row.Version == "3.2.1"));
            if (partial) Assert.IsNotNull(recorded.Resources[1].Failure);
        }

        // Reopen the same databases without the original catalog or an automatic retry.
        Directory.Move(Path.Combine(catalog.Path, "history"), Path.Combine(catalog.Path, "offline"));
        await using var restart = CreateHost();
        using var reader = restart.CreateClient();
        var version = recorded.Versions.Single();
        Assert.AreEqual("3.2.1", version.Version);
        var restored = (await HistoryAsync(reader, version.ProfileId, version.Version, recorded.Scope)).Single();
        Assert.AreEqual(recorded.Id, restored.Id);
        Assert.AreEqual(recorded.CorrelationId, restored.CorrelationId);
        Assert.AreEqual(recorded.Scope, restored.Scope);
        Assert.AreEqual(source, restored.Source);
        Assert.AreEqual(status, restored.Status);
        Assert.AreEqual(recorded.StartedAt, restored.StartedAt);
        Assert.AreEqual(recorded.CompletedAt, restored.CompletedAt);
        Assert.AreEqual(version, restored.Versions.Single());
        CollectionAssert.AreEqual(recorded.Resources.ToArray(), restored.Resources.ToArray());
        Assert.IsEmpty(await HistoryAsync(reader, version.ProfileId, version.Version, ResourceScopeRef.Instance));
        Assert.IsEmpty(await HistoryAsync(reader, version.ProfileId, "9.0.0", recorded.Scope));
    }

    [TestMethod]
    [DataRow(BootstrapProfileScope.Instance)]
    [DataRow(BootstrapProfileScope.Tenant)]
    [DataRow(BootstrapProfileScope.Workspace)]
    public async Task NestedFlowHistoryPreservesPinnedContentAndOriginalTarget(BootstrapProfileScope level)
    {
        using var catalog = new ApplicationCatalog();
        var yaml = await File.ReadAllTextAsync(Path.Combine(FindRepositoryRoot(), "deploy", "bootstrap", "profiles",
            "bootstrap-workspace-example", "10-flow.yaml"));
        await catalog.ProfileAsync("bootstrap", level.ToString(), yaml, version: "2.3.4");
        var root = Path.Combine(catalog.Path, "bootstrap");
        const string file = "flows/example/10.yaml";
        Directory.CreateDirectory(Path.Combine(root, "flows", "example"));
        File.Move(Path.Combine(root, "10.yaml"), Path.Combine(root, file));
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        await File.WriteAllTextAsync(Path.Combine(root, "assets", "ignored.yaml"), "not a resource");
        var data = Directory.CreateDirectory(Path.Combine(catalog.Path, "data", "plans"));
        var workFile = Path.Combine(data.FullName, "plan.yaml");
        await File.WriteAllTextAsync(workFile, "epic: initial");

        await using var factory = LoadTestFactory(catalogPath: catalog.Path);
        using var client = factory.CreateClient();
        var context = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        await using var services = factory.Services.CreateAsyncScope();
        var provider = services.ServiceProvider;
        var management = provider.GetRequiredService<BootstrapProfileManagementService>();
        var history = provider.GetRequiredService<IBootstrapVersionHistory>();
        var flows = provider.GetRequiredService<FlowService>();
        var (scope, target) = level switch
        {
            BootstrapProfileScope.Instance => (ResourceScopeRef.Instance, (BootstrapApplicationTarget?)null),
            BootstrapProfileScope.Tenant => (ResourceScopeRef.Tenant(context.TenantId), new BootstrapApplicationTarget(context.TenantId)),
            _ => (ResourceScopeRef.Workspace(context.WorkspaceId), new BootstrapApplicationTarget(context.TenantId, context.WorkspaceId))
        };
        var selection = new BootstrapProfileSelection(["bootstrap"], target);
        var actor = context.PrincipalId;
        var preview = await management.PreviewAsync(selection, actor, default);
        var digest = preview.Profiles.Single().Digest;
        const string location = $"bootstrap/{file} document 1";
        Assert.HasCount(1, preview.Resources);
        Assert.AreEqual(location, preview.Resources.Single().Location);
        var source = await management.GetFilesAsync(new("bootstrap", file, ExpectedDigest: digest), actor, default);
        CollectionAssert.AreEqual(new[] { file, "profile.yaml" }, source.Files.ToArray());
        Assert.AreEqual(yaml, source.Yaml);
        foreach (var other in new[] { "assets/ignored.yaml", "10.yaml", "flows/../profile.yaml", "../data/plans/plan.yaml" })
            await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => management.GetFilesAsync(new("bootstrap", other), actor, default));
        Assert.IsEmpty(await history.ListProfilesAsync(default));

        var completed = await management.ApplyAsync(selection, preview.Digest, actor, default);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, completed.Definition.Status, completed.Definition.Error);
        var profile = (await history.ListProfilesAsync(default)).Single();
        async Task<ScopedBootstrapApplication> ReadAsync() => (await HistoryAsync(client, profile.Id, "2.3.4", scope)).Single();
        var application = await ReadAsync();
        Assert.AreEqual(scope, application.Scope);
        Assert.AreEqual(digest, application.Versions.Single().Digest);
        var created = application.Resources.Single();
        Assert.AreEqual(location, created.Location);
        Assert.AreEqual(BootstrapResourceDisposition.Create, created.Disposition);
        Assert.IsTrue(created.ResourceAvailable);
        var flowId = new FlowId("bootstrap-echo");
        using var system = provider.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var stored = (await flows.GetExactAsync(scope, flowId, default))!;
        Assert.AreEqual(new ResourceBootstrapApplication(profile.Id, "bootstrap", "2.3.4", application.Id, scope, location),
            stored.Value.Governance.AppliedBy);
        var reference = new FlowReference(flowId, ScopeRef: scope);
        var published = await flows.ResolveAsync(scope, reference, ResourceNamespace.Default, default);
        Assert.AreEqual("1.0.0", published.Version);
        Assert.IsNotNull(published.DefinitionHash);
        var work = provider.GetRequiredService<IWorkItemRepository>();
        var execution = ExactExecutionScope.Create(scope, actor, target?.TenantId, target?.WorkspaceId);
        var pending = await work.CreateAsync(WorkItem.Create(WorkItemId.New(), execution, "flow-api",
            "Use the active Flow", DateTimeOffset.UtcNow, flow: reference), default);

        await File.WriteAllTextAsync(workFile, "epic: regrouped");
        Assert.AreEqual(digest, (await management.GetFilesAsync(new("bootstrap"), actor, default)).Digest);
        Assert.AreEqual(application.Id, (await ReadAsync()).Id);
        await File.AppendAllTextAsync(Path.Combine(root, file), "\n# Different content under the same version");
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            management.GetFilesAsync(new("bootstrap", file, ExpectedDigest: digest), actor, default));
        var conflict = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            management.ApplyAsync(selection, preview.Digest, actor, default));
        StringAssert.Contains(conflict.Message, "version '2.3.4' already has different content");
        Assert.AreEqual(application.Versions.Single(), (await history.ListVersionsAsync(profile.Id, default)).Single());
        var reloaded = (await work.GetExactAsync(scope, actor, pending.Value.Id, default))!;
        Assert.AreEqual(pending.ETag, reloaded.ETag);
        Assert.AreEqual(WorkItemStatus.Pending, reloaded.Value.Status);
        Assert.AreEqual(reference, reloaded.Value.Flow);
        var retained = await flows.ResolveAsync(scope, reloaded.Value.Flow!, ResourceNamespace.Default, default);
        Assert.AreEqual(published.Version, retained.Version);
        Assert.AreEqual(published.DefinitionHash, retained.DefinitionHash);
        Assert.AreEqual(stored.ETag, (await flows.GetExactAsync(scope, flowId, default))!.ETag);
        await flows.DeleteExactAsync(scope, flowId, stored.ETag, false, default);
        Assert.AreEqual(created with { ResourceAvailable = false }, (await ReadAsync()).Resources.Single());
    }
}
