using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Moq;
using NativeGraph = Agentstration.ResourceGraph.ResourceGraph;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class PortableStorageManifestTests
{
    private const string Version = "1.0.0";
    private static readonly ResourceNamespace Publisher = new("provider");
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Guid.Parse("6bc21eda-e837-4652-9391-bad26add79aa"));
    private static readonly ScopedResourceAddress ServiceType = new(Scope, Publisher, ConnectedServiceResourceKinds.ConnectedServiceType, "client");
    private static readonly ScopedResourceAddress StorageType = new(Scope, Publisher, StorageResourceKinds.StorageType, "backend");
    private static readonly ScopedResourceAddress Service = new(Scope, Publisher, ConnectedServiceResourceKinds.ConnectedService, "client");
    private static readonly ScopedResourceAddress Storage = new(Scope, Publisher, StorageResourceKinds.Storage, "backend");
    private static readonly JsonElement EmptySchema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
    private static readonly string SchemaDigest = StorageDigests.Schema(EmptySchema);
    private static readonly ConnectedServiceTypeVersionDescriptor ServiceVersion = new(Version, SchemaDigest, EmptySchema, [],
        [new("token", ConnectedServiceValueType.Text, ConnectedServiceValueProtection.Secured)]);
    private static readonly StorageTypeVersionDescriptor StorageVersion = new()
    {
        Version = Version,
        SchemaDigest = SchemaDigest,
        ConfigurationSchema = EmptySchema,
        EnvelopeSchemaDigest = SchemaDigest,
        EnvelopeSchema = EmptySchema,
        RequiresConnectedService = true,
        Requirements = [new("token", true, ConnectedServiceValueType.Text, ConnectedServiceValueProtection.Secured)]
    };

    [TestMethod]
    public async Task VerifiedPortableConsumersDiscoverOnlyTheExactPublishedContractsInTheirScope()
    {
        var reader = Reader();
        var service = Read(reader, Service, ServiceDefinition());
        var storage = Read(reader, Storage, StorageDefinition());
        var graph = Graph();
        graph.Add(Service, service.Manifest.GetProperty("definition"));
        graph.Add(Storage, storage.Manifest.GetProperty("definition"));

        var plan = await graph.ResolveDependencyClosureAsync(TypeCatalogue());
        Assert.IsTrue(plan.IsComplete, string.Join(", ", plan.Validation.Issues.Select(issue => issue.Code)));
        CollectionAssert.AreEquivalent(new[] { ServiceType, StorageType, Service, Storage }, plan.Order.Select(node => node.Address).ToArray());
        Assert.AreEqual(Storage, plan.Order.Last().Address);
        Assert.AreEqual(Service, plan.Validation.Bindings.Single(binding => binding.Source == Storage && binding.Requirement == "connection").TargetAddress);
        Assert.AreEqual(StorageType, plan.Validation.Bindings.Single(binding => binding.Source == Storage && binding.Requirement == "type").TargetAddress);

        var changed = TypeCatalogue(StorageVersion with { Limits = new(2, 100, 100) });
        var stale = await graph.ResolveDependencyClosureAsync(changed);
        Assert.IsFalse(stale.IsComplete);
        Assert.IsTrue(stale.Validation.Issues.Any(issue => issue.Resource == Storage && issue.Code == "publication-contract-mismatch"));

        var outOfScope = Graph();
        outOfScope.Add(Service with { ScopeRef = ResourceScopeRef.Instance }, service.Manifest.GetProperty("definition"));
        outOfScope.Add(Storage, storage.Manifest.GetProperty("definition"));
        var refused = await outOfScope.ResolveDependencyClosureAsync(TypeCatalogue());
        Assert.IsTrue(refused.Validation.Issues.Any(issue => issue.Resource == Storage && issue.Requirement == "connection"));
    }

    [TestMethod]
    public async Task StorageConnectionSlotWritesOnlyAnExactReferenceAndKeepsTheOriginalManifest()
    {
        var reader = Reader();
        var definition = StorageDefinition();
        definition["connectedService"] = new JsonObject { ["binding"] = "connection" };
        var manifest = Read(reader, Storage, definition, [new()
        {
            Name = "connection", Kind = ResourceManifestBindingKind.Resource, TargetKind = ConnectedServiceResourceKinds.ConnectedService
        }]);
        var preparer = new ResourceManifestBindingPreparer(reader, new AuthorizedConnection());
        var pin = new ResourceManifestBindingReference(Scope, Publisher, Service.Kind, Service.Name);
        var bound = await preparer.PrepareAsync(manifest, Scope, null, [new("connection", new(Reference: pin))]);
        var selected = bound.Document.Definition.GetProperty("connectedService");
        Assert.AreEqual(Scope, ResourceGraphNativeReference.ReadPortableResource(selected, Service.Kind)?.Resource.ScopeRef);
        Assert.AreEqual(AuthorizedConnection.Uid, bound.Bindings.Single().Native!.Uid);
        Assert.AreEqual("connection", manifest.Manifest.GetProperty("definition").GetProperty("connectedService").GetProperty("binding").GetString());
        await Assert.ThrowsExactlyAsync<ResourceValidationException>(async () =>
            _ = await preparer.PrepareAsync(manifest, Scope, null, [new("connection", new(Reference: pin with { Name = "unavailable" }))]));
    }

    [TestMethod]
    public async Task BootstrapConvertsTheVerifiedPortableTypeToItsExactNativeRevision()
    {
        var resources = new Mock<IResourceStore>(MockBehavior.Strict);
        var native = new ConnectedServiceTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ServiceType.Kind,
            ScopeRef = Scope,
            Metadata = new() { Name = ServiceType.Name, Namespace = Publisher },
            Uid = Guid.Parse("983ec519-5a67-41fb-8d70-7ae5e25cbac4"),
            Generation = 3,
            Definition = new() { DisplayName = "Client type", PreferredVersion = Version, Versions = [ServiceVersion] }
        };
        resources.SetupSequence(store => store.GetExactAsync<ConnectedServiceTypeResource>(ServiceType, default))
            .ReturnsAsync(new StoredResource<ConnectedServiceTypeResource>(native, "first", DateTimeOffset.UnixEpoch))
            .ReturnsAsync(new StoredResource<ConnectedServiceTypeResource>(native with
            {
                Definition = native.Definition with { Versions = [ServiceVersion with { Exports = [] }] }
            }, "changed", DateTimeOffset.UnixEpoch));
        var types = new ConnectedServiceTypeManagementService(resources.Object, null!, null!, null!);
        var prepare = new BootstrapResourcePreparation(null!, null!, types, null!, null!, null!, null!, null!, null!);
        var reader = Reader();
        var manifest = Read(reader, Service, ServiceDefinition());
        var input = await new ResourceManifestBindingPreparer(reader).PrepareAsync(manifest, Scope, null, null);
        var operation = new BootstrapResourceOperationContext("portable", "", BootstrapProfileScope.Workspace,
            new(WorkspaceId: Scope.TargetId));
        var fingerprints = new List<string>();
        var finished = await prepare.PrepareAsync(input.Document, operation, new(), applying: true, [], fingerprints, default);
        var reference = finished.Document.Definition.GetProperty("type").Deserialize<ConnectedServiceTypeReference>(JsonSerializerOptions.Web)!;
        Assert.AreEqual(native.Uid, reference.TypeUid);
        Assert.AreEqual(Scope, reference.Type.ScopeRef);
        Assert.AreEqual(SchemaDigest, reference.SchemaDigest);
        Assert.AreEqual(1, fingerprints.Count);

        var stale = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            _ = await prepare.PrepareAsync(input.Document, operation, new(), applying: true, [], [], default));
        Assert.AreEqual("bootstrap_dependency_revision_changed", stale.Message);
        resources.Verify(store => store.GetExactAsync<ConnectedServiceTypeResource>(ServiceType, default), Times.Exactly(2));
        resources.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("missing contract")]
    [DataRow("physical identity in portable connection")]
    [DataRow("unconfirmed protected export")]
    [DataRow("duplicate requirement")]
    public void CatalogueRejectsIncompleteOrAmbiguousPortableStorage(string invalid)
    {
        var definition = StorageDefinition();
        switch (invalid)
        {
            case "missing contract": definition["type"]!["resourceRef"]!.AsObject().Remove("contractDigest"); break;
            case "physical identity in portable connection": definition["connectedService"]!["resourceRef"]!["uid"] = Guid.NewGuid().ToString(); break;
            case "unconfirmed protected export": definition["bindings"]![0]!["token"] = "literal"; break;
            case "duplicate requirement": definition["bindings"]!.AsArray().Add(definition["bindings"]![0]!.DeepClone()); break;
            default: throw new ArgumentOutOfRangeException(nameof(invalid));
        }
        Assert.ThrowsExactly<ResourceValidationException>(() => Read(Reader(), Storage, definition));
    }

    private static ResourceManifestCatalogReader Reader() =>
        new([new ConnectedServiceManifestDefinitionValidator(), new StorageManifestDefinitionValidator()]);

    private static NativeGraph Graph() => new([
        new ConnectedServiceResourceGraphFamily(), new ConnectedServiceTypeResourceGraphFamily(),
        new StorageResourceGraphFamily(), new StorageTypeResourceGraphFamily()
    ], _ => [Scope, ResourceScopeRef.Instance]);

    private static JsonObject ServiceDefinition() => JsonSerializer.SerializeToNode(new
    {
        displayName = "Client",
        type = PortableType(ServiceType, ConnectedServiceTypeResourceGraphFamily.PortablePin(ServiceVersion)),
        options = new { }
    }, JsonSerializerOptions.Web)!.AsObject();

    private static JsonObject StorageDefinition() => JsonSerializer.SerializeToNode(new
    {
        displayName = "Backend",
        type = PortableType(StorageType, StorageTypeResourceGraphFamily.PortablePin(StorageVersion)),
        connectedService = new { resourceRef = new { Service.Name, @namespace = Service.Namespace } },
        bindings = new[] { new { requirementId = "token", exportName = "token" } },
        configuration = new { },
        envelope = new { }
    }, JsonSerializerOptions.Web)!.AsObject();

    private static object PortableType(ScopedResourceAddress address, ResourceGraphTypePin pin) =>
        new { resourceRef = new { address.Name, @namespace = address.Namespace, version = Version, pin.SchemaDigest, pin.ContractDigest } };

    private static Catalogue TypeCatalogue(StorageTypeVersionDescriptor? storage = null) => new(new Dictionary<ScopedResourceAddress, JsonElement>
    {
        [ServiceType] = JsonSerializer.SerializeToElement(new ConnectedServiceTypeProperties
        { DisplayName = "Client type", PreferredVersion = Version, Versions = [ServiceVersion] }, JsonSerializerOptions.Web),
        [StorageType] = JsonSerializer.SerializeToElement(new StorageTypeProperties
        { DisplayName = "Backend type", PreferredVersion = Version, Versions = [storage ?? StorageVersion] }, JsonSerializerOptions.Web)
    });

    private static CatalogResourceManifest Read(ResourceManifestCatalogReader reader, ScopedResourceAddress target, JsonObject definition,
        ResourceManifestBindingSlot[]? bindings = null)
    {
        var manifest = new JsonObject
        {
            ["apiVersion"] = ResourceApiVersions.CoreV1,
            ["kind"] = target.Kind,
            ["metadata"] = new JsonObject { ["name"] = target.Name, ["namespace"] = target.Namespace.Value },
            ["definition"] = definition
        };
        if (bindings is not null) manifest["bindings"] = JsonSerializer.SerializeToNode(bindings, JsonSerializerOptions.Web);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        using var document = JsonDocument.Parse(bytes);
        var entry = new ResourceManifestCatalogEntry
        {
            Identity = new(target.Kind, target.Namespace, target.Name, Version),
            Path = target.Name + ".json",
            ContentDigest = ResourceManifestCatalogReader.Digest(bytes),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(document.RootElement)
        };
        return reader.ReadManifest(new(new("local", "provider"), ResourceManifestCatalogReader.Digest("fixture index"u8)), entry, bytes);
    }

    private sealed class Catalogue(IReadOnlyDictionary<ScopedResourceAddress, JsonElement> types) : IResourceGraphDependencyCatalog
    {
        public Task<ResourceGraphCatalogResolution> ResolveAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken)
        {
            var address = new ScopedResourceAddress(lookup.Reference.Resource.ScopeRef!.Value,
                lookup.Reference.Resource.Namespace!.Value, lookup.TargetKind, lookup.Reference.Resource.Name);
            return Task.FromResult(types.TryGetValue(address, out var type) && lookup.Reference.Version == Version
                ? new ResourceGraphCatalogResolution(ResourceGraphCatalogState.Declared, new(address, type, "verified fixture index"))
                : new ResourceGraphCatalogResolution(ResourceGraphCatalogState.Unavailable));
        }
    }

    private sealed class AuthorizedConnection : IResourceManifestBindingReferenceResolver
    {
        public static readonly Guid Uid = Guid.Parse("ca9089e8-615e-4d3e-8435-26701a4ee60d");

        public Task<ResourceIdentitySnapshot?> ResolveAsync(ScopedResourceAddress consumer, ResourceManifestBindingReference reference,
            CancellationToken cancellationToken) => Task.FromResult<ResourceIdentitySnapshot?>(consumer == Storage && reference.Address == Service
                ? new(Uid, Scope, Publisher, Service.Kind, Service.Name, 3, null, "revision") : null);
    }
}
