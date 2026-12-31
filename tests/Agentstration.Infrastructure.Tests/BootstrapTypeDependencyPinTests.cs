using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Hosting;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapTypeDependencyPinTests
{
    private const string ConnectedTypeKind = ConnectedServiceResourceKinds.ConnectedServiceType;
    private const string StorageTypeKind = StorageResourceKinds.StorageType;
    private const string Version = "1.0.0";
    private static readonly ResourceScopeRef Workspace = ResourceScopeRef.Workspace(Guid.Parse("d1ea994b-9488-4b24-b924-a0b42b416aa5"));
    private static readonly ResourceNamespace Publisher = new("agentstration.extensions.hindsight");
    private static readonly ScopedResourceAddress ConnectedType = new(ResourceScopeRef.Instance, Publisher, ConnectedTypeKind, "hindsight");
    private static readonly ScopedResourceAddress StorageType = new(ResourceScopeRef.Instance, Publisher, StorageTypeKind, "hindsight");

    [TestMethod]
    [DataRow("valid", null)]
    [DataRow("connected schema", ConnectedTypeKind)]
    [DataRow("connected owner", ConnectedTypeKind)]
    [DataRow("storage schema", StorageTypeKind)]
    [DataRow("storage contract", StorageTypeKind)]
    [DataRow("storage uid", StorageTypeKind)]
    [DataRow("storage version", StorageTypeKind)]
    [DataRow("storage use policy", StorageTypeKind)]
    [DataRow("storage access denied", StorageTypeKind)]
    public async Task GraphBorrowsOnlyExactAuthorizedNativeTypePins(string change, string? refused)
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        var schemaDigest = StorageDigests.Schema(schema);
        var storedVersion = new StorageTypeVersionDescriptor
        {
            Version = Version,
            ConfigurationSchema = schema,
            SchemaDigest = schemaDigest,
            EnvelopeSchema = schema,
            EnvelopeSchemaDigest = schemaDigest
        };
        var allowed = new DescendantUsePolicy { Grants = [new(Workspace)] };
        var connected = new ConnectedServiceTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedTypeKind,
            ScopeRef = ConnectedType.ScopeRef,
            Metadata = new() { Name = ConnectedType.Name, Namespace = Publisher },
            Uid = Guid.Parse("ebffd202-91bd-4c8f-a476-cefce4fde0ef"),
            Generation = 3,
            Definition = new()
            {
                DisplayName = "Hindsight service",
                PreferredVersion = Version,
                Versions = [new(Version, schemaDigest, schema, [], [])],
                UsePolicy = allowed
            }
        };
        var storage = new StorageTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageTypeKind,
            ScopeRef = StorageType.ScopeRef,
            Metadata = new() { Name = StorageType.Name, Namespace = Publisher },
            Uid = Guid.Parse("568b9fb0-9373-4ee3-bf31-bd8952682eef"),
            Generation = 5,
            Definition = new()
            {
                DisplayName = "Hindsight storage",
                PreferredVersion = Version,
                Versions = [storedVersion],
                UsePolicy = change == "storage use policy" ? new() : allowed
            }
        };
        var graphScopes = new Mock<IResourceScopeResolver>(MockBehavior.Strict);
        var instance = new ResourceScope(1, ResourceScopeRef.Instance, ResourceScopeKind.Instance, "instance", null);
        graphScopes.Setup(resolver => resolver.ResolveAsync(ResourceScopeRef.Instance, default)).ReturnsAsync(new ResolvedResourceScope(instance, []));
        graphScopes.Setup(resolver => resolver.ResolveAsync(Workspace, default)).ReturnsAsync(new ResolvedResourceScope(
            new(2, Workspace, ResourceScopeKind.Workspace, Workspace.TargetId!.Value.ToString("D"), instance.Id), [instance]));
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        store.Setup(resources => resources.GetExactAsync<ConnectedServiceTypeResource>(ConnectedType, default))
            .ReturnsAsync(new StoredResource<ConnectedServiceTypeResource>(connected, "connected-etag", DateTimeOffset.UnixEpoch));
        store.Setup(resources => resources.GetExactAsync<StorageTypeResource>(StorageType, default))
            .ReturnsAsync(new StoredResource<StorageTypeResource>(storage, "storage-etag", DateTimeOffset.UnixEpoch));
        var access = new Mock<IResourceAccessPolicyService>(MockBehavior.Strict);
        access.Setup(policies => policies.EvaluateReadOnlyAsync(new(connected.Uid, ConnectedType.ScopeRef, Publisher, ConnectedTypeKind, connected.Generation),
            Workspace, ResourceAccessAction.Use, default)).ReturnsAsync(new ResourceAccessDecision(true, "allowed"));
        access.Setup(policies => policies.EvaluateReadOnlyAsync(new(storage.Uid, StorageType.ScopeRef, Publisher, StorageTypeKind, storage.Generation),
            Workspace, ResourceAccessAction.Use, default)).ReturnsAsync(new ResourceAccessDecision(change != "storage access denied", "policy"));
        var existing = new BootstrapExistingDependencyResolver(store.Object, access.Object, new(graphScopes.Object),
            Mock.Of<IResourceManifestBindingReferenceResolver>(MockBehavior.Strict), Mock.Of<IAgentResourceQueries>(MockBehavior.Strict));

        var serviceReference = new ConnectedServiceTypeReference
        {
            Type = new(ConnectedType.Name, change == "connected owner" ? null : ConnectedType.ScopeRef, Publisher),
            TypeUid = connected.Uid,
            Version = Version,
            SchemaDigest = change == "connected schema" ? "sha256:stale" : schemaDigest
        };
        var storageReference = new StorageTypeReference
        {
            Type = new(StorageType.Name, StorageType.ScopeRef, Publisher),
            TypeUid = change == "storage uid" ? connected.Uid : storage.Uid,
            Version = change == "storage version" ? "2.0.0" : Version,
            SchemaDigest = change == "storage schema" ? "sha256:stale" : schemaDigest,
            ContractDigest = change == "storage contract" ? "sha256:stale" : storedVersion.ContractDigest
        };
        BootstrapResourceSource[] units =
        [
            Unit(ConnectedServiceResourceKinds.ConnectedService, "service", serviceReference),
            Unit(StorageResourceKinds.Storage, "storage", storageReference)
        ];
        var profile = new LoadedBootstrapProfile(new("hindsight", "Hindsight", null, BootstrapProfileScope.Workspace, 0, units.Length, "fixture", []),
            string.Empty, units);
        var catalogue = new BootstrapPinnedDependencyCatalog(Workspace, [],
            new Dictionary<BootstrapCatalogUnitPin, IReadOnlyList<ResourceManifestBindingSelection>>(),
            new HashSet<ScopedResourceAddress>(), (_, _, _) => throw new AssertFailedException("A physical pin may not load a catalogue unit."),
            new(new ResourceManifestCatalogReader()), _ => { },
            findPolicyUnit: (_, _, _) => throw new AssertFailedException("A physical pin may not discover a substitute."));

        var result = await new BootstrapCompositionDependencyPlanner(graphScopes.Object, existing).ResolveAsync(Workspace, [profile], catalogue, default);

        Assert.AreEqual(refused is null, result.IsComplete);
        Assert.IsEmpty(result.Discovered);
        if (refused is not null)
        {
            var issue = result.Issues.Single();
            Assert.AreEqual("reference-unavailable", issue.Code);
            Assert.AreEqual(refused, issue.TargetKind);
            Assert.AreEqual("definition.type", issue.SourceField);
        }
        var evidence = result.Edges.Where(edge => edge.State == "Persisted").ToDictionary(edge => edge.TargetAddress!.Value, edge => edge.Revision);
        if (refused != ConnectedTypeKind)
            Assert.AreEqual(new BootstrapCompositionDependencyRevision(connected.Uid, connected.Generation, "connected-etag", Version), evidence[ConnectedType]);
        if (refused != StorageTypeKind)
            Assert.AreEqual(new BootstrapCompositionDependencyRevision(storage.Uid, storage.Generation, "storage-etag", Version), evidence[StorageType]);
        Assert.HasCount(refused is null ? 2 : 1, evidence);
        store.Verify(resources => resources.GetExactAsync<ConnectedServiceTypeResource>(ConnectedType, default),
            change == "connected owner" ? Times.Never() : Times.Once());
        store.Verify(resources => resources.GetExactAsync<StorageTypeResource>(StorageType, default), Times.Once());
        store.VerifyNoOtherCalls();

        if (refused is null)
        {
            foreach (var (address, revision) in evidence)
            {
                var retained = await existing.ResolveAsync(new(new(Workspace, Publisher, address.Kind, address.Name), address.Kind,
                    new(new(address.Name, address.ScopeRef, Publisher), revision!.Version), [address.ScopeRef]), default);
                Assert.AreEqual(revision, new BootstrapCompositionDependencyRevision(retained!.Evidence.Uid, retained.Evidence.Generation,
                    retained.Evidence.ETag, retained.Evidence.Version));
            }
        }
    }

    private static BootstrapResourceSource Unit<T>(string kind, string name, T type) => new(new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = kind,
        Metadata = new() { Name = name },
        Definition = JsonSerializer.SerializeToElement(new { type }, JsonSerializerOptions.Web)
    }, name + ".json");
}
