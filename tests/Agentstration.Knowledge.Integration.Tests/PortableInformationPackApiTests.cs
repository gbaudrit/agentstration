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
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class PortableInformationPackApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PackInstallsOnlyTheAdmittedChildPublicationInAnotherWorkspace(bool repeat)
    {
        const string parentName = "a-parent";
        const string childName = "z-child";
        var spec = new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input)], []);
        await using var source = Factory();
        using var sourceClient = source.CreateClient();
        var author = await GetBootstrapContextAsync(source);
        var sourceScope = ResourceScopeRef.Workspace(author.WorkspaceId);
        using var edit = source.Services.GetRequiredService<IRequestContextScopeFactory>().Push(author);
        var flows = source.Services.GetRequiredService<FlowService>();
        var child = await CreateAndPublishAsync(childName, ChildGraph("published"));
        var current = (await flows.GetExactAsync(sourceScope, child, default))!;
        await flows.UpdateExactAsync(sourceScope, child, new(null, "2.0.0", true, spec, Graph: ChildGraph("draft")), current.ETag, default);

        var call = new FlowCallReference(childName, FlowCallVersionStrategy.Exact, "1.0.0", ScopeRef: sourceScope);
        FlowStepDefinition invocation = repeat
            ? new RepeatFlowStepDefinition { Name = "invoke", Flow = call, Until = "${steps.invoke.output.complete == true}" }
            : new FlowCallStepDefinition { Name = "invoke", Flow = call };
        await CreateAndPublishAsync(parentName, new()
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" }, invocation,
                new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.invoke.output}") }],
            Transitions = [new("call", "input", "completed", "invoke"), new("done", "invoke", repeat ? "completed" : "success", "output")]
        });
        var composer = source.Services.GetRequiredService<PackCompositionService>();
        var selected = new PackCompositionResourceKey(FlowResourceKinds.Flow, parentName);
        var selectedChild = new PackCompositionResourceKey(FlowResourceKinds.Flow, childName);
        var preview = await composer.PreviewAsync(new([selected, selectedChild]), default);
        Assert.IsTrue(preview.CanCreate, string.Join("\n", preview.Issues.Select(issue => issue.Message)));
        var project = await composer.CreateProjectAsync(new()
        {
            Publisher = "tests",
            Name = "nested-flows",
            Version = "1.0.0",
            DisplayName = "Nested Flows",
            Resources = [selectedChild, selected]
        }, default);
        var artifact = project.Value.Definition.SourceArtifact!;
        await using var zip = await source.Services.GetRequiredService<IPackArtifactStore>().OpenReadAsync(artifact, default);
        var archive = await new ZipPackArchiveReader().ReadAsync(zip, artifact.FileName, default);
        Assert.HasCount(2, archive.Resources);
        Assert.IsFalse(archive.Resources.Any(document => document.Manifest.GetRawText().Contains(sourceScope.Value, StringComparison.Ordinal)));

        await using var destination = Factory();
        using var destinationClient = destination.CreateClient();
        var installer = await GetBootstrapContextAsync(destination);
        var destinationScope = ResourceScopeRef.Workspace(installer.WorkspaceId);
        Assert.AreNotEqual(sourceScope, destinationScope);
        using var install = destination.Services.GetRequiredService<IRequestContextScopeFactory>().Push(installer);
        var installed = await destination.Services.GetRequiredService<PackManagementService>().InstallAsync(archive, default);
        Assert.AreEqual(InstalledPackState.Installed, installed.Value.Definition.State);
        var names = installed.Value.Definition.Namespace;
        var installedFlows = destination.Services.GetRequiredService<FlowService>();
        var includedChild = await installedFlows.GetVersionExactAsync(destinationScope, new(childName, names), "1.0.0", default);
        Assert.IsNotNull(includedChild);
        var output = includedChild.Value.Graph!.Steps.OfType<OutputFlowStepDefinition>().Single();
        Assert.AreEqual("published", output.OutputMapping!.Value.GetProperty("marker").GetString());
        Assert.IsNull(await installedFlows.GetVersionExactAsync(destinationScope, new(childName, names), "2.0.0", default));
        var includedParent = await installedFlows.GetVersionExactAsync(destinationScope, new(parentName, names), "1.0.0", default);
        var step = includedParent!.Value.Graph!.Steps.Single(value => value.Name == "invoke");
        var includedCall = repeat ? ((RepeatFlowStepDefinition)step).Flow : ((FlowCallStepDefinition)step).Flow;
        Assert.AreEqual(destinationScope, includedCall.ScopeRef ?? includedParent.Value.ScopeRef);
        Assert.AreEqual("1.0.0", includedCall.Version);
        Assert.AreEqual(new FlowId(childName, names), includedCall.Resolve(names));

        async Task<FlowId> CreateAndPublishAsync(string name, FlowGraphDefinition graph)
        {
            var created = await flows.CreateExactAsync(sourceScope, new(name, null, "1.0.0", true, spec, Graph: graph), default, default);
            _ = await flows.PublishVersionExactAsync(sourceScope, created.Value.Id, "1.0.0", true, default);
            return created.Value.Id;
        }

        static FlowGraphDefinition ChildGraph(string marker) => new()
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" }, new OutputFlowStepDefinition
            { Name = "output", OutputMapping = JsonSerializer.SerializeToElement(new { marker, complete = true }) }],
            Transitions = [new("complete", "input", "completed", "output")]
        };
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SamePackPublishesExactContractsAgainstDifferentLocalStorages(bool withModel)
    {
        PackArchive archive;
        StorageRevisionReference storageA;
        (StoreProfileVersionResource Store, KnowledgeVersionResource Knowledge) firstPublications;
        await using (var first = Factory())
        {
            using var client = first.CreateClient();
            storageA = await ConfigureStorageAsync(client, "documentation-a");
            var profile = await SelectTypeAsync(client, storageA);
            archive = Archive(profile.Type, withModel);
            firstPublications = await InstallAsync(first.Services, archive, storageA);
            using var system = first.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var packs = first.Services.GetRequiredService<PackManagementService>();
            var identity = new PackIdentity(archive.Manifest.Metadata.Publisher, archive.Manifest.Metadata.Name);
            await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.UninstallAsync(identity, default));
            var installed = await packs.GetAsync(identity, default);
            Assert.AreEqual(InstalledPackState.Installed, installed!.Value.Definition.State);
            Assert.HasCount(2, installed.Value.Definition.ManagedResources);
            var other = (await ConfigureStorageAsync(client, "other-backend")).Storage;
            PackBindingSelection[] redirect = [new("documentation-storage", new(other.Name, other.ScopeRef, other.Namespace))];
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => packs.PreviewAsync(archive, redirect, default));
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => packs.InstallAsync(archive, true, redirect, default));
            Assert.AreEqual(installed.ETag, (await packs.GetAsync(identity, default))!.ETag);
            var catalog = first.Services.GetRequiredService<IPackWorkspaceResourceCatalog>();
            var bindings = new Dictionary<PackCompositionResourceKey, string>
            {
                [new(storageA.Storage.Kind, storageA.Storage.Name, storageA.Storage.Namespace)
                { BindingScope = storageA.Storage.ScopeRef }] = "documentation-storage"
            };
            var exported = new List<PackResourceDocument>();
            foreach (var document in archive.Resources)
            {
                var content = await catalog.ExportAsync(new(document.Kind, document.Name, identity.Namespace), bindings, default);
                Assert.AreEqual("1.0.0", content.GetProperty("publication").GetString());
                exported.Add(document with { Manifest = content });
            }
            archive = archive with { Resources = exported };
        }

        await using var second = Factory();
        using var secondClient = second.CreateClient();
        var storageB = await ConfigureStorageAsync(secondClient, "documentation-b");
        var secondPublications = await InstallAsync(second.Services, archive, storageB);

        Assert.AreEqual(storageA.StorageUid, firstPublications.Store.Snapshot.Storage.StorageUid);
        Assert.AreEqual(storageB.StorageUid, secondPublications.Store.Snapshot.Storage.StorageUid);
        Assert.AreEqual(withModel, firstPublications.Store.Snapshot.ExpectedModel is not null);
        Assert.AreEqual(firstPublications.Store.Snapshot.ExpectedModel?.DefinitionHash, secondPublications.Store.Snapshot.ExpectedModel?.DefinitionHash);
        Assert.IsNull(secondPublications.Store.Snapshot.ExpectedModel?.Source);
        Assert.AreNotEqual(firstPublications.Store.Uid, secondPublications.Store.Uid);
        Assert.AreNotEqual(firstPublications.Knowledge.Uid, secondPublications.Knowledge.Uid);
        Assert.AreEqual(firstPublications.Knowledge.Units.Single().Definition.Key, secondPublications.Knowledge.Units.Single().Definition.Key);
        Assert.IsFalse(archive.Resources.Any(document => document.Manifest.GetRawText().Contains(storageA.StorageUid.ToString(), StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task InterruptedInstallationRetainsPublicationsAndCompensatesDrafts()
    {
        await using var host = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IPackResourceHandler, InterruptedPackHandler>()));
        using var client = host.CreateClient();
        var storage = await ConfigureStorageAsync(client, "documentation-compensation");
        var profile = await SelectTypeAsync(client, storage);
        var original = Archive(profile.Type);
        const string draftPath = "knowledge/draft-notes.json";
        const string interruptedPath = "fixture/interrupted.json";
        var draft = JsonSerializer.SerializeToElement(new
        {
            definition = new KnowledgeDefinition("Draft notes", [new("reference", "Reference material", true, new([]))])
        }, JsonSerializerOptions.Web);
        var archive = original with
        {
            Manifest = original.Manifest with
            {
                Definition = original.Manifest.Definition with
                {
                    Resources = [.. original.Manifest.Definition.Resources, draftPath, interruptedPath]
                }
            },
            Resources = [.. original.Resources, new(draftPath, ResourceApiVersions.CoreV1, KnowledgeKinds.Knowledge, "draft-notes", draft),
                new(interruptedPath, ResourceApiVersions.CoreV1, InterruptedPackHandler.ResourceKind, "interrupted", draft)]
        };
        var identity = new PackIdentity(archive.Manifest.Metadata.Publisher, archive.Manifest.Metadata.Name);
        var address = storage.Storage;
        using var system = host.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var packs = host.Services.GetRequiredService<PackManagementService>();
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => packs.InstallAsync(archive,
            [new("documentation-storage", new(address.Name, address.ScopeRef, address.Namespace))], default));
        Assert.AreEqual(InterruptedPackHandler.Error, error.Message);
        var installed = (await packs.GetAsync(identity, default))!.Value;
        Assert.AreEqual(InstalledPackState.Degraded, installed.Definition.State);
        CollectionAssert.AreEquivalent(new[] { "documentation", "project-notes" },
            installed.Definition.ManagedResources.Select(resource => resource.Name).ToArray());

        var resources = host.Services.GetRequiredService<IResourceStore>();
        Assert.IsNull(await resources.GetExactAsync<KnowledgeResource>(
            new(ResourceScopeRef.Instance, identity.Namespace, KnowledgeKinds.Knowledge, "draft-notes"), default));
        var profiles = host.Services.GetRequiredService<StoreProfileManagementService>();
        var retained = (await profiles.GetVersionAsync(ResourceScopeRef.Instance, identity.Namespace, "documentation", "1.0.0", default)).Value;
        Assert.AreEqual(storage.StorageUid, retained.Snapshot.Storage.StorageUid);
        var knowledge = host.Services.GetRequiredService<KnowledgeDefinitionService>();
        var publication = (await knowledge.GetVersionAsync(
            new(ResourceScopeRef.Instance, identity.Namespace, KnowledgeKinds.Knowledge, "project-notes"), "1.0.0", default)).Value;
        Assert.AreEqual("reference", publication.Units.Single().Definition.Key);
    }

    [TestMethod]
    public async Task BootstrapRejectsUnavailableToolOnPlannedLocalStoreBeforeCreatingResources()
    {
        await using var host = Factory();
        using var client = host.CreateClient();
        using var system = host.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var handlers = host.Services.GetServices<IBootstrapResourceHandler>();
        var context = new BootstrapResourceOperationContext("knowledge", ".", BootstrapProfileScope.Instance);
        var plan = new BootstrapPlanningContext();
        var read = new StoreOperationRequirement("read_text", "asc.content/1", "1.0.0");
        var ensure = new StoreOperationRequirement("store.ensure", "asc.store/1", "1.0.0");
        var policy = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);
        var storage = Document(StorageResourceKinds.Storage, "planned-local",
            new { type = new { resourceRef = new { name = StoragePlatformResourceProvisioner.LocalTypeName, scopeRef = "/instance" } } });
        plan.Register(storage.Kind, storage.Metadata.Name, ResourceNamespace.Default.Value, storage);
        var settings = new
        {
            displayName = "Documentation",
            storage = new { name = storage.Metadata.Name },
            storeType = "local-content",
            storeTypeVersion = "1.0.0",
            operations = new[] { ensure, read },
            options = new { },
            publish = "1.0.0"
        };
        var profile = Document(StoreProfileKinds.Definition, "planned-documentation", settings);
        var profileHandler = handlers.Single(handler => handler.Kind == profile.Kind);
        var invalid = profile with
        {
            Definition = JsonSerializer.SerializeToElement(new
            {
                settings.displayName,
                settings.storage,
                settings.storeType,
                settings.storeTypeVersion,
                settings.operations,
                options = new { unknown = true },
                settings.publish
            }, JsonSerializerOptions.Web)
        };
        var invalidProfile = await Assert.ThrowsExactlyAsync<StoreException>(() => profileHandler.PlanAsync(invalid, context, plan, default));
        Assert.AreEqual("store_profile_options_invalid", invalidProfile.Code);
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await profileHandler.PlanAsync(profile, context, plan, default)).Disposition);
        var knowledge = Document(KnowledgeKinds.Knowledge, "planned-project", new
        {
            content = new KnowledgeDefinition("Projects", [new("docs", "Documentation", true, new([read]))]),
            publish = "1.0.0"
        });
        var definitionHandler = handlers.Single(handler => handler.Kind == knowledge.Kind);
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await definitionHandler.PlanAsync(knowledge, context, plan, default)).Disposition);
        var binding = Document(KnowledgeKinds.Binding, "planned-project", new
        {
            knowledge = new { name = knowledge.Metadata.Name },
            version = "1.0.0",
            policy,
            units = new[] { new { unit = "docs", operations = new[] { read }, storePolicy = policy,
                storeProfile = new { definition = new { name = profile.Metadata.Name }, version = "1.0.0" } } },
            toolOffers = new[] { new { unit = "docs", operation = read } }
        });
        var bindingHandler = handlers.Single(handler => handler.Kind == binding.Kind);
        var unavailable = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => bindingHandler.PlanAsync(binding, context, plan, default));
        Assert.AreEqual("bootstrap_knowledge_binding_offered_operation_unavailable", unavailable.Message);
        Assert.IsFalse(plan.Contains(binding.Kind, binding.Metadata.Name, ResourceNamespace.Default.Value));
    }

    [TestMethod]
    public async Task BootstrapRequiresTheSelectedDeletionGuaranteeBeforePublishingDependencies()
    {
        await using var host = Factory();
        using var client = host.CreateClient();
        var storage = await ConfigureStorageAsync(client, "planned-local");
        using var system = host.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var handlers = host.Services.GetServices<IBootstrapResourceHandler>();
        var context = new BootstrapResourceOperationContext("knowledge", ".", BootstrapProfileScope.Instance);
        var plan = new BootstrapPlanningContext();
        var ensure = new StoreOperationRequirement("store.ensure", "asc.store/1", "1.0.0");
        var delete = new StoreOperationRequirement("store.delete", "asc.store/1", "1.0.0");
        var policy = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);
        BootstrapResourceDocument Profile(bool retirable) => Document(StoreProfileKinds.Definition, "planned-docs", new
        {
            displayName = "Documentation",
            storage = new { name = storage.Storage.Name },
            storeType = "local-content",
            storeTypeVersion = retirable ? "1.1.0" : "1.0.0",
            operations = retirable ? new[] { ensure, delete } : new[] { ensure },
            options = new { },
            publish = "1.0.0"
        });
        var profile = Profile(false);
        var knowledge = Document(KnowledgeKinds.Knowledge, "project", new
        {
            content = new KnowledgeDefinition("Projects", [new("docs", "Documentation", true, new([]))]),
            publish = "1.0.0"
        });
        var binding = Document(KnowledgeKinds.Binding, "project", new
        {
            knowledge = new { name = knowledge.Metadata.Name },
            version = "1.0.0",
            policy,
            units = new[] { new { unit = "docs", operations = Array.Empty<StoreOperationRequirement>(),
                storePolicy = policy with { MinimumRemoval = StoreDeletionGuarantee.ActiveData },
                storeProfile = new { definition = new { name = profile.Metadata.Name }, version = "1.0.0" } } }
        });
        var profileHandler = handlers.Single(handler => handler.Kind == profile.Kind);
        var knowledgeHandler = handlers.Single(handler => handler.Kind == knowledge.Kind);
        var bindingHandler = handlers.Single(handler => handler.Kind == binding.Kind);
        await profileHandler.PlanAsync(profile, context, plan, default);
        await knowledgeHandler.PlanAsync(knowledge, context, plan, default);
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => bindingHandler.PlanAsync(binding, context, plan, default));
        Assert.AreEqual("bootstrap_knowledge_binding_profile_capability_unavailable", failure.Message);
        Assert.IsFalse(plan.Contains(binding.Kind, binding.Metadata.Name, ResourceNamespace.Default.Value));
        var resources = host.Services.GetRequiredService<IResourceStore>();
        Assert.IsNull(await resources.GetExactAsync<StoreProfileDefinitionResource>(
            new(ResourceScopeRef.Instance, ResourceNamespace.Default, profile.Kind, profile.Metadata.Name), default));
        Assert.IsNull(await resources.GetExactAsync<KnowledgeResource>(
            new(ResourceScopeRef.Instance, ResourceNamespace.Default, knowledge.Kind, knowledge.Metadata.Name), default));

        profile = Profile(true);
        await profileHandler.PlanAsync(profile, context, plan, default);
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await bindingHandler.PlanAsync(binding, context, plan, default)).Disposition);
        await profileHandler.ApplyAsync(profile, context, default);
        await knowledgeHandler.ApplyAsync(knowledge, context, default);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await bindingHandler.ApplyAsync(binding, context, default));
    }

    [TestMethod]
    public async Task AgentPackPinsTheLocalPrivateProfileSelectedForEachInstallation()
    {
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
                operations = Array.Empty<StoreOperationRequirement>()
            } }
        }, JsonSerializerOptions.Web);
        var agent = new PackResourceDocument("agents/helper.json", ResourceApiVersions.CoreV1, AgentResourceKinds.Agent, "helper", manifest);
        foreach (var name in new[] { "local-a", "local-b" })
        {
            var profile = Document(StoreProfileKinds.Definition, name, new
            {
                displayName = name,
                storage = new { name = storage.Storage.Name },
                storeType = "local-content",
                storeTypeVersion = "1.0.0",
                operations = new[] { new StoreOperationRequirement("store.ensure", "asc.store/1", "1.0.0") },
                options = new { },
                publish = "1.0.0"
            });
            await profileHandler.ApplyAsync(profile, context, default);
            var selected = await profiles.GetVersionAsync(ResourceScopeRef.Instance, ResourceNamespace.Default, name, "1.0.0", default);
            var archive = new PackArchive(new PackManifest
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = PackKinds.Pack,
                Metadata = new() { Publisher = "tests", Name = name, Version = "1.0.0" },
                Definition = new()
                {
                    TargetScope = ResourceScopeKind.Instance,
                    Resources = [agent.Path],
                    Bindings = [new() { Name = "memory", TargetKind = PackBindingTargetKind.StoreProfile }]
                }
            }, [agent], "fixture");
            Assert.IsTrue((await packs.PreviewAsync(archive, default)).RequiresConfiguration);
            var installed = await packs.InstallAsync(archive, [new("memory", new(name, ResourceScopeRef.Instance))], default);
            var saved = await agents.GetAgentAsync(installed.Value.Definition.Namespace, agent.Name, default);
            Assert.AreEqual(selected.Value.Uid, saved!.Value.Definition.PrivateStores.Single().Target.Profile!.Uid);
            Assert.IsNull(saved.Value.Definition.Knowledge.Single().Binding);
            var privateStore = saved.Value.Definition.PrivateStores.Single();
            var stores = host.Services.GetRequiredService<StoreBindingService>();
            var original = await ResolveAsync(saved.Value);
            Assert.AreEqual(ProvisioningState.Succeeded, original.Status.ProvisioningState);
            var upgraded = archive with
            {
                Manifest = archive.Manifest with
                { Metadata = archive.Manifest.Metadata with { Version = "2.0.0" } }
            };
            foreach (var candidate in new[] { archive, upgraded })
            {
                var reapplied = await packs.InstallAsync(candidate, true, [new("memory", new(name, ResourceScopeRef.Instance))], default);
                var current = (await agents.GetAgentAsync(reapplied.Value.Definition.Namespace, agent.Name, default))!.Value;
                Assert.AreEqual(saved.Value.Uid, current.Uid);
                var requirement = current.Definition.PrivateStores.Single();
                Assert.AreEqual(privateStore.BindingUid, requirement.BindingUid);
                Assert.AreEqual(privateStore.Target, requirement.Target);
                Assert.IsEmpty(requirement.Operations);
                Assert.IsNull(current.Definition.Knowledge.Single().Binding);
                Assert.IsEmpty(current.Definition.Knowledge.Single().Operations ?? []);
                Assert.AreEqual(original.Uid, (await ResolveAsync(current)).Uid);
            }

            Task<StoreResource> ResolveAsync(AgentResource resource)
            {
                var memory = resource.Definition.PrivateStores.Single();
                return stores.ResolveAsync(memory.Target, ResourceScopeRef.Instance, resource.Namespace,
                    new(new(AgentResourceKinds.Agent, resource.Uid), memory.BindingUid, [], null, null), "Notes", default);
            }
        }
    }

    private sealed class InterruptedPackHandler : IPackResourceHandler
    {
        internal const string ResourceKind = "InterruptedPackFixture";
        internal const string Error = "Interrupted after publication.";

        public string Kind => ResourceKind;
        public int InstallOrder => int.MaxValue;
        public Task ValidateAsync(PackResourceDocument resource, PackResourcePlan plan, CancellationToken ct) =>
            Task.CompletedTask;
        public Task<bool> ExistsAsync(ResourceNamespace ns, string name, CancellationToken ct) => Task.FromResult(false);
        public Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace ns,
            string version, CancellationToken ct) => throw new InvalidOperationException(Error);
        public Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack,
            string version, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetVersionTokenAsync(ResourceNamespace ns, string name, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken ct) => throw new NotSupportedException();
    }

    private static BootstrapResourceDocument Document<T>(string kind, string name, T definition) =>
        new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = kind,
            Metadata = new() { Name = name },
            Definition = JsonSerializer.SerializeToElement(definition, JsonSerializerOptions.Web)
        };

    private static async Task<(StoreProfileVersionResource Store, KnowledgeVersionResource Knowledge)> InstallAsync(
        IServiceProvider services, PackArchive archive, StorageRevisionReference storage)
    {
        var identity = new PackIdentity(archive.Manifest.Metadata.Publisher, archive.Manifest.Metadata.Name);
        using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var packs = services.GetRequiredService<PackManagementService>();
        var preview = await packs.PreviewAsync(archive, default);
        Assert.IsFalse(preview.Bindings.Single().IsResolved);
        var address = storage.Storage;
        var selections = new PackBindingSelection[] { new("documentation-storage", new(address.Name, address.ScopeRef, address.Namespace)) };
        await packs.InstallAsync(archive, selections, default);
        var profiles = services.GetRequiredService<StoreProfileManagementService>();
        var knowledge = services.GetRequiredService<KnowledgeDefinitionService>();
        var version = (await profiles.GetVersionAsync(ResourceScopeRef.Instance, identity.Namespace, "documentation", "1.0.0", default)).Value;
        var definition = new ScopedResourceAddress(ResourceScopeRef.Instance, identity.Namespace, KnowledgeKinds.Knowledge, "project-notes");
        var publication = (await knowledge.GetVersionAsync(definition, "1.0.0", default)).Value;
        return (version, publication);
    }

    private static PackArchive Archive(StoreTypeVersionReference storeType, bool withModel = false)
    {
        const string profilePath = "storeprofiles/documentation.json";
        const string knowledgePath = "knowledge/project-notes.json";
        var manifest = new PackManifest
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackKinds.Pack,
            Metadata = new() { Publisher = "tests", Name = "portable-information", Version = "1.0.0" },
            Definition = new()
            {
                TargetScope = ResourceScopeKind.Instance,
                Resources = [profilePath, knowledgePath],
                Bindings = [new() { Name = "documentation-storage", TargetKind = PackBindingTargetKind.Storage }]
            }
        };
        var definition = JsonSerializer.SerializeToElement(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = StoreProfileKinds.Definition,
            metadata = new { name = "documentation" },
            definition = new
            {
                displayName = "Documentation",
                storage = new { binding = "documentation-storage" },
                storeType,
                options = new { },
                expectedModel = withModel ? new SchemaBinding
                {
                    Inline = new()
                    {
                        Format = "csdl-json",
                        Dialect = "4.01",
                        Content = JsonSerializer.Deserialize<JsonElement>("""
                            {
                              "$Version":"4.01","$EntityContainer":"Fixture.Container",
                              "Fixture":{
                                "Entry":{"$Kind":"EntityType","$Key":["Id"],"Id":{"$Type":"Edm.Guid"}},
                                "Container":{"$Kind":"EntityContainer","Entries":{"$Collection":true,"$Type":"Fixture.Entry"}}
                              }
                            }
                            """)
                    }
                } : null,
                operations = new[] { new StoreOperationRequirement("store.ensure", "asc.store/1", "1.0.0") }
            },
            publication = "1.0.0"
        }, JsonSerializerOptions.Web);
        var knowledge = JsonSerializer.SerializeToElement(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = KnowledgeKinds.Knowledge,
            metadata = new { name = "project-notes" },
            definition = new KnowledgeDefinition("Project notes", [new("reference", "Reference material", true, new([]))]),
            publication = "1.0.0"
        }, JsonSerializerOptions.Web);
        return new(manifest,
            [new(profilePath, ResourceApiVersions.CoreV1, StoreProfileKinds.Definition, "documentation", definition),
             new(knowledgePath, ResourceApiVersions.CoreV1, KnowledgeKinds.Knowledge, "project-notes", knowledge)], "fixture");
    }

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

    private static async Task<StoreProfileTypeOption> SelectTypeAsync(HttpClient client, StorageRevisionReference storage)
    {
        using var response = await client.PostAsJsonAsync("/api/store-profiles/compatible-types?scopeRef=%2Finstance", storage);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<StoreProfileTypeOption[]>())!.Single(item => item.Type.Version == "1.0.0");
    }
}
