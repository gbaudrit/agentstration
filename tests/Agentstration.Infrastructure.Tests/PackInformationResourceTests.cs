using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Application.Work;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class PackInformationResourceTests
{
    private static readonly PackIdentity Identity = new("tests", "information");
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Instance;

    [TestMethod]
    [DataRow("""{"binding":"local","name":"override","scopeRef":"/instance"}""", PackBindingTargetKind.Storage, true)]
    [DataRow("""{"binding":"local"}""", PackBindingTargetKind.DataSource, true)]
    [DataRow("""{"binding":"local"}""", PackBindingTargetKind.Storage, false)]
    [DataRow("""{"binding":"other"}""", PackBindingTargetKind.Storage, true)]
    public async Task StoreProfileRequiresOneOperatorSelectedStorage(string selector, PackBindingTargetKind kind, bool required)
    {
        var resources = new Mock<IResourceStore>(MockBehavior.Strict);
        var packs = new PackManagementService(resources.Object, [], TimeProvider.System);
        var archive = Archive(StoreProfileKinds.Definition, "profile", new
        {
            definition = new { storage = JsonSerializer.Deserialize<JsonElement>(selector) }
        }, [new() { Name = "local", TargetKind = kind, Required = required }]);

        var error = await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.PreviewAsync(archive, default));
        Assert.AreEqual("pack_store_profile_invalid", error.Code);
        await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.InstallAsync(archive, default));
        resources.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("""{"privateStoreRequirements":[{"profile":{"name":"existing","scopeRef":"/instance"}}]}""", PackBindingTargetKind.StoreProfile, true)]
    [DataRow("""{"privateStoreRequirements":[{"profile":{"binding":"local","name":"existing","scopeRef":"/instance"}}]}""", PackBindingTargetKind.StoreProfile, true)]
    [DataRow("""{"privateStoreRequirements":[{"profile":{"binding":"local"}}]}""", PackBindingTargetKind.KnowledgeBinding, true)]
    [DataRow("""{"privateStoreRequirements":[{"profile":{"binding":"local"}}]}""", PackBindingTargetKind.StoreProfile, false)]
    [DataRow("""{"knowledgeRequirements":[{"required":false,"binding":{"name":"existing","scopeRef":"/instance"}}]}""", PackBindingTargetKind.KnowledgeBinding, false)]
    [DataRow("""{"knowledgeRequirements":[{"required":true,"binding":{"binding":"local"}}]}""", PackBindingTargetKind.StoreProfile, true)]
    [DataRow("""{"knowledgeRequirements":[{"required":true,"binding":{"binding":"local"}}]}""", PackBindingTargetKind.KnowledgeBinding, false)]
    [DataRow("""{"knowledgeRequirements":[{"binding":{"binding":"local"},"Binding":{"name":"existing","scopeRef":"/instance"}}]}""", PackBindingTargetKind.KnowledgeBinding, true)]
    public async Task AgentInformationSelectorsRequireOneDeclaredLocalChoice(string json, PackBindingTargetKind kind, bool required)
    {
        var resources = new Mock<IResourceStore>(MockBehavior.Strict);
        var packs = new PackManagementService(resources.Object, [], TimeProvider.System);
        var archive = Archive(AgentResourceKinds.Agent, "helper", JsonSerializer.Deserialize<JsonElement>(json),
            [new() { Name = "local", TargetKind = kind, Required = required }]);
        var failure = await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.PreviewAsync(archive, default));
        Assert.AreEqual("pack_agent_information_binding_invalid", failure.Code);
        await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.InstallAsync(archive, default));
        resources.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task ProjectionWithoutFlowRejectsInstallationBeforeEarlierPublications()
    {
        var fixture = new KnowledgeFixture();
        var original = KnowledgeArchive("notes");
        var projection = Archive(ProjectionKinds.Projection, "direct", new
        {
            definition = new ProjectionDefinition
            {
                DisplayName = "Projection",
                DataSources = [new() { Name = "input", DataSource = new("docs", Scope) }]
            }
        }, []);
        var archive = Combine(original, projection);
        var failure = await Assert.ThrowsExactlyAsync<PackValidationException>(() => fixture.Packs.PreviewAsync(archive, default));
        Assert.AreEqual("knowledge_source_projection_bindings_required", failure.Code);
        await Assert.ThrowsExactlyAsync<PackValidationException>(() => fixture.Packs.InstallAsync(archive, default));
        Assert.IsNull(fixture.Installation);
        Assert.IsNull(fixture.Draft);
        Assert.IsNull(fixture.Publication);
    }

    [TestMethod]
    public async Task ProjectionPreflightChecksPlannedFlowPublicationAndResolvesTheSelectedSource()
    {
        var scopes = new Mock<IResourceScopeOperations>();
        scopes.Setup(value => value.DefaultScopeRef(ProjectionKinds.Projection)).Returns(Scope);
        var inputs = new Mock<IKnowledgeProjectionInputResolver>(MockBehavior.Strict);
        var flows = new Mock<IKnowledgeFlowResolver>(MockBehavior.Strict);
        var handler = new ProjectionPackResourceHandler(null!, null!, scopes.Object, flows.Object, inputs.Object);
        var projection = Archive(ProjectionKinds.Projection, "direct", new
        {
            definition = new ProjectionDefinition
            {
                DisplayName = "Projection",
                ProjectionFlow = new() { Name = "compose" },
                DataSources = [new() { Name = "input", DataSource = new("docs", Scope, ResourceNamespace.Default) }]
            }
        }, []).Resources.Single();
        PackResourcePlan Plan(string contract, bool activate) => new(Identity.Namespace,
            [projection, Archive(FlowResourceKinds.Flow, "compose", new
            {
                apiVersion = ResourceApiVersions.CoreV1,
                kind = FlowResourceKinds.Flow,
                definition = new { version = "1.0.0", publish = true, activate,
                    metadata = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = contract } }
            }, []).Resources.Single()], [], false);
        await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            handler.ValidateAsync(projection, Plan(KnowledgeFlowContracts.Projection, false), default));
        await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            handler.ValidateAsync(projection, Plan(KnowledgeFlowContracts.Retrieval, true), default));
        inputs.VerifyNoOtherCalls();
        inputs.Setup(value => value.ResolveDependencyAsync(Scope, Identity.Namespace,
            It.Is<KnowledgeDataSourceBinding>(source => source.DataSource.Name == "docs" && source.DataSource.ScopeRef == Scope), default))
            .ReturnsAsync(new ResolvedKnowledgeDataSourceBinding
            {
                BindingName = "input",
                DataSourceName = "docs",
                DataSourceNamespace = ResourceNamespace.Default,
                DataSourceScopeRef = Scope,
                DataSourceUid = Guid.NewGuid(),
                DataSourceGeneration = 1
            });
        await handler.ValidateAsync(projection, Plan(KnowledgeFlowContracts.Projection, true), default);
        inputs.VerifyAll();
        flows.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task DisabledDefinitionsCannotRequestPublicationDuringPackPreparation()
    {
        var resources = new Mock<IResourceStore>();
        var handlers = new IPackResourceHandler[]
        {
            new KnowledgePackResourceHandler(null!, resources.Object, null!),
            new StoreProfilePackResourceHandler(null!, null!, null!, resources.Object)
        };
        var packs = new PackManagementService(resources.Object, handlers, TimeProvider.System);
        var knowledge = await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            packs.PreviewAsync(KnowledgeArchive("notes", enabled: false), default));
        Assert.AreEqual("knowledge_definition_disabled", knowledge.Code);

        var failure = await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.PreviewAsync(ProfileArchive(enabled: false), default));
        Assert.AreEqual("pack_store_profile_invalid", failure.Code);
        resources.Verify(store => store.PutAsync(It.IsAny<InstalledPackResource>(), null, true, default), Times.Never());
    }

    [TestMethod]
    public async Task AReusedBindingNameCannotTurnADataSourceSelectionIntoAStorageSelection()
    {
        var resources = new Mock<IResourceStore>();
        var scopes = new Mock<IResourceScopeOperations>();
        scopes.Setup(value => value.DefaultScopeRef(StoreProfileKinds.Definition)).Returns(Scope);
        resources.Setup(store => store.GetAsync<PackConfigurationResource>(It.IsAny<ResourceKey>(), default))
            .ReturnsAsync(Stored(new PackConfigurationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = Scope,
                Kind = PackKinds.PackConfiguration,
                Metadata = new() { Name = Identity.ResourceName },
                Definition = new()
                {
                    Publisher = Identity.Publisher,
                    PackName = Identity.Name,
                    UpdatedAt = DateTimeOffset.UnixEpoch,
                    Bindings = [new("local", PackBindingTargetKind.DataSource, new("shared", Scope))]
                }
            }));
        var handler = new StoreProfilePackResourceHandler(null!, null!, scopes.Object, resources.Object);
        var packs = new PackManagementService(resources.Object, [handler], TimeProvider.System);

        var preview = await packs.PreviewAsync(ProfileArchive(enabled: true), default);
        Assert.IsTrue(preview.RequiresConfiguration);
        Assert.IsNull(preview.Bindings.Single().Target);
        resources.Verify(store => store.GetExactAsync<StorageResource>(It.IsAny<ScopedResourceAddress>(), default), Times.Never());
    }

    [TestMethod]
    public async Task FailedPublicationCompensatesTheRecordedDraftAndAllowsRetry()
    {
        var fixture = new KnowledgeFixture();
        var archive = KnowledgeArchive("notes");
        fixture.FailPublication = true;
        await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Packs.InstallAsync(archive, default));

        Assert.AreEqual(InstalledPackState.Failed, fixture.Installation!.Value.Definition.State);
        Assert.IsEmpty(fixture.Installation.Value.Definition.ManagedResources);
        Assert.IsNull(fixture.Draft);
        Assert.IsNull(fixture.Publication);

        fixture.FailPublication = false;
        var retry = await fixture.Packs.InstallAsync(archive, true, [], default);
        Assert.AreEqual(InstalledPackState.Installed, retry.Value.Definition.State);
        Assert.AreEqual(fixture.Draft!.Value.Uid, fixture.Publication!.Value.KnowledgeUid);
        Assert.AreEqual(fixture.Draft.ETag, retry.Value.Definition.ManagedResources.Single().VersionToken);
    }

    [TestMethod]
    public async Task ReplacementChecksProtectedRemovalsBeforeAnyIncomingWrite()
    {
        var fixture = new KnowledgeFixture();
        var installed = await fixture.Packs.InstallAsync(KnowledgeArchive("notes"), default);
        var publication = fixture.Publication;
        var error = await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            fixture.Packs.InstallAsync(KnowledgeArchive("other"), true, [], default));
        Assert.AreEqual("knowledge_definition_retained", error.Code);
        Assert.AreSame(installed, fixture.Installation);
        Assert.AreSame(publication, fixture.Publication);
        Assert.AreEqual("notes", fixture.Draft!.Value.Name);
    }

    [TestMethod]
    public async Task ReplacementRejectsConflictingPublicationBeforeCreatingAnotherDefinition()
    {
        var fixture = new KnowledgeFixture();
        var original = KnowledgeArchive("z-notes");
        var installed = await fixture.Packs.InstallAsync(original, default);
        var publication = fixture.Publication;
        var changed = Archive(KnowledgeKinds.Knowledge, "z-notes", new
        {
            definition = new KnowledgeDefinition("Changed title", [new("docs", "Documentation", true, new([]))]),
            publication = "1.0.0"
        }, []);
        var replacement = Combine(KnowledgeArchive("a-new"), changed);
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => fixture.Packs.PreviewAsync(replacement, default));
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => fixture.Packs.InstallAsync(replacement, true, [], default));
        Assert.AreSame(installed, fixture.Installation);
        Assert.AreSame(publication, fixture.Publication);
        Assert.AreEqual("z-notes", fixture.Draft!.Value.Name);
        Assert.IsTrue((await fixture.Packs.PreviewAsync(original, default)).AlreadyInstalled);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExplicitProviderKeepsItsScopedExtensionBindingInEitherSelectionOrder(bool providerFirst)
    {
        var profile = new PackCompositionResourceKey("ModelProfile", "reasoning");
        var provider = new PackCompositionResourceKey("ModelProvider", "local");
        var extension = new PackCompositionResourceKey("ExtensionRegistration", "inference") { BindingScope = Scope };
        var catalog = new Mock<IPackWorkspaceResourceCatalog>(MockBehavior.Strict);
        catalog.Setup(api => api.GetAsync(profile, default)).ReturnsAsync(new PackCompositionResourceSnapshot(
            new() { Resource = profile, DisplayName = profile.Name },
            [Dependency(provider with { BindingScope = Scope }, PackBindingTargetKind.ModelProvider)]));
        catalog.Setup(api => api.GetAsync(It.Is<PackCompositionResourceKey>(key => key.Address == provider.Address), default))
            .ReturnsAsync(new PackCompositionResourceSnapshot(new() { Resource = provider, DisplayName = provider.Name },
                [Dependency(extension, PackBindingTargetKind.ExtensionRegistration)]));
        catalog.Setup(api => api.GetAsync(extension, default)).ReturnsAsync(new PackCompositionResourceSnapshot(
            new() { Resource = extension, DisplayName = extension.Name, Availability = PackCompositionAvailability.BindingOnly }, []));
        var composer = new PackCompositionService(null!, null!, null!, catalog.Object, TimeProvider.System);

        var preview = await composer.PreviewAsync(new(providerFirst ? [provider, profile] : [profile, provider]), default);

        Assert.IsTrue(preview.CanCreate);
        var binding = preview.Bindings.Single();
        Assert.AreEqual(extension, binding.WorkspaceResource);
        Assert.AreEqual(provider, binding.UsedBy.Single());

        static PackCompositionDependency Dependency(PackCompositionResourceKey key, PackBindingTargetKind kind) =>
            new() { Target = key, Relationship = key.Kind, Mode = PackCompositionDependencyMode.Binding, BindingTargetKind = kind };
    }

    [TestMethod]
    public async Task ProjectionExportsSeparateBindingsForHomonymsEvenWithinOneConsumer()
    {
        var context = new CurrentRequestContext();
        var workspace = Guid.NewGuid();
        using var request = context.Push(new(Guid.NewGuid(), Guid.NewGuid(), workspace));
        var owner = ResourceScopeRef.Workspace(workspace);
        var sources = new MemoryResourceStore(context);
        foreach (var scope in new[] { Scope, owner })
            sources.Add(new DataSourceResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = scope,
                Kind = DataSourceResourceKinds.DataSource,
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = "docs" }
            });
        var combined = AddProjection("all", Scope, owner);
        var teamOnly = AddProjection("team", owner);
        var repository = new Mock<IFlowRepository>();
        var user = new Mock<IWorkplaceContext>();
        user.SetupGet(ctx => ctx.WorkspaceId).Returns(new WorkspaceId(workspace));
        var flow = new FlowResource(owner, new("format"), "format", "Unpublished edit", "2.0.0", true, "1.0.0",
            new WorkflowFlowDefinition("start", [], []), new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        repository.Setup(repo => repo.GetAsync(new WorkspaceId(workspace), It.IsAny<FlowId>(), default))
            .ReturnsAsync((WorkspaceId _, FlowId id, CancellationToken _) => new StoredFlow(flow with { Id = id, Name = id.Value }, "etag", DateTimeOffset.UnixEpoch));
        repository.Setup(repo => repo.GetVersionExactAsync(owner, It.IsAny<FlowId>(), It.IsAny<string>(), default))
            .ReturnsAsync((ResourceScopeRef _, FlowId id, string version, CancellationToken _) =>
                new StoredFlowVersion(new(owner, id, version, "Published definition", flow.Definition, flow.Metadata,
                    DateTimeOffset.UnixEpoch, DefinitionHash: "published-" + version), "etag", DateTimeOffset.UnixEpoch));
        var catalog = new WorkspacePackResourceCatalog(sources, new FlowService(repository.Object, TimeProvider.System, [], null!), null!, user.Object, context);
        var composer = new PackCompositionService(null!, null!, null!, catalog, TimeProvider.System);
        var preview = await composer.PreviewAsync(new([teamOnly, combined]), default);
        Assert.IsTrue(preview.CanCreate);
        var format = preview.Resources.Single(item => item.Resource.Name == "format");
        var flowManifest = await catalog.ExportAsync(format.Resource, new Dictionary<PackCompositionResourceKey, string>(), default);
        Assert.AreEqual("1.0.0", flowManifest.GetProperty("definition").GetProperty("version").GetString());
        Assert.AreEqual("Published definition", flowManifest.GetProperty("definition").GetProperty("description").GetString());
        Assert.HasCount(2, preview.Bindings);
        var global = preview.Bindings.Single(binding => binding.WorkspaceResource.BindingScope == Scope);
        var team = preview.Bindings.Single(binding => binding.WorkspaceResource.BindingScope == owner);
        Assert.HasCount(2, team.UsedBy);
        Assert.AreNotEqual(global.Name, team.Name);
        var manifest = await catalog.ExportAsync(combined,
            preview.Bindings.ToDictionary(binding => binding.WorkspaceResource, binding => binding.Name), default);
        var selectors = manifest.GetProperty("definition").GetProperty("dataSources");
        Assert.AreEqual(global.Name, selectors[0].GetProperty("dataSource").GetProperty("binding").GetString());
        Assert.AreEqual(team.Name, selectors[1].GetProperty("dataSource").GetProperty("binding").GetString());
        Assert.DoesNotContain(workspace.ToString(), manifest.GetRawText());
        var metadata = manifest.GetProperty("metadata");
        Assert.AreEqual("documentation", metadata.GetProperty("tags").GetProperty("category").GetString());
        Assert.DoesNotContain(PackProvenanceAnnotations.Name, metadata.GetRawText());
        var retrieval = manifest.GetProperty("definition").GetProperty("retrievalFlow");
        Assert.AreEqual("retrieve", retrieval.GetProperty("name").GetString());
        Assert.AreEqual("1.0.0", retrieval.GetProperty("version").GetString());
        Assert.IsFalse(retrieval.GetProperty("useActiveVersion").GetBoolean());
        Assert.IsTrue(!retrieval.TryGetProperty("scopeRef", out var flowScope) || flowScope.ValueKind == JsonValueKind.Null);
        Assert.IsTrue(!retrieval.TryGetProperty("namespace", out var flowNamespace) || flowNamespace.ValueKind == JsonValueKind.Null);

        var imported = Archive(combined.Kind, combined.Name, manifest, preview.Bindings.Select(item =>
            new PackBindingRequirement { Name = item.Name, TargetKind = item.TargetKind }).ToArray());
        var scopes = new Mock<IResourceScopeOperations>();
        scopes.Setup(value => value.DefaultScopeRef(ProjectionKinds.Projection)).Returns(owner);
        var flows = new Mock<IKnowledgeFlowResolver>();
        flows.Setup(value => value.ResolveAsync(owner, Identity.Namespace, It.IsAny<KnowledgeFlowTarget>(), default))
            .ReturnsAsync((ResourceScopeRef _, ResourceNamespace ns, KnowledgeFlowTarget target, CancellationToken _) =>
                new ResolvedKnowledgeFlowBinding(target.Name, ns, "1.0.0", true, null, null,
                    target.Name == "retrieve" ? KnowledgeFlowContracts.Retrieval : KnowledgeFlowContracts.Projection));
        var inputs = new Mock<IKnowledgeProjectionInputResolver>();
        var selected = new Dictionary<string, ResourceScopeRef>();
        inputs.Setup(value => value.ResolveDependencyAsync(owner, Identity.Namespace, It.IsAny<KnowledgeDataSourceBinding>(), default))
            .ReturnsAsync((ResourceScopeRef _, ResourceNamespace _, KnowledgeDataSourceBinding binding, CancellationToken _) =>
            {
                selected.Add(binding.Name, binding.DataSource.ScopeRef!.Value);
                return new ResolvedKnowledgeDataSourceBinding
                {
                    BindingName = binding.Name,
                    DataSourceName = binding.DataSource.Name,
                    DataSourceNamespace = ResourceNamespace.Default,
                    DataSourceScopeRef = binding.DataSource.ScopeRef.Value,
                    DataSourceUid = Guid.NewGuid(),
                    DataSourceGeneration = 1
                };
            });
        var handler = new ProjectionPackResourceHandler(null!, sources, scopes.Object, flows.Object, inputs.Object);
        var packs = new PackManagementService(sources, [handler], TimeProvider.System);
        Assert.IsTrue((await packs.PreviewAsync(imported, default)).RequiresConfiguration);
        Assert.IsEmpty(selected);
        var configured = await packs.PreviewAsync(imported,
            [new(global.Name, new("docs", owner)), new(team.Name, new("docs", Scope))], default);
        Assert.IsFalse(configured.RequiresConfiguration);
        Assert.AreEqual(owner, selected["source-0"]);
        Assert.AreEqual(Scope, selected["source-1"]);

        var local = (await sources.GetExactAsync<ProjectionResource>(new(owner, ResourceNamespace.Default, ProjectionKinds.Projection, combined.Name), default))!.Value;
        sources.Add(local with
        {
            Composition = local.Composition! with
            {
                ProjectionFlow = local.Composition!.ProjectionFlow with { Version = "2.0.0", DefinitionHash = "published-2.0.0" }
            }
        });
        var conflict = await composer.PreviewAsync(new([teamOnly, combined]), default);
        Assert.IsFalse(conflict.CanCreate);
        Assert.IsTrue(conflict.Issues.Any(issue => issue.Code == "pack_composition_flow_version_conflict"));
        sources.Add(local with { Definition = local.Definition with { RetrievalFlow = local.Definition.RetrievalFlow! with { ScopeRef = Scope } } });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => catalog.ExportAsync(combined,
            preview.Bindings.ToDictionary(binding => binding.WorkspaceResource, binding => binding.Name), default));

        PackCompositionResourceKey AddProjection(string name, params ResourceScopeRef[] scopes)
        {
            sources.Add(new ProjectionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = owner,
                Kind = ProjectionKinds.Projection,
                Uid = Guid.NewGuid(),
                Metadata = new()
                {
                    Name = name,
                    Tags = new Dictionary<string, string> { ["category"] = "documentation" },
                    Annotations = new Dictionary<string, string> { [PackProvenanceAnnotations.Name] = "origin" }
                },
                Digest = "digest",
                Composition = new()
                {
                    DependencyHash = "dependencies",
                    ProjectionFlow = new("format", ResourceNamespace.Default, "1.0.0", true, null, null,
                        KnowledgeFlowContracts.Projection, DefinitionHash: "published-1.0.0")
                    { ScopeRef = owner },
                    RetrievalFlow = new("retrieve", ResourceNamespace.Default, "1.0.0", true, null, null,
                        KnowledgeFlowContracts.Retrieval, DefinitionHash: "published-1.0.0")
                    { ScopeRef = owner }
                },
                Definition = new ProjectionDefinition
                {
                    DisplayName = name,
                    ProjectionFlow = new() { Name = "format" },
                    RetrievalFlow = new() { Name = "retrieve", ScopeRef = owner, Namespace = ResourceNamespace.Default },
                    DataSources = scopes.Select((scope, index) => new KnowledgeDataSourceBinding
                    {
                        Name = $"source-{index}",
                        DataSource = new("docs", scope)
                    }).ToArray()
                }
            });
            return new(ProjectionKinds.Projection, name);
        }
    }

    [TestMethod]
    public async Task AgentExportKeepsPortableRequirementsWithoutTheLocalPrivateBinding()
    {
        var context = new CurrentRequestContext();
        var workspace = Guid.NewGuid();
        using var request = context.Push(new(Guid.NewGuid(), Guid.NewGuid(), workspace));
        var owner = ResourceScopeRef.Workspace(workspace);
        var ns = ResourceNamespace.Default;
        var sources = new MemoryResourceStore(context);
        var local = new ScopedResourceAddress(owner, ns, StoreProfileKinds.Definition, "local-profile");
        var publication = new StoreProfileVersionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = owner,
            Kind = StoreProfileKinds.Version,
            Metadata = new() { Name = "local-version" },
            Uid = Guid.NewGuid(),
            Definition = local,
            DefinitionUid = Guid.NewGuid(),
            Version = "1.0.0",
            Digest = "local-publication-digest",
            PublishedAt = DateTimeOffset.UnixEpoch,
            Snapshot = new(null!, null!, JsonSerializer.SerializeToElement(
                new { locator = "local-bank", connection = "fixture-only" }), null!, null, StoreDeletionGuarantee.None)
        };
        sources.Add(publication);
        var policy = new StoreBindingPolicy(StoreVisibility.Private, StoreLifetime.Durable, InitiatorIsolationMode.PerInitiatorIdentity);
        var binding = new AgentPrivateStoreRequirement(Guid.NewGuid(), "notes",
            new(null, StoreProfileManagementService.Reference(publication), policy), []);
        var agent = new AgentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = owner,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "helper" },
            Uid = Guid.NewGuid(),
            Definition = new()
            {
                DisplayName = "Helper",
                Instructions = "Read notes",
                ModelProfile = new("test"),
                PrivateStores = [binding],
                Knowledge = [new("optional", false, null)]
            }
        };
        sources.Add(agent);
        var catalog = new WorkspacePackResourceCatalog(sources, null!, null!, null!, context);
        var bindings = new Dictionary<PackCompositionResourceKey, string>
        {
            [new(local.Kind, local.Name, ns) { BindingScope = owner }] = "memory"
        };
        var key = new PackCompositionResourceKey(agent.Kind, agent.Name);
        var manifest = await catalog.ExportAsync(key, bindings, default);
        var requirement = manifest.GetProperty("privateStoreRequirements")[0];
        Assert.AreEqual("memory", requirement.GetProperty("profile").GetProperty("binding").GetString());
        Assert.AreEqual("1.0.0", requirement.GetProperty("version").GetString());
        Assert.AreEqual("perInitiatorIdentity", requirement.GetProperty("policy").GetProperty("isolation").GetString());
        Assert.AreEqual(0, manifest.GetProperty("knowledgeRequirements")[0].GetProperty("operations").GetArrayLength());
        Assert.IsFalse(manifest.GetProperty("definition").TryGetProperty("privateStores", out _));
        Assert.IsFalse(manifest.GetProperty("definition").TryGetProperty("knowledge", out _));
        foreach (var value in new[] { agent.Uid, workspace, binding.BindingUid, publication.Uid, publication.DefinitionUid })
            Assert.DoesNotContain(value.ToString(), manifest.GetRawText());
        foreach (var localOnly in new[] { local.Name, publication.Digest, "local-bank", "fixture-only" })
            Assert.DoesNotContain(localOnly, manifest.GetRawText());

        var existing = new BorrowedStoreReference(new(owner, ns, StoreResourceKinds.Store, "bound-memory"), Guid.NewGuid());
        sources.Add(agent with
        {
            Definition = agent.Definition with
            { PrivateStores = [binding with { Target = new(existing, null, policy) }] }
        });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => catalog.ExportAsync(key, bindings, default));
    }

    [TestMethod]
    public async Task CompositionKeepsHomonymousStorageBindingsDistinctAndPortable()
    {
        var context = new CurrentRequestContext();
        var workspace = Guid.NewGuid();
        using var request = context.Push(new(Guid.NewGuid(), Guid.NewGuid(), workspace));
        var owner = ResourceScopeRef.Workspace(workspace);
        var sources = new MemoryResourceStore(context);
        var first = AddProfile("global-docs", Scope);
        var second = AddProfile("team-docs", owner);
        var third = AddProfile("more-team-docs", owner);
        var catalog = new WorkspacePackResourceCatalog(sources, null!, null!, null!, context);
        var projects = new Mock<IResourceStore>();
        projects.Setup(store => store.ListAllAsync<PackProjectResource>(PackAuthoringKinds.PackProject, default)).ReturnsAsync([]);
        projects.Setup(store => store.PutAsync(It.IsAny<PackProjectResource>(), null, true, default))
            .ReturnsAsync((PackProjectResource project, string? _, bool _, CancellationToken _) => Stored(project));
        var artifacts = new Mock<IPackArtifactStore>();
        ReadOnlyMemory<byte> archived = default;
        artifacts.Setup(store => store.SaveAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<string>(), default))
            .ReturnsAsync((ReadOnlyMemory<byte> bytes, string name, CancellationToken _) =>
            {
                archived = bytes;
                return new PackArtifactReference("source", "digest", bytes.Length, name);
            });
        var reader = new ZipPackArchiveReader();
        var composer = new PackCompositionService(projects.Object, artifacts.Object, reader, catalog, TimeProvider.System);
        var preview = await composer.PreviewAsync(new([second, third, first]), default);
        Assert.IsTrue(preview.CanCreate);
        Assert.HasCount(2, preview.Bindings);
        var team = preview.Bindings.Single(binding => binding.WorkspaceResource.BindingScope == owner);
        var global = preview.Bindings.Single(binding => binding.WorkspaceResource.BindingScope == Scope);
        Assert.HasCount(2, team.UsedBy);
        Assert.AreNotEqual(global.Name, team.Name);

        await composer.CreateProjectAsync(new() { Publisher = "tests", Name = "profiles", Version = "1.0.0", Resources = [first, second, third] }, default);
        await using var stream = new MemoryStream(archived.ToArray());
        var archive = await reader.ReadAsync(stream, "profiles.zip", default);
        Assert.HasCount(2, archive.Manifest.Definition.Bindings);
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(archived.ToArray()));
        CollectionAssert.AreEquivalent(archive.Manifest.Definition.Resources.Append("pack.json").ToArray(),
            zip.Entries.Select(entry => entry.FullName).ToArray());
        foreach (var entry in zip.Entries)
        {
            using var content = new StreamReader(entry.Open());
            var json = await content.ReadToEndAsync();
            Assert.DoesNotContain(workspace.ToString(), json);
            foreach (var field in new[] { "installationUid", "storeUid", "runId", "grants", "locator",
                "useLeases", "secret", "toolExposures", "memoryContent" })
                Assert.DoesNotContain($"\"{field}\"", json);
        }
        foreach (var resource in archive.Resources)
        {
            var storage = resource.Manifest.GetProperty("definition").GetProperty("storage");
            Assert.AreEqual(resource.Name == first.Name ? global.Name : team.Name, storage.GetProperty("binding").GetString());
            Assert.AreEqual(1, storage.EnumerateObject().Count());
        }

        PackCompositionResourceKey AddProfile(string name, ResourceScopeRef storageScope)
        {
            var target = new ScopedResourceAddress(storageScope, ResourceNamespace.Default, StorageResourceKinds.Storage, "docs");
            var storage = new StorageResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = storageScope,
                Kind = StorageResourceKinds.Storage,
                Uid = storageScope == Scope ? Guid.NewGuid() : workspace,
                Metadata = new() { Name = "docs" }
            };
            sources.Add(storage);
            sources.Add(new StoreProfileDefinitionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = owner,
                Kind = StoreProfileKinds.Definition,
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = name },
                Definition = new(name, new(target, storage.Uid, 1, "digest"),
                    new("local", "1.0.0", "sha256:type"), JsonSerializer.SerializeToElement(new { }), [])
            });
            return new(StoreProfileKinds.Definition, name);
        }
    }

    private static PackArchive ProfileArchive(bool enabled) => Archive(StoreProfileKinds.Definition, "profile", new
    {
        definition = new
        {
            displayName = "Documentation",
            enabled,
            storage = new { binding = "local" },
            storeType = new StoreTypeVersionReference("local", "1.0.0", "sha256:type"),
            options = new { },
            operations = Array.Empty<StoreOperationRequirement>()
        },
        publication = "1.0.0"
    }, [new() { Name = "local", TargetKind = PackBindingTargetKind.Storage }]);

    private static PackArchive KnowledgeArchive(string name, bool enabled = true) => Archive(KnowledgeKinds.Knowledge, name, new
    {
        definition = new KnowledgeDefinition("Documentation", [new("docs", "Documentation", true, new([]))], Enabled: enabled),
        publication = "1.0.0"
    }, []);

    private static PackArchive Archive(string kind, string name, object manifest, IReadOnlyList<PackBindingRequirement> bindings)
    {
        var path = $"resources/{name}.json";
        return new(new PackManifest
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackKinds.Pack,
            Metadata = new() { Publisher = Identity.Publisher, Name = Identity.Name, Version = "1.0.0" },
            Definition = new() { Resources = [path], Bindings = bindings, TargetScope = ResourceScopeKind.Instance }
        }, [new(path, ResourceApiVersions.CoreV1, kind, name, JsonSerializer.SerializeToElement(manifest, JsonSerializerOptions.Web))], "fixture");
    }

    private static PackArchive Combine(PackArchive first, PackArchive second) => first with
    {
        Manifest = first.Manifest with
        {
            Metadata = first.Manifest.Metadata with { Version = "2.0.0" },
            Definition = first.Manifest.Definition with
            { Resources = [.. first.Manifest.Definition.Resources, .. second.Manifest.Definition.Resources] }
        },
        Resources = [.. first.Resources, .. second.Resources]
    };

    private static StoredResource<T> Stored<T>(T value) where T : Resource => new(value, "revision", DateTimeOffset.UnixEpoch);

    private sealed class KnowledgeFixture
    {
        public PackManagementService Packs { get; }
        public bool FailPublication { get; set; }
        public StoredResource<KnowledgeResource>? Draft { get; private set; }
        public StoredResource<KnowledgeVersionResource>? Publication { get; private set; }
        public StoredResource<InstalledPackResource>? Installation { get; private set; }

        public KnowledgeFixture()
        {
            var scopes = new Mock<IResourceScopeOperations>();
            scopes.Setup(value => value.DefaultScopeRef(KnowledgeKinds.Knowledge)).Returns(Scope);
            scopes.Setup(value => value.DefaultScopeRef(ProjectionKinds.Projection)).Returns(Scope);
            AllowWrites<KnowledgeResource>();
            AllowWrites<KnowledgeVersionResource>();
            var resources = new Mock<IResourceStore>();
            resources.Setup(value => value.GetAsync<InstalledPackResource>(It.IsAny<ResourceKey>(), default)).ReturnsAsync(() => Installation);
            resources.Setup(value => value.PutAsync(It.IsAny<InstalledPackResource>(), It.IsAny<string?>(), It.IsAny<bool>(), default))
                .ReturnsAsync((InstalledPackResource pack, string? _, bool _, CancellationToken _) => Installation = Stored(pack));
            resources.Setup(value => value.GetExactAsync<KnowledgeResource>(It.IsAny<ScopedResourceAddress>(), default))
                .ReturnsAsync((ScopedResourceAddress address, CancellationToken _) => address.Name == Draft?.Value.Name ? Draft : null);
            resources.Setup(value => value.PutExactAsync(Scope, It.IsAny<KnowledgeResource>(), null, true, default))
                .ReturnsAsync((ResourceScopeRef _, KnowledgeResource draft, string? _, bool _, CancellationToken _) =>
                    Draft = Stored(draft with { Uid = Guid.NewGuid() }));
            resources.Setup(value => value.GetExactAsync<KnowledgeVersionResource>(It.IsAny<ScopedResourceAddress>(), default))
                .ReturnsAsync((ScopedResourceAddress address, CancellationToken _) => address.Name == Publication?.Value.Name ? Publication : null);
            resources.Setup(value => value.CreateImmutableAsync(It.IsAny<KnowledgeVersionResource>(), default))
                .ReturnsAsync((KnowledgeVersionResource publication, CancellationToken _) =>
                {
                    Assert.AreEqual(Draft!.ETag, Installation!.Value.Definition.ManagedResources.Single().VersionToken);
                    if (FailPublication) throw new IOException("Publication unavailable.");
                    return Publication = Stored(publication);
                });
            resources.Setup(value => value.ListExactAsync<KnowledgeVersionResource>(Scope, KnowledgeKinds.Version, 0, 100, default))
                .ReturnsAsync(() => Publication is null ? [] : new[] { Publication });
            resources.Setup(value => value.DeleteExactAsync(It.IsAny<ScopedResourceAddress>(), "revision", default))
                .Callback(() => Draft = null).Returns(Task.CompletedTask);
            var definitions = new KnowledgeDefinitionService(resources.Object, scopes.Object, null!, TimeProvider.System);
            Packs = new PackManagementService(resources.Object, [
                new KnowledgePackResourceHandler(definitions, resources.Object, scopes.Object),
                new ProjectionPackResourceHandler(null!, resources.Object, scopes.Object, null!, null!)
            ], TimeProvider.System);

            void AllowWrites<T>() where T : Resource =>
                scopes.Setup(value => value.WriteAsync(It.IsAny<Resource>(), Scope, AuthorizationPermissions.ResourcesWrite,
                    It.IsAny<Func<CancellationToken, Task<StoredResource<T>>>>(), default))
                    .Returns((Resource _, ResourceScopeRef _, string _, Func<CancellationToken, Task<StoredResource<T>>> operation,
                        CancellationToken token) => operation(token));
        }
    }
}
