extern alias hindsight;

using System.Net;
using Agentstration.Aep.Abstractions;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using HindsightSettings = hindsight::Agentstration.Extensions.Hindsight.HindsightSettings;

namespace Agentstration.Management.Tests;

public sealed partial class AepEnrollmentTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HindsightBootstrapActivatesTheOperationsRequiredByPrivateMemory(bool managedMemory)
    {
        const string extensionId = "agentstration.extensions.hindsight";
        const string profile = "hindsight-development";
        const string memoryProfile = "hindsight-memory-development";
        var profileNames = managedMemory ? new[] { profile, memoryProfile } : [profile];
        var operations = managedMemory ? new[] { "recall", "retain" } : ["recall"];
        const string registration = "hindsight-extension";
        var catalog = Directory.CreateTempSubdirectory("agentstration-hindsight-bootstrap-");
        try
        {
            var repository = new DirectoryInfo(AppContext.BaseDirectory);
            while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "Agentstration.slnx")))
                repository = repository.Parent;
            Assert.IsNotNull(repository);
            foreach (var name in profileNames.Prepend("development"))
            {
                var target = catalog.CreateSubdirectory(name);
                foreach (var file in Directory.EnumerateFiles(Path.Combine(repository.FullName, "deploy", "bootstrap", "profiles", name), "*.yaml"))
                    File.Copy(file, Path.Combine(target.FullName, Path.GetFileName(file)));
            }
            var keyPath = Path.Combine(catalog.FullName, "hindsight.key");
            await File.WriteAllTextAsync(keyPath, PhasedKey);
            var endpoint = new Uri("https://hindsight.extension.example/");
            await using var extension = new WebApplicationFactory<HindsightSettings>().WithWebHostBuilder(builder => builder
                .UseSetting("Aep:EnrollmentMode", "SharedKeyFile")
                .UseSetting("Aep:SharedKeyFile:Path", keyPath)
                .UseSetting("Hindsight:AllowedClients:0", "agentstration-development")
                .UseSetting("Hindsight:AllowedHosts:0", "hindsight-provider.example")
                .UseSetting("Hindsight:BankIdentityKey", Convert.ToBase64String(new byte[32]))
                .UseSetting("Hindsight:ReflectEnabled", "false")
                .UseSetting("Hindsight:RetainEnabled", managedMemory ? "true" : "false"));
            await using var core = EnrollmentFactory(observeStartup: true).WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Agentstration:Authentication:Mode", "Local");
                builder.UseSetting("Agentstration:Extensions:DiscoverOnStartup", "false");
                builder.UseSetting("Agentstration:Bootstrap:Secrets:AdminPassword", "Bootstrap123!Fixture");
                builder.UseSetting("AI:Provider", "Deterministic");
                builder.UseSetting("Agentstration:Bootstrap:Path", catalog.FullName);
                builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "true");
                builder.UseSetting("Agentstration:Bootstrap:InitialProfiles:0", "development");
                if (managedMemory) builder.UseSetting("Agentstration:Bootstrap:InitialProfiles:2", memoryProfile);
                builder.UseSetting("Agentstration:Bootstrap:InitialProfiles:1", profile);
                builder.UseSetting("Agentstration:Bootstrap:ExtensionDependencyTimeout", "00:00:45");
                builder.UseSetting("Agentstration:Bootstrap:Parameters:HindsightEndpoint", "https://hindsight-provider.example/");
                builder.UseSetting("Agentstration:Bootstrap:Secrets:HindsightApiToken", "hindsight-bootstrap-fixture-token");
                builder.UseSetting($"Agentstration:Extensions:{extensionId}:EnrollmentMode", "SharedKeyFile");
                builder.UseSetting($"Agentstration:Extensions:{extensionId}:RegistrationName", registration);
                builder.UseSetting($"Agentstration:Extensions:{extensionId}:SharedKeyFile:Path", keyPath);
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IAepEnrollmentResourceProvisioner>();
                    services.RemoveAll<IExtensionInspector>();
                    services.AddSingleton<IExtensionInspector>(provider => provider.GetRequiredService<AepModelProvider>());
                    foreach (var name in new[] { "agentstration-aep", "agentstration-aep-catalogue", "agentstration-aep-tools", "agentstration-aep-mcp-tools" })
                        services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => extension.Server.CreateHandler());
                });
            });
            using var client = core.CreateClient();
            await AnnouncePhasedAsync(client, new(Guid.NewGuid(), new(extensionId, "Hindsight", "0.1.0"), endpoint, null,
                AepEnrollmentMethod.SharedKeyFile));
            var services = core.Services;
            var startup = services.GetRequiredService<BootstrapStartupState>();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await startup.WaitUntilReadyAsync(deadline.Token); }
            catch (OperationCanceledException) { Assert.Fail(startup.Failure ?? "Bootstrap did not become ready."); }
            Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("/health/ready", deadline.Token)).StatusCode);

            using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var store = services.GetRequiredService<IResourceStore>();
            foreach (var operation in operations)
            {
                var tool = await store.GetExactAsync<ToolResource>(new(ResourceScopeRef.Instance, ResourceNamespace.Default,
                    ToolResourceKinds.Tool, ToolManagementService.ToolResourceName(registration, operation)), deadline.Token);
                Assert.IsNotNull(tool);
                Assert.IsTrue(tool.Value.Definition.Enabled);
                Assert.AreEqual(2L, tool.Value.Generation);
            }
            var profiles = services.GetRequiredService<StoreProfileManagementService>();
            var version = await profiles.GetVersionAsync(ResourceScopeRef.Instance, ResourceNamespace.Default,
                managedMemory ? "hindsight-memory" : "hindsight-recall", "1.0.0", deadline.Token);
            var agent = new AgentResource
            {
                ApiVersion = "agentstration.io/v1",
                Kind = AgentResourceKinds.Agent,
                Metadata = new() { Name = "hindsight-assistant" },
                Definition = new()
                {
                    DisplayName = "Hindsight assistant",
                    Instructions = "Consult memory when needed.",
                    ModelProfile = new("reasoning-default"),
                    PrivateStores = [new(Guid.NewGuid(), "memory", new(null, StoreProfileManagementService.Reference(version.Value),
                        new(StoreVisibility.Private, StoreLifetime.Durable, InitiatorIsolationMode.PerInitiatorIdentity)),
                        operations.Select(operation => new StoreOperationRequirement(operation)).ToArray())]
                }
            };
            var actor = await GetBootstrapContextAsync(core);
            var preview = await services.GetRequiredService<IAgentKnowledgeBindingValidator>()
                .PreviewAsync(agent, ResourceScopeRef.Instance, [], deadline.Token);
            CollectionAssert.AreEquivalent(operations.Select(operation => "memory_" + operation).ToArray(),
                preview.KnowledgeTools.Select(tool => tool.Name).ToArray());
            var bootstrap = services.GetRequiredService<IBootstrapProfileApiService>();
            var replay = await bootstrap.PreviewAsync(new(profileNames), actor.PrincipalId, deadline.Token);
            Assert.IsTrue(replay.CanApply, string.Join("\n", replay.Resources.Select(item => item.Message)));
            var activations = replay.Resources.Where(item => item.Kind == "StoreToolActivation").ToArray();
            Assert.HasCount(operations.Length, activations);
            Assert.IsTrue(activations.All(item => item.Disposition == BootstrapResourceDisposition.Skip));
        }
        finally { catalog.Delete(recursive: true); }
    }
}
