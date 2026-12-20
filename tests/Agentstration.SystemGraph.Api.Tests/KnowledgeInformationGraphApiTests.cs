using System.Net;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Console;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class KnowledgeInformationGraphApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    public async Task KnowledgeAndAgentGraphsFollowSavedUnitBindingsAndOnlySelectedTools()
    {
        await using var factory = Factory();
        var current = await GetBootstrapContextAsync(factory);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var resources = factory.Services.GetRequiredService<IResourceStore>();
        var owner = ResourceScopeRef.Workspace(current.WorkspaceId);
        var ns = new ResourceNamespace("information-graph");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = lifetime.Token;

        async Task<T> Save<T>(T resource) where T : Resource
        {
            resource = resource with { ApiVersion = ResourceApiVersions.CoreV1, ScopeRef = owner, Generation = 1 };
            return resource is IImmutableResource or AgentRevision
                ? (await resources.CreateImmutableAsync(resource, ct)).Value
                : (await resources.PutExactAsync(owner, resource, null, true, ct)).Value;
        }

        static string Id(Resource resource) => SystemGraphIds.Definition(resource.Uid);
        ScopedResourceAddress Address(Resource resource) => new(owner, resource.Namespace, resource.Kind, resource.Name);
        var query = new StoreOperationRequirement("query");
        var acquire = new StoreOperationRequirement("acquire");
        var recall = new StoreOperationRequirement("recall");
        var retain = new StoreOperationRequirement("retain");
        var reflect = new StoreOperationRequirement("reflect");
        var content = new KnowledgeUnit(Guid.NewGuid(), new("content", "Lookup content", true, new([query, acquire])));
        var archive = new KnowledgeUnit(Guid.NewGuid(), new("archive", "Archived content", false, new([query])));
        var history = new KnowledgeUnit(Guid.NewGuid(), new("history", "Historical content", false, new([])));
        var policy = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);
        var json = JsonSerializer.SerializeToElement(new { });
        KnowledgeResource knowledge;
        KnowledgeVersionResource version;
        KnowledgeBindingResource binding;
        KnowledgeBindingResource otherBinding;
        StoreResource store;
        StorageResource storage;
        StoreResource acquisitionStore;
        StorageResource acquisitionStorage;
        StoreProfileVersionResource profile;
        AgentResource agent;
        AgentRevision revision;
        AgentResource stale;
        SystemGraphChainFixture fixture;
        using (scopes.PushSystem())
        {
            storage = await Save(new StorageResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StorageResourceKinds.Storage,
                Metadata = new() { Name = "document-storage", Namespace = ns },
                Definition = new()
                {
                    DisplayName = "Document storage",
                    Type = new() { Type = new("test-type", owner, ns), TypeUid = Guid.NewGuid(), Version = "1.0.0", SchemaDigest = "type-schema", ContractDigest = "type-contract" },
                    Configuration = JsonSerializer.SerializeToElement(new { token = "private-storage-value" }),
                    Envelope = json
                }
            });
            var storagePin = new StorageRevisionReference(Address(storage), storage.Uid, storage.Generation, "storage-binding");
            var storeType = new StoreTypeVersionReference("fixture-store", "1.0.0", "store-type");
            var ensure = new StoreOperationRequirement("store.ensure", "asc.store/1", "1.0.0");
            var profileDefinition = await Save(new StoreProfileDefinitionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StoreProfileKinds.Definition,
                Metadata = new() { Name = "memory-profile", Namespace = ns },
                Definition = new("Memory profile", storagePin, storeType, json, [])
            });
            profile = await Save(new StoreProfileVersionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StoreProfileKinds.Version,
                Metadata = new() { Name = "memory-profile-v1", Namespace = ns },
                Definition = Address(profileDefinition),
                DefinitionUid = profileDefinition.Uid,
                Version = "1.0.0",
                Digest = "profile-v1",
                Snapshot = new(storagePin, storeType, json, new(storage.Definition.Type, null, "options", [ensure, recall, retain, reflect]), null, StoreDeletionGuarantee.None),
                PublishedAt = DateTimeOffset.UnixEpoch
            });
            var profilePin = new StoreProfileVersionReference(Address(profile), profile.Uid, profile.Digest);
            store = await Save(new StoreResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StoreResourceKinds.Store,
                Metadata = new() { Name = "content-store", Namespace = ns },
                Definition = new("Content store", storagePin) { ProfileVersion = profilePin },
                Status = new() { ProvisioningState = ProvisioningState.Succeeded }
            });
            var extension = await Save(new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                Metadata = new() { Name = "paired-postgresql", Namespace = ns },
                Definition = new() { DisplayName = "PostgreSQL structured storage", Endpoint = new("https://storage-extension.invalid"), Enabled = false }
            });
            var storageVersion = new StorageTypeVersionDescriptor
            {
                Version = "1.1.0", ConfigurationSchema = json, EnvelopeSchema = json,
                SchemaDigest = StorageDigests.Schema(json), EnvelopeSchemaDigest = StorageDigests.Schema(json),
                Contribution = new(Address(extension), extension.Uid, extension.Generation, "postgresql.jsonb", "1.1.0", "provider-contract")
            };
            var storageType = await Save(new StorageTypeResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StorageResourceKinds.StorageType,
                Metadata = new() { Name = "postgresql.jsonb", Namespace = ns },
                Definition = new() { DisplayName = "PostgreSQL JSONB", PreferredVersion = storageVersion.Version, Versions = [storageVersion] }
            });
            acquisitionStorage = await Save(storage with
            {
                Uid = Guid.Empty,
                Metadata = new() { Name = "rss-2-0-postgresql", Namespace = ns },
                Definition = storage.Definition with
                {
                    Type = new()
                    {
                        Type = new(storageType.Name, owner, ns), TypeUid = storageType.Uid,
                        Version = storageVersion.Version, SchemaDigest = storageVersion.SchemaDigest, ContractDigest = storageVersion.ContractDigest
                    }
                }
            });
            var acquisitionStoragePin = new StorageRevisionReference(Address(acquisitionStorage), acquisitionStorage.Uid, acquisitionStorage.Generation, "acquisition-binding");
            acquisitionStore = await Save(new StoreResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StoreResourceKinds.Store,
                Metadata = new() { Name = "acquisition-store", Namespace = ns },
                Definition = new("Acquisition store", acquisitionStoragePin)
            });
            fixture = await SystemGraphChainFixture.SeedAsync(resources, owner, ns, ct,
                new(new(Address(acquisitionStore), acquisitionStore.Uid, Guid.NewGuid()), Guid.NewGuid()));
            knowledge = await Save(new KnowledgeResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeKinds.Knowledge,
                Metadata = new() { Name = "city-knowledge", Namespace = ns },
                Definition = new("City knowledge", [content.Definition, archive.Definition, history.Definition]),
                UnitIdentities = new Dictionary<string, Guid> { ["content"] = content.Uid, ["archive"] = archive.Uid, ["history"] = history.Uid }
            });
            version = await Save(new KnowledgeVersionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeKinds.Version,
                Metadata = new() { Name = "city-knowledge-v1", Namespace = ns },
                Knowledge = Address(knowledge),
                KnowledgeUid = knowledge.Uid,
                Version = "1.0.0",
                Digest = "knowledge-v1",
                DisplayName = knowledge.Definition.DisplayName,
                Units = [content, archive, history],
                PublishedAt = DateTimeOffset.UnixEpoch
            });
            var publication = new KnowledgeVersionReference(Address(version), version.Uid, version.Digest);
            var tool = new KnowledgeOperationToolReference(Address(fixture.Tool), fixture.Tool.Uid, fixture.Tool.Generation,
                Address(fixture.Provider), fixture.Provider.Uid, fixture.Provider.Generation, "read");
            var contract = new KnowledgeUnitToolContract(tool, "mapping", json, null, "Read", null, false, null,
                new(false, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)));
            var offered = new KnowledgeUnitToolOffer(content.Uid, "content", query, "lookup", null, contract);
            binding = await Save(new KnowledgeBindingResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeKinds.Binding,
                Metadata = new() { Name = "city-knowledge-local", Namespace = ns },
                Definition = new(publication, policy,
                [
                    new(content.Uid, [query, acquire], new(Address(fixture.DataSource), fixture.DataSource.Uid, fixture.DataSource.Generation)),
                    new(archive.Uid, [query], ExistingStore: new(Address(store), store.Uid), StorePolicy: policy),
                    new(history.Uid, [], StoreProfile: profilePin, StorePolicy: policy)
                ]),
                ActiveToolOffer = "reviewed",
                ToolOfferPublications = [new("reviewed", 1, publication, DateTimeOffset.UnixEpoch,
                    [offered, offered with { UnitUid = archive.Uid, UnitKey = "archive" }, offered with { Name = "unselected", Operation = acquire }])]
            });
            otherBinding = await Save(binding with
            {
                Uid = Guid.Empty,
                Metadata = new() { Name = "other-local-binding", Namespace = ns }
            });
            var requirement = new RuntimeKnowledgeRequirement("city", true, new(Address(binding), binding.Uid),
                Version: new(publication.Address, publication.Uid, publication.Digest),
                ToolOfferDigest: "reviewed", Operations: [new(content.Uid, "lookup"), new(archive.Uid, "lookup")]);
            agent = await Save(fixture.Agent with
            {
                Uid = Guid.Empty,
                Metadata = new() { Name = "knowledge-agent", Namespace = ns },
                Definition = fixture.Agent.Definition with
                {
                    Tools = [],
                    ToolSets = [],
                    Knowledge = [requirement],
                    PrivateStores =
                    [
                        new(Guid.NewGuid(), "memory", new(null, profilePin, policy with { Visibility = StoreVisibility.Private }),
                            [recall, retain], KnowledgeKey: "city")
                    ]
                }
            });
            revision = await Save(fixture.Revision with
            {
                Uid = Guid.Empty,
                Metadata = new() { Name = "knowledge-agent-v1", Namespace = ns },
                AgentUid = agent.Uid,
                AgentName = agent.Name,
                Definition = fixture.Revision.Definition with
                {
                    AgentId = agent.Uid,
                    AgentKey = agent.Name,
                    ToolPins = [],
                    ToolSetAssignments = [],
                    Knowledge = [requirement],
                    PrivateStores = agent.Definition.PrivateStores
                }
            });
            stale = await Save(agent with
            {
                Uid = Guid.Empty,
                Metadata = new() { Name = "stale-knowledge-agent", Namespace = ns },
                Definition = agent.Definition with { Knowledge = [requirement with { Version = requirement.Version! with { Digest = "stale" } }] }
            });
        }

        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);
        async Task<(SystemGraphNode[] Nodes, SystemGraphRelation[] Edges)> Read(Resource root, int depth, string direction = "dependencies")
        {
            using var response = await client.GetAsync($"/api/system-graph/stream?namespace={ns.Value}&root={Uri.EscapeDataString(Id(root))}&direction={direction}&maximumDepth={depth}",
                HttpCompletionOption.ResponseHeadersRead, ct);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(body);
            var frames = new List<SystemGraphStreamFrame>();
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                Assert.DoesNotContain("private-storage-value", line, StringComparison.Ordinal);
                frames.Add(JsonSerializer.Deserialize<SystemGraphStreamFrame>(line, JsonSerializerOptions.Web)!);
            }
            Assert.AreEqual("complete", frames[^1].Kind);
            return (frames.SelectMany(frame => frame.Nodes).ToArray(), frames.SelectMany(frame => frame.Relations).ToArray());
        }

        var full = await Read(knowledge, 7);
        var units = full.Nodes.Where(node => node.PartKind == "KnowledgeBoundUnit" && node.Identity.ResourceUid == binding.Uid).ToArray();
        CollectionAssert.AreEquivalent(new[] { "content", "archive", "history" }, units.Select(node => node.DisplayName).ToArray());
        var boundContent = units.Single(node => node.DisplayName == "content");
        Assert.IsTrue(full.Edges.Any(edge => edge.Source == Id(knowledge) && edge.Target == Id(version)));
        Assert.IsTrue(full.Edges.Any(edge => edge.Source == boundContent.Id && edge.Target == SystemGraphIds.Generation(fixture.DataSource.Uid, fixture.DataSource.Generation)));
        var declaredContent = full.Nodes.Single(node => node.PartKind == "KnowledgeUnit" && node.Identity.ResourceUid == version.Uid
            && node.DisplayName == "content");
        Assert.IsTrue(full.Edges.Any(edge => edge.Source == boundContent.Id && edge.Target == declaredContent.Id
            && edge.Kind == SystemGraphRelationKinds.KnowledgeUnitCorrespondence));
        var boundArchive = units.Single(unit => unit.DisplayName == "archive");
        var boundHistory = units.Single(unit => unit.DisplayName == "history");
        Assert.IsTrue(full.Edges.Any(edge => edge.Source == boundArchive.Id && edge.Target == Id(store)));
        Assert.IsTrue(full.Edges.Any(edge => edge.Source == boundHistory.Id && edge.Target == Id(profile) && edge.ExpectedHash == profile.Digest));
        Assert.IsTrue(full.Edges.Any(edge => edge.Source == Id(store) && edge.Target == SystemGraphIds.Generation(storage.Uid, storage.Generation)));
        void AssertAcquisitionStoragePath(SystemGraphRelation[] edges)
        {
            Assert.IsTrue(edges.Any(edge => edge.Source == Id(fixture.DataSource) && edge.Target == Id(acquisitionStore)
                && edge.Kind == "store-producer-output" && edge.SourceField == "definition.dataset.structured.destination"));
            Assert.IsTrue(edges.Any(edge => edge.Source == Id(acquisitionStore)
                && edge.Target == SystemGraphIds.Generation(acquisitionStorage.Uid, acquisitionStorage.Generation)));
        }
        AssertAcquisitionStoragePath(full.Edges);
        AssertAcquisitionStoragePath((await Read(fixture.DataSource, 2)).Edges);
        Assert.IsTrue(full.Edges.Any(edge => edge.Kind == "knowledge-tool-offer" && edge.Label == "unselected"));

        async Task<ResourceRelationshipMap> ReadMap(SystemGraphStreamQuery query)
        {
            var stream = new SystemExplorerApiClient(client);
            var buffer = new SystemGraphStreamBuffer();
            await foreach (var frame in stream.StreamAsync(owner, query, ct))
                Assert.IsTrue(buffer.Apply(frame), frame.ErrorCode);
            Assert.IsTrue(buffer.Complete);
            return ResourceRelationshipMaps.Create(buffer.Page!, Id(agent));
        }

        var overviewQuery = ResourceRelationshipMaps.CreateQuery(ns, Id(agent));
        var shallow = await ReadMap(overviewQuery with { MaximumDepth = 8 });
        Assert.IsTrue(shallow.Graph.Nodes.Any(node => node.Id == Id(acquisitionStorage)));
        Assert.IsFalse(shallow.ExtensionProviders.ContainsKey(Id(acquisitionStorage)));
        var overview = await ReadMap(overviewQuery);
        Assert.AreEqual(new ResourceExtensionProvider("PostgreSQL structured storage", ExtensionProviderTarget.Type),
            overview.ExtensionProviders[Id(acquisitionStorage)].Single());
        Assert.IsFalse(overview.Graph.Nodes.Any(node => node.DisplayKind == "ExtensionRegistration"));

        foreach (var root in new Resource[] { agent, revision })
        {
            var focused = await Read(root, 6);
            Assert.IsTrue(focused.Nodes.Any(node => node.Identity.ResourceUid == storage.Uid));
            AssertAcquisitionStoragePath(focused.Edges);
            Assert.IsFalse(focused.Nodes.Any(node => node.Identity.ResourceUid == otherBinding.Uid));
            Assert.IsFalse(focused.Edges.Any(edge => edge.Kind == "knowledge-tool-offer"));
            var toolId = SystemGraphIds.Generation(fixture.Tool.Uid, fixture.Tool.Generation);
            var selected = focused.Edges.Where(edge => edge.Kind == "knowledge-tool-selection").ToArray();
            CollectionAssert.AreEquivalent(new[] { "city_content_lookup", "city_archive_lookup" }, selected.Select(edge => edge.Label).ToArray());
            Assert.IsTrue(selected.All(edge => edge.Source == Id(root) && edge.ViaNodeId == Id(binding) && edge.Target == toolId));
            var exploitations = focused.Edges.Where(edge => edge.Kind == SystemGraphRelationKinds.AgentKnowledgeExploitation).ToArray();
            Assert.IsTrue(exploitations.All(edge => edge.Source == Id(root) && edge.Target == Id(version)
                && edge.ViaNodeId == Id(binding) && edge.SelectedPublication == version.Version && edge.ExpectedHash == version.Digest));
            CollectionAssert.AreEquivalent(new[]
            {
                new SystemGraphRelationPath(toolId, declaredContent.Id, "city_content_lookup", "agent-knowledge-version"),
                new SystemGraphRelationPath(toolId, SystemGraphIds.KnowledgeUnit(version.Uid, archive.Uid), "city_archive_lookup", "agent-knowledge-version")
            }, exploitations.Select(edge => edge.Path).ToArray());
            Assert.IsFalse(focused.Edges.Any(edge => edge.Kind == "agent-knowledge-version"));
            Assert.IsTrue(focused.Edges.Any(edge => edge.Source == Id(root) && edge.Target == Id(profile)
                && edge.Kind == "agent-private-store-profile" && edge.Label == "memory"));

            var memoryTools = focused.Nodes.Where(node => node.PartKind == "PrivateMemoryTool").ToArray();
            CollectionAssert.AreEquivalent(new[] { "city_memory_recall", "city_memory_retain" }, memoryTools.Select(node => node.DisplayName).ToArray());
            foreach (var memoryTool in memoryTools)
            {
                Assert.AreEqual(profile.Uid, memoryTool.Identity.ResourceUid);
                Assert.IsTrue(focused.Edges.Any(edge => edge.Source == Id(root) && edge.Target == memoryTool.Id
                    && edge.Kind == "agent-private-memory-tool" && edge.ViaNodeId == Id(profile)));
                Assert.IsTrue(focused.Edges.Any(edge => edge.Source == memoryTool.Id && edge.Target == Id(profile)
                    && edge.Kind == "private-memory-tool-target" && edge.ExpectedHash == profile.Digest));
            }
        }

        var usages = await Read(knowledge, 3, "usages");
        Assert.IsTrue(usages.Nodes.Any(node => node.Id == Id(agent)));
        Assert.IsTrue(usages.Edges.Any(edge => edge.Source == Id(revision) && edge.Target == Id(version)
            && edge.Kind == SystemGraphRelationKinds.AgentKnowledgeExploitation));
        Assert.IsFalse(usages.Nodes.Any(node => node.Id == Id(stale)));
    }
}
