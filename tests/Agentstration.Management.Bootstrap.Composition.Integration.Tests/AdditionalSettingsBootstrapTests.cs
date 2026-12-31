using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    [DataRow(true, true, true, "core,shared,one,two")]
    [DataRow(true, true, false, "core,shared,one")]
    [DataRow(true, false, true, "core")]
    [DataRow(false, true, true, "")]
    public async Task AdditionalBootstrapRetainsIndependentReferencesArraysActivationAndOrder(
        bool coreEnabled, bool additionalEnabled, bool secondEnabled, string expected)
    {
        using var directory = new TemporaryDirectory();
        var core = await ProbeProfileAsync(directory.Path, "core");
        var shared = await ProbeProfileAsync(directory.Path, "shared");
        var first = await ProbeProfileAsync(Path.Combine(directory.Path, "first-root"), "one");
        var second = await ProbeProfileAsync(Path.Combine(directory.Path, "second-root"), "two");
        var guids = new[] { Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D") };
        var files = new[] { Path.Combine(directory.Path, guids[0] + ".appsettings.json"), Path.Combine(directory.Path, guids[1] + ".appsettings.json") };
        await File.WriteAllTextAsync(files[0], JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [guids[0]] = new
            {
                Bootstrap = new
                {
                    InitialBootstrapEnabled = true,
                    ProfileReferences = new[] { new { Path = shared }, new { Path = first } }
                }
            }
        }));
        await File.WriteAllTextAsync(files[1], JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [guids[1]] = new
            {
                Bootstrap = new
                {
                    InitialBootstrapEnabled = secondEnabled,
                    Path = Path.GetDirectoryName(second),
                    InitialProfiles = new[] { "two" }
                }
            },
            [Guid.NewGuid().ToString("D")] = new
            {
                Bootstrap = new
                {
                    InitialBootstrapEnabled = true,
                    ProfileReferences = new[] { new { Path = "unselected-missing-directory" } }
                }
            }
        }));
        var probe = new StartupProbeHandler();
        await using var factory = new BootstrapApiOnlyWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Authentication:Mode", "Development");
            builder.UseSetting("Agentstration:Extensions:DiscoverOnStartup", "false");
            builder.UseSetting("Agentstration:Bootstrap:Path", directory.Path);
            builder.UseSetting("Agentstration:Bootstrap:InitialProfiles:0", Path.GetFileName(core));
            builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", coreEnabled.ToString());
            builder.UseSetting("Agentstration:Bootstrap:EnableAdditionalSettingsBootstrap", additionalEnabled.ToString());
            builder.UseSetting("Agentstration:AdditionalSettings:0", files[0]);
            builder.UseSetting("Agentstration:AdditionalSettings:1", files[1]);
            builder.ConfigureServices(services => services.AddSingleton<IBootstrapResourceHandler>(probe));
        });
        using var client = factory.CreateClient();
        Assert.IsTrue(factory.Services.GetRequiredService<BootstrapStartupState>().IsReady);
        Assert.AreEqual(expected, string.Join(',', probe.Applied));
        // The same compositions require no further resource handler calls.
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BootstrapStartupCoordinator>().ExecuteAsync(_ => Task.CompletedTask, default);
        Assert.AreEqual(expected, string.Join(',', probe.Applied));
        Assert.AreEqual(expected, string.Join(',', probe.Attempts));
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task ShippedGuidExampleCreatesTopologyAndAPublishedDeterministicEntry()
    {
        using var directory = new TemporaryDirectory();
        var repository = FindRepositoryRoot();
        const string guid = "2e65e8a4-0f73-49b6-ae24-636a65d7e793";
        var selected = "deploy/profiles/previews/" + guid;
        foreach (var pair in new[] { (Source: "deploy/bootstrap/profiles/development", Target: "bootstrap/profiles/development"),
                                    (Source: selected, Target: selected),
                                    (Source: selected + "/bootstrap/echo", Target: "bootstrap/profiles/echo") })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(repository, pair.Source), "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(directory.Path, pair.Target, Path.GetRelativePath(Path.Combine(repository, pair.Source), file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        File.Copy(Path.Combine(repository, "src/Agentstration.Web/appsettings.json"), Path.Combine(directory.Path, "appsettings.json"));
        await using var factory = new BootstrapApiOnlyWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseContentRoot(directory.Path);
            builder.UseSetting("Agentstration:Authentication:Mode", "Local");
            builder.UseSetting("Agentstration:Bootstrap:Secrets:AdminPassword", InitialPassword);
            builder.UseSetting("Agentstration:Bootstrap:Path", Path.Combine(directory.Path, "bootstrap/profiles"));
            builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "true");
            builder.UseSetting("Agentstration:Bootstrap:EnableAdditionalSettingsBootstrap", "true");
            builder.UseSetting("Agentstration:AdditionalSettings:0", Path.Combine(directory.Path, selected, guid + ".appsettings.json"));
        });
        using var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/local/login", new { userName = "admin", password = InitialPassword });
        login.EnsureSuccessStatusCode();
        using var entry = await client.GetAsync("/api/entries/bootstrap-echo");
        entry.EnsureSuccessStatusCode();
        using var versions = await client.GetAsync("/api/flows/bootstrap-echo/versions");
        versions.EnsureSuccessStatusCode();
        StringAssert.Contains(await versions.Content.ReadAsStringAsync(), "1.0.0");
        var startup = factory.Services.GetRequiredService<BootstrapStartupState>();
        Assert.IsTrue(startup.IsReady);
        var startupEcho = startup.ReadResources(new(startup.Read().AttemptId, StepId: "resources", Search: "bootstrap-echo"))!
            .Items.Where(resource => resource.Profile == "echo").ToArray();
        CollectionAssert.AreEqual(new[] { FlowResourceKinds.Flow, EntryResourceKinds.Entry }, startupEcho.Select(resource => resource.Kind).ToArray());
        Assert.IsTrue(startupEcho.All(resource => resource.State == "created"));
        var appliedAt = startupEcho.Select(resource => resource.Operations.Single(operation => operation.Code == "resource_apply")).ToArray();
        Assert.IsTrue(appliedAt[0].ObservedAt <= appliedAt[1].ObservedAt);

        await AssertManualEchoAsync(factory.Services, client);
    }

    private static async Task AssertManualEchoAsync(IServiceProvider services, HttpClient client)
    {
        const string echo = "bootstrap-echo";
        await using var scope = services.CreateAsyncScope();
        var identities = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
        var requestScopes = scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>();
        var flows = scope.ServiceProvider.GetRequiredService<FlowService>();
        var entries = scope.ServiceProvider.GetRequiredService<IWorkplaceRepository>();
        var tenant = await identities.FindTenantByNameAsync("dev", default);
        Assert.IsNotNull(tenant);
        var workspace = new Workspace(Guid.NewGuid(), tenant.Id, "manual-echo", "Manual Echo", WorkspaceStatus.Initializing, DateTimeOffset.UtcNow);
        using (requestScopes.PushSystem())
        {
            await identities.AddWorkspaceAsync(workspace, default);
            await scope.ServiceProvider.GetRequiredService<IWorkspaceProvisioner>().ProvisionAsync(workspace, default);
        }

        var catalogue = await client.GetFromJsonAsync<BootstrapManagementView>("/api/bootstrap/profiles");
        var revision = catalogue!.Catalog.Profiles.Single(item => item.Name == "echo");
        var profile = new BootstrapProfilePreviewRequest([], new(tenant.Id, workspace.Id))
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace,
                [new(revision.Version, revision.Digest, revision.Name)], []),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 512)
        };
        using var review = await client.PostAsJsonAsync("/api/bootstrap/profiles/preview", profile);
        review.EnsureSuccessStatusCode();
        var preview = await review.Content.ReadFromJsonAsync<BootstrapCompositionPreview>();
        Assert.IsNotNull(preview);
        Assert.IsTrue(preview.CanApply);
        Assert.AreEqual(preview.Digest, preview.DeclarativePlan?.Fingerprint);
        Assert.AreEqual(revision.Digest, preview.DeclarativePlan?.Profiles.Single().ContentDigest);
        Assert.IsNull(preview.ActiveVariant);
        Assert.IsNull(preview.Profiles.Single().Infrastructure);
        Assert.IsEmpty(preview.Inputs);
        CollectionAssert.AreEqual(new[] { FlowResourceKinds.Flow, EntryResourceKinds.Entry }, preview.Resources.Select(resource => resource.Kind).ToArray());

        var owner = ResourceScopeRef.Workspace(workspace.Id);
        var entryId = new EntryId(echo);
        var flowId = new FlowId(echo);
        using (requestScopes.PushSystem())
        {
            Assert.IsEmpty(await flows.ListVersionsExactAsync(owner, flowId, default));
            Assert.IsNull(await entries.GetEntryAsync(new(workspace.Id), entryId, default));
        }

        var approved = new ApplyBootstrapProfilesRequest(profile.Profiles, preview.Digest, profile.Target, RequestId: Guid.NewGuid())
        {
            Composition = profile.Composition,
            DeclarativePlanOptions = profile.DeclarativePlanOptions
        };
        using var accepted = await client.PostAsJsonAsync("/api/bootstrap/applications", approved);
        Assert.AreEqual(HttpStatusCode.Accepted, accepted.StatusCode);
        var started = await accepted.Content.ReadFromJsonAsync<BootstrapApplicationResource>();
        Assert.IsNotNull(started);
        Assert.AreEqual(preview.Digest, started.Definition.DeclarativeExecution?.ApprovedPlan.Fingerprint);
        var completed = await BootstrapApplicationTestFixture.WaitForApplicationAsync(client, started.Metadata.Name);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, completed.Definition.Status, completed.Definition.Error);
        CollectionAssert.AreEqual(new[] { FlowResourceKinds.Flow, EntryResourceKinds.Entry }, completed.Definition.Resources.Select(resource => resource.Kind).ToArray());
        Assert.IsTrue(completed.Definition.Resources.All(resource => resource.Disposition == BootstrapResourceDisposition.Create));

        using var replay = await client.PostAsJsonAsync("/api/bootstrap/applications", approved);
        Assert.AreEqual(HttpStatusCode.Accepted, replay.StatusCode);
        var repeated = await replay.Content.ReadFromJsonAsync<BootstrapApplicationResource>();
        Assert.AreEqual(completed.Uid, repeated?.Uid);
        Assert.AreEqual(completed.Definition.CompletedAt, repeated?.Definition.CompletedAt);

        using (requestScopes.PushSystem())
        {
            var version = (await flows.ListVersionsExactAsync(owner, flowId, default)).Single().Value;
            Assert.AreEqual("1.0.0", version.Version);
            var published = await entries.GetEntryAsync(new(workspace.Id), entryId, default);
            Assert.IsNotNull(published);
            Assert.AreEqual(echo, published.ResolvedTarget.FlowResourceId);
            Assert.AreEqual(version.Version, published.ResolvedTarget.Version);
            Assert.AreEqual(owner, published.ResolvedTarget.ScopeRef);
        }
    }
}
