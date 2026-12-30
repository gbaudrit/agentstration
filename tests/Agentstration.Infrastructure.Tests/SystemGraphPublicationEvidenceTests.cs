using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task SnapshotUsesTheRecordedExportMappingAndNeverRebindsARecreatedService()
    {
        var fixture = new Fixture();
        using var request = fixture.Push();
        var scope = fixture.Source.ScopeRef!.Value;
        var store = fixture.Store;
        var dataset = new DatasetOperationFixture(store, fixture.Context, scope, fixture.Clock);
        var service = (await store.ListExactAsync<ConnectedServiceResource>(
            scope, ConnectedServiceResourceKinds.ConnectedService, 0, 2, default)).Single().Value;
        var serviceType = (await store.ListExactAsync<ConnectedServiceTypeResource>(
            scope, ConnectedServiceResourceKinds.ConnectedServiceType, 0, 2, default)).Single().Value;
        var export = new ConnectedServiceExportDescriptor("account", ConnectedServiceValueType.Text, ConnectedServiceValueProtection.Standard);
        var publishedType = serviceType.Definition.Versions.Single() with { Exports = [export] };
        store.Add(serviceType with { Definition = serviceType.Definition with { Versions = [publishedType] } });
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        var version = new StorageTypeVersionDescriptor
        {
            Version = "1.0.0",
            ConfigurationSchema = schema,
            SchemaDigest = StorageDigests.Schema(schema),
            EnvelopeSchema = schema,
            EnvelopeSchemaDigest = StorageDigests.Schema(schema),
            RequiresConnectedService = true,
            Requirements = [new("tenant", true, export.Type, export.Protection)]
        };
        var type = new StorageTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.StorageType,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "remote" },
            Definition = new() { DisplayName = "Remote", PreferredVersion = version.Version, Versions = [version] }
        };
        store.Add(type);
        var artifact = fixture.Snapshot.Artifacts.Single();
        var output = artifact.Content!;
        var definition = new StorageProperties
        {
            DisplayName = "Output",
            Type = new()
            {
                Type = new(type.Name, scope),
                TypeUid = type.Uid,
                Version = version.Version,
                SchemaDigest = version.SchemaDigest,
                ContractDigest = version.ContractDigest
            },
            ConnectedService = new() { Service = new(service.Address, scope), ServiceUid = service.Uid, Generation = service.Generation },
            ConnectedServiceType = service.Definition.Type,
            Bindings = [new("tenant", export)],
            Configuration = JsonSerializer.SerializeToElement(new { }),
            Envelope = JsonSerializer.SerializeToElement(new { })
        };
        var storage = output.Target.Storage with { BindingDigest = StorageDigests.Binding(definition) };
        var storageResource = new StorageResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            ScopeRef = scope,
            Uid = storage.StorageUid,
            Generation = storage.Generation,
            Metadata = new() { Name = storage.Storage.Name },
            Definition = definition
        };
        store.Add(storageResource);
        // Seed the immutable receipt at the same persistence boundary as the other Snapshot metadata tests.
        var mapping = StorageDigests.Schema(JsonSerializer.SerializeToElement(definition.Bindings));
        var receipt = output with
        {
            Target = output.Target with { Storage = storage },
            Binding = new(definition.Type, definition.ConnectedService, definition.ConnectedServiceType, mapping, "capability", "asc.document-publication/1")
        };
        fixture.Store.Add(fixture.Snapshot with { Artifacts = [artifact with { Content = receipt }] });
        var catalog = CatalogFor(service);
        var storageGraph = await new StorageSystemGraphContributor(store, catalog).ReadAsync(scope, default).ToArrayAsync();
        var serviceGraph = await new ConnectedServiceSystemGraphContributor(store, catalog).ReadAsync(scope, default).ToArrayAsync();
        var typeId = SystemGraphIds.Publication(type.Uid, version.Version);
        var serviceTypeId = SystemGraphIds.Publication(serviceType.Uid, publishedType.Version);
        Assert.AreEqual(version.ContractDigest, storageGraph.SelectMany(item => item.Nodes).Single(node => node.Id == typeId).Evidence!.ContractHash);
        Assert.AreEqual(publishedType.SchemaDigest, serviceGraph.SelectMany(item => item.Nodes).Single(node => node.Id == serviceTypeId).Evidence!.ContractHash);

        var snapshot = await SnapshotAsync(catalog);
        var pin = snapshot.Relations.Single(edge => edge.SourceField == "artifacts.binding.storageType");
        Assert.AreEqual(typeId, pin.Target);
        var observedContractDigest = pin.ExpectedHash;
        Assert.AreEqual(version.ContractDigest, observedContractDigest);
        Assert.AreEqual(mapping, pin.BindingHash);
        Assert.AreEqual(storage.BindingDigest, snapshot.Relations.Single(edge => edge.SourceField == "artifacts.storage").BindingHash);
        Assert.AreEqual(serviceTypeId, snapshot.Relations.Single(edge => edge.SourceField == "artifacts.binding.connectedServiceType").Target);
        Assert.AreEqual(SystemGraphIds.Generation(service.Uid, service.Generation),
            snapshot.Relations.Single(edge => edge.SourceField == "artifacts.binding.connectedService").Target);

        var replacement = service with { Uid = Guid.NewGuid() };
        store.Add(replacement);
        var rebuilt = await SnapshotAsync(CatalogFor(replacement));
        Assert.IsFalse(rebuilt.Relations.Any(edge => edge.SourceField == "artifacts.binding.connectedService"));
        Assert.AreEqual(pin, rebuilt.Relations.Single(edge => edge.SourceField == "artifacts.binding.storageType"));
        Assert.IsEmpty(fixture.Publications.Reads);

        async Task<SystemGraphContribution> SnapshotAsync(IResourceIdentityCatalog identities) => (await new KnowledgeSystemGraphContributor(store, identities)
            .ReadAsync(scope, default).ToArrayAsync()).Single(item => item.BindingOwnerNodeId ==
                SystemGraphIds.Publication(fixture.Source.Uid, fixture.Snapshot.Name));

        IResourceIdentityCatalog CatalogFor(ConnectedServiceResource current) => PublicationCatalog(
            Identity(storageResource), Identity(type), Identity(serviceType), Identity(current), Identity(dataset.OperationType));

        ResourceIdentitySnapshot Identity(Resource value) =>
            new(value.Uid, scope, value.Namespace, value.Kind, value.Name, value.Generation, null, "etag");
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DataSourceProfilePublicationRetainsItsToolAndProviderGenerations()
    {
        var fixture = new DataSourceAcquisitionFixture();
        var scope = fixture.Owner;
        var ns = fixture.Source.Namespace;
        var tool = new ResolvedDataSourceToolBinding
        {
            BindingName = "read",
            Capability = "fetch",
            ExternalToolId = "read",
            ToolScopeRef = scope,
            ToolName = "source-reader",
            ToolNamespace = ns,
            ToolUid = Guid.NewGuid(),
            ToolGeneration = 3,
            ProviderScopeRef = scope,
            ProviderName = "source-provider",
            ProviderNamespace = ns,
            ProviderUid = Guid.NewGuid(),
            ProviderGeneration = 5
        };
        var revision = new DataSourceProfileRevisionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceProfileRevision,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "feed-revision" },
            ProfileUid = Guid.NewGuid(),
            ProfileName = "feed",
            ProfileGeneration = 4,
            Version = "1.0.0",
            DefinitionHash = "definition",
            DependencyHash = "dependencies",
            PublishedAt = DateTimeOffset.UnixEpoch,
            PublishedBy = fixture.Caller.PrincipalId,
            Definition = new()
            {
                DisplayName = "Feed",
                AcquisitionFlow = new() { Name = "acquire" },
                ToolBindings = [new() { Name = tool.BindingName, Capability = tool.Capability, Tool = new(tool.ToolName, scope) }]
            },
            AcquisitionFlow = new("acquire", ns, "1.0.0", false, null, null, DataSourceFlowContracts.Acquisition, "flow-hash"),
            ToolBindings = [tool]
        };
        fixture.Store.Add(revision);
        fixture.Store.Add(fixture.Source with
        {
            ProfileUid = revision.ProfileUid,
            Definition = fixture.Source.Definition with { Profile = new(revision.ProfileName, scope) }
        });
        var catalog = PublicationCatalog(
            new(revision.ProfileUid, scope, ns, DataSourceResourceKinds.DataSourceProfile, revision.ProfileName, 6, null, "etag"),
            new(tool.ToolUid, scope, ns, ToolResourceKinds.Tool, tool.ToolName, 7, null, "etag"),
            new(tool.ProviderUid, scope, ns, ToolResourceKinds.ToolProvider, tool.ProviderName, 8, null, "etag"));
        var graph = await new DataSourceSystemGraphContributor(fixture.Store, catalog, null!).ReadAsync(scope, default).ToArrayAsync();
        var id = SystemGraphIds.Publication(revision.ProfileUid, revision.Version);
        var publication = graph.Single(item => item.BindingOwnerNodeId == id);
        var evidence = publication.Nodes.Single(node => node.Id == id).Evidence!;
        Assert.AreEqual(revision.Uid, evidence.PublicationUid);
        Assert.AreEqual(revision.ProfileGeneration, evidence.Generation);
        Assert.AreEqual(revision.DefinitionHash, evidence.Hash);
        Assert.AreEqual(revision.DependencyHash, evidence.ContractHash);
        Assert.AreEqual(SystemGraphIds.Generation(tool.ToolUid, tool.ToolGeneration),
            publication.Relations.Single(edge => edge.SourceField == "toolBindings[read].tool").Target);
        Assert.AreEqual(SystemGraphIds.Generation(tool.ProviderUid, tool.ProviderGeneration),
            publication.Relations.Single(edge => edge.SourceField == "toolBindings[read].provider").Target);
        Assert.AreEqual(new SystemGraphRelation(SystemGraphIds.Definition(fixture.Source.Uid), SystemGraphIds.Definition(revision.ProfileUid),
            "dynamic-dependency", "definition.profile", "family-selected-profile"),
            graph.SelectMany(item => item.Relations).Single(edge => edge.SourceField == "definition.profile"));
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false, "recorded-dependency-review", "tool_set_member_provider_unavailable")]
    [DataRow(true, "generation-drift", "tool_set_member_provider_stale")]
    public async Task DisabledProviderOnlyReportsGenerationDriftWhenTheToolSetPinDiffers(
        bool advanceGeneration, string expectedAssessment, string expectedRouteError)
    {
        var fixture = new DataSourceAcquisitionFixture();
        var store = fixture.Store;
        var scope = fixture.Owner;
        var clock = new HistoryClock();
        var provider = new ToolProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolProvider,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Metadata = new() { Name = "reader" },
            Definition = new() { DisplayName = "Reader", ProviderType = ToolProviderType.Mcp, Mcp = new() { Internal = true }, Enabled = false }
        };
        var tool = new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.Tool,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Metadata = new() { Name = "read" },
            Definition = new()
            {
                DisplayName = "Read",
                ExternalId = "read",
                Provider = new(provider.Name, scope),
                Schema = new() { Input = JsonSerializer.SerializeToElement(new { type = "object" }) },
                Discovery = new() { Available = true, FirstSeenAt = clock.Now, LastSeenAt = clock.Now }
            }
        };
        var set = new ToolSetResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolSet,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Metadata = new() { Name = "readers" },
            Definition = new()
            {
                DisplayName = "Readers",
                Members = [new() { Tool = new(tool.Name, scope), Capability = "read", Route = "read" }]
            }
        };
        store.Add(provider);
        store.Add(tool);
        store.Add(set);
        var scopes = new Mock<IResourceScopeResolver>(MockBehavior.Strict);
        scopes.Setup(port => port.ResolveAsync(scope, default))
            .ReturnsAsync(new ResolvedResourceScope(new(1, scope, scope.Kind, scope.TargetKey, null), []));
        var references = new ResourceReferenceResolver(store, scopes.Object);
        var writes = new Mock<IResourceScopeOperations>(MockBehavior.Strict);
        writes.Setup(port => port.WriteAsync(set, scope, AuthorizationPermissions.ResourcesWrite,
            It.IsAny<Func<CancellationToken, Task<StoredResource<ToolSetVersionResource>>>>(), default))
            .Returns((Resource _, ResourceScopeRef _, string _, Func<CancellationToken, Task<StoredResource<ToolSetVersionResource>>> write,
                CancellationToken token) => write(token));
        var sets = new ToolSetService(store, references, writes.Object, new Audit(), clock);
        var publication = (await sets.PublishExactAsync(scope, set.Namespace, set.Name, set.Definition.Version, default)).Value;
        var member = publication.Members.Single();
        Assert.AreEqual(provider.Uid, member.ProviderUid);
        Assert.AreEqual(provider.Generation, member.ProviderGeneration);

        if (advanceGeneration)
        {
            provider = provider with
            {
                Generation = provider.Generation + 1,
                Definition = provider.Definition with { DisplayName = "Updated reader" }
            };
            store.Add(provider);
        }
        var error = await Assert.ThrowsExactlyAsync<ToolSetValidationException>(() =>
            sets.ResolveRouteExactAsync(scope, set.Namespace, set.Name, publication.Version, member.Capability, member.Route, default));
        Assert.AreEqual(expectedRouteError, error.Code);

        var context = new SystemGraphReadContext("fixture", [scope]);
        var access = new Mock<ISystemGraphAuthorization>(MockBehavior.Strict);
        access.Setup(port => port.GetContextAsync(default)).ReturnsAsync(context);
        access.Setup(port => port.EvaluateAsync(It.IsAny<SystemGraphIdentity>(), context, default)).ReturnsAsync(new SystemGraphAccess(true, true));
        var catalog = PublicationCatalog(Identity(provider), Identity(tool));
        var graph = new SystemGraphQueryService([new ToolSystemGraphContributor(store, catalog, references)], access.Object, clock);
        var root = SystemGraphIds.Definition(provider.Uid);
        var pin = SystemGraphIds.Generation(member.ProviderUid, member.ProviderGeneration);
        var impact = await graph.AnalyzeAsync(new(root), default);
        var evidence = impact.Nodes.Single(node => node.Id == root).Evidence!;
        Assert.IsFalse(evidence.Enabled);
        Assert.AreEqual(provider.Generation, evidence.Generation);
        Assert.AreEqual(expectedAssessment, impact.Paths.Single(path => path.Nodes[^1] == pin).Assessment);
        var consumer = impact.Paths.Single(path => path.Nodes[^1] == SystemGraphIds.Publication(set.Uid, publication.Version));
        Assert.AreEqual(pin, consumer.Relations[^1].Target);
        Assert.AreEqual("members[read].provider", consumer.Relations[^1].SourceField);

        ResourceIdentitySnapshot Identity(Resource value) =>
            new(value.Uid, scope, value.Namespace, value.Kind, value.Name, value.Generation, null, "etag");
    }

    private static IResourceIdentityCatalog PublicationCatalog(params ResourceIdentitySnapshot[] current)
    {
        var catalog = new Mock<IResourceIdentityCatalog>(MockBehavior.Strict);
        catalog.Setup(port => port.GetIdentityByUidAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid uid, CancellationToken _) => Task.FromResult(current.SingleOrDefault(item => item.Uid == uid)));
        return catalog.Object;
    }
}
