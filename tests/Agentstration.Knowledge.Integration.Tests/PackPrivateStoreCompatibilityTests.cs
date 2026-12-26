using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Api.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Agents;
using Agentstration.Infrastructure.Packs;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class PackPrivateStoreCompatibilityTests : ModelManagementApiTestBase
{
    [TestMethod]
    [DataRow("no-operation", true)]
    [DataRow("unlisted", false)]
    [DataRow("complete-reader", true)]
    [DataRow("missing-blob", false)]
    [DataRow("lifecycle", false)]
    public async Task PrivateStoreOperationsMustBeCallableBeforePackPublication(string scenario, bool compatible)
    {
        var ensure = new StoreOperationRequirement("store.ensure", "asc.store/1", "1.0.0");
        var read = new StoreOperationRequirement("read_text", "asc.content/1", "1.0.0");
        var list = new StoreOperationRequirement("list", "asc.content/1", "1.0.0");
        var blob = new StoreOperationRequirement("read_blob", "asc.content/1", "1.0.0");
        StoreOperationRequirement[] requested = scenario switch
        {
            "no-operation" => [],
            "unlisted" => [list],
            "lifecycle" => [ensure],
            _ => [read]
        };
        StoreOperationRequirement[] supported = scenario switch
        {
            "no-operation" or "unlisted" => [ensure],
            "missing-blob" => [ensure, list, read],
            _ => [ensure, list, read, blob]
        };
        await using var host = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IModelProfileReferenceValidator, DeferredModelProfileReferenceValidator>()));
        using var client = host.CreateClient();
        var storage = await ConfigureStorageAsync(client, "profiles");
        using var system = host.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var profileHandler = host.Services.GetServices<IBootstrapResourceHandler>().Single(handler => handler.Kind == StoreProfileKinds.Definition);
        var context = new BootstrapResourceOperationContext("knowledge", ".", BootstrapProfileScope.Instance);
        var packs = host.Services.GetRequiredService<PackManagementService>();
        var profiles = host.Services.GetRequiredService<StoreProfileManagementService>();
        var agents = host.Services.GetRequiredService<AgentManagementService>();
        var manifest = JsonSerializer.SerializeToElement(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = AgentResourceKinds.Agent,
            metadata = new { name = "helper" },
            definition = new AgentProperties
            {
                DisplayName = "Helper",
                Instructions = "Read notes",
                ModelProfile = new("test", ResourceScopeRef.Instance, ResourceNamespace.Default),
                RuntimeProfile = new("maf-builtin", ResourceScopeRef.Instance, ResourceNamespace.Default)
            },
            knowledgeRequirements = new[] { new { key = "optional", required = false } },
            privateStoreRequirements = new[] { new
            {
                key = "notes", profile = new { binding = "memory" }, version = "1.0.0",
                policy = new StoreBindingPolicy(StoreVisibility.Private, StoreLifetime.Durable, InitiatorIsolationMode.None),
                operations = requested
            } }
        }, JsonSerializerOptions.Web);
        var agent = new PackResourceDocument("agents/helper.json", ResourceApiVersions.CoreV1, AgentResourceKinds.Agent, "helper", manifest);
        const string name = "local-a";
        {
            var profile = Document(StoreProfileKinds.Definition, name, new
            {
                displayName = name,
                storage = new { name = storage.Storage.Name },
                storeType = "local-content",
                storeTypeVersion = "1.0.0",
                operations = supported,
                options = new { },
                publish = "1.0.0"
            });
            await profileHandler.ApplyAsync(profile, context, default);
            var selected = await profiles.GetVersionAsync(ResourceScopeRef.Instance, ResourceNamespace.Default, name, "1.0.0", default);
            var declaration = JsonSerializer.SerializeToElement(new
            {
                apiVersion = ResourceApiVersions.CoreV1,
                kind = KnowledgeKinds.Knowledge,
                metadata = new { name = "project-notes" },
                definition = new KnowledgeDefinition("Project notes", [new("reference", "Reference material", true, new([]))]),
                publication = "1.0.0"
            }, JsonSerializerOptions.Web);
            var knowledge = new PackResourceDocument("knowledge/project-notes.json", ResourceApiVersions.CoreV1, KnowledgeKinds.Knowledge, "project-notes", declaration);
            var archive = new PackArchive(new PackManifest
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = PackKinds.Pack,
                Metadata = new() { Publisher = "tests", Name = name, Version = "1.0.0" },
                Definition = new()
                {
                    TargetScope = ResourceScopeKind.Instance,
                    Resources = [knowledge.Path, agent.Path],
                    Bindings = [new() { Name = "memory", TargetKind = PackBindingTargetKind.StoreProfile }]
                }
            }, [knowledge, agent], "fixture");
            Assert.IsTrue((await packs.PreviewAsync(archive, default)).RequiresConfiguration);
            var choices = new PackBindingSelection[] { new("memory", new(name, ResourceScopeRef.Instance)) };
            CollectionAssert.AreEquivalent(supported, selected.Value.Snapshot.Implementation.Operations.ToArray());
            if (!compatible)
            {
                var preview = await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.PreviewAsync(archive, choices, default));
                Assert.AreEqual("pack_agent_information_binding_invalid", preview.Code);
                var install = await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.InstallAsync(archive, choices, default));
                Assert.AreEqual(preview.Code, install.Code);
                var identity = new PackIdentity("tests", name);
                Assert.IsNull(await packs.GetAsync(identity, default));
                var publications = await host.Services.GetRequiredService<IResourceStore>().ListExactAsync<KnowledgeVersionResource>(
                    ResourceScopeRef.Instance, KnowledgeKinds.Version, 0, 100, default);
                Assert.IsFalse(publications.Any(row => row.Value.Namespace == identity.Namespace));
                return;
            }
            var installed = await packs.InstallAsync(archive, choices, default);
            var saved = await agents.GetAgentAsync(installed.Value.Definition.Namespace, agent.Name, default);
            Assert.AreEqual(selected.Value.Uid, saved!.Value.Definition.PrivateStores.Single().Target.Profile!.Uid);
            CollectionAssert.AreEqual(requested, saved.Value.Definition.PrivateStores.Single().Operations.ToArray());
            Assert.IsNull(saved.Value.Definition.Knowledge.Single().Binding);
        }
    }

    private static BootstrapResourceDocument Document<T>(string kind, string name, T definition) =>
        new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = kind,
            Metadata = new() { Name = name },
            Definition = JsonSerializer.SerializeToElement(definition, JsonSerializerOptions.Web)
        };

    private static async Task<StorageRevisionReference> ConfigureStorageAsync(HttpClient client, string name)
    {
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        var all = (await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types"))!;
        var type = all.Value.Single(item => item.Name == StoragePlatformResourceProvisioner.LocalTypeName);
        var version = type.Definition.Versions.Single(item => item.Version == "1.0.0");
        var settings = new StorageProperties
        {
            DisplayName = name,
            Configuration = JsonSerializer.SerializeToElement(new { }),
            Envelope = JsonSerializer.SerializeToElement(new { write = true }),
            Type = new()
            {
                Type = new(type.Name, type.ScopeRef, type.Namespace),
                TypeUid = type.Uid,
                Version = version.Version,
                SchemaDigest = version.SchemaDigest,
                ContractDigest = StorageDigests.Version(version)
            }
        };
        using var response = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest(name, settings, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var storage = (await response.Content.ReadFromJsonAsync<StorageResource>())!;
        return new(new(ResourceScopeRef.Instance, storage.Namespace, storage.Kind, storage.Name), storage.Uid, storage.Generation,
            StorageDigests.Binding(storage.Definition));
    }

}
