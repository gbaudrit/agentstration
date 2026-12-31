using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class EmbeddedTypeCatalogueTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;
    private static readonly ResourceNamespace Namespace = ResourceNamespace.Parse("provider");
    private static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new { type = "object" });

    [TestMethod]
    public async Task StorageCataloguePagesPastTypesWithoutListedVersionsAndProjectsAvailableVersionsAsync()
    {
        var type = StorageType("available");
        var retired = StorageType("retired");
        var lifecycle = Lifecycle(Target(type, ResourceLifecycleKinds.StorageTypeVersion, "2.0.0"),
            Target(retired, ResourceLifecycleKinds.StorageTypeVersion, "1.0.0"),
            Target(retired, ResourceLifecycleKinds.StorageTypeVersion, "2.0.0"),
            Target(retired, ResourceLifecycleKinds.StorageTypeVersion, "3.0.0"));
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        store.Setup(repository => repository.ListVisibleAsync<StorageTypeResource>(Owner, StorageResourceKinds.StorageType, 0, 200, default))
            .ReturnsAsync([Stored(retired), Stored(type)]);
        store.Setup(repository => repository.GetExactAsync<StorageTypeResource>(Address(type), default)).ReturnsAsync(Stored(type));
        var availability = new Mock<IStorageTypeAvailabilityProvider>();
        availability.Setup(provider => provider.IsAvailableAsync(It.IsAny<StorageTypeResource>(), It.IsAny<StorageTypeVersionDescriptor>(), default)).ReturnsAsync(true);
        var context = new Mock<ICurrentRequestContext>();
        context.SetupGet(request => request.AccessMode).Returns(ControlPlaneAccessMode.Instance);
        var access = new Mock<IResourceAccessPolicyService>();
        access.Setup(policy => policy.EvaluateAsync(It.IsAny<ResourceAccessIdentity>(), Owner, ResourceAccessAction.Use, default))
            .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
        var service = new StorageTypeManagementService(store.Object, null!, null!, null!, availability.Object, null!, access.Object, context.Object, lifecycle);

        var discovered = (await service.ListAsync(Owner, 0, 1, default)).Single().Value;
        Assert.AreEqual(type.Uid, discovered.Uid);
        Assert.AreEqual("3.0.0", discovered.Definition.PreferredVersion);
        CollectionAssert.AreEqual(new[] { "1.0.0", "3.0.0" }, discovered.ObservedVersions.Select(version => version.Version).ToArray());
        Assert.IsTrue(discovered.Definition.Versions[0].Deprecated);
        availability.Verify(provider => provider.IsAvailableAsync(It.IsAny<StorageTypeResource>(),
            It.Is<StorageTypeVersionDescriptor>(version => version.Version == "2.0.0"), default), Times.Never);

        var exact = (await service.GetExactAsync(Owner, Namespace, type.Name, default))!.Value;
        Assert.AreSame(type.Definition, exact.Definition);
        Assert.AreEqual("2.0.0", exact.Definition.PreferredVersion);
        Assert.HasCount(3, exact.ObservedVersions);
    }

    [TestMethod]
    public async Task ConnectedServiceTypeAndOperationTypeDiscoveryUseIndependentExactPublicationKeysAsync()
    {
        var uid = Guid.NewGuid();
        const string name = "account";
        var type = new ConnectedServiceTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedServiceType,
            Uid = uid,
            ScopeRef = Owner,
            Metadata = new() { Name = name, Namespace = Namespace },
            Definition = new()
            {
                DisplayName = name,
                PreferredVersion = "2.0.0",
                Versions =
                [new("1.0.0", "digest", Schema, [], [], Deprecated: true), new("2.0.0", "digest", Schema, [], [])]
            }
        };
        var operation = new ConnectedServiceOperationTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedServiceOperationType,
            Uid = uid,
            ScopeRef = Owner,
            Metadata = new() { Name = name, Namespace = Namespace },
            Definition = new()
            {
                DisplayName = name,
                PreferredVersion = "2.0.0",
                Versions =
                [new("1.0.0", "digest", Schema, ConnectedServiceOperationInteraction.RequestResponse, new("read", "1.0.0"), Deprecated: true),
                 new("2.0.0", "digest", Schema, ConnectedServiceOperationInteraction.RequestResponse, new("read", "1.0.0"))]
            }
        };
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        Prepare(store, type);
        Prepare(store, operation);
        var lifecycle = Lifecycle(Target(type, ResourceLifecycleKinds.ConnectedServiceTypeVersion, "2.0.0"),
            Target(operation, ResourceLifecycleKinds.ConnectedServiceOperationTypeVersion, "1.0.0"));
        var types = new ConnectedServiceTypeManagementService(store.Object, null!, null!, null!, lifecycle);
        var operations = new ConnectedServiceOperationTypeManagementService(store.Object, null!, null!, null!, lifecycle);

        var discoveredType = (await types.ListAsync(default)).Single().Value;
        Assert.AreEqual("1.0.0", discoveredType.Definition.PreferredVersion);
        Assert.IsTrue(discoveredType.Definition.Versions.Single().Deprecated);
        var discoveredOperation = (await operations.ListAsync(default)).Single().Value;
        Assert.AreEqual("2.0.0", discoveredOperation.Definition.PreferredVersion);
        Assert.AreEqual("2.0.0", discoveredOperation.Definition.Versions.Single().Version);
        Assert.AreSame(type, (await types.GetExactAsync(Owner, Namespace, name, default))!.Value);
        Assert.AreSame(operation, (await operations.GetExactAsync(Owner, Namespace, name, default))!.Value);
    }

    private static StorageTypeResource StorageType(string name) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = StorageResourceKinds.StorageType,
        Uid = Guid.NewGuid(),
        ScopeRef = Owner,
        Metadata = new() { Name = name, Namespace = Namespace },
        Definition = new() { DisplayName = name, PreferredVersion = "2.0.0", Versions = [Version("1.0.0") with { Deprecated = true }, Version("2.0.0"), Version("3.0.0")] }
    };

    private static StorageTypeVersionDescriptor Version(string version) => new()
    {
        Version = version,
        ConfigurationSchema = Schema,
        SchemaDigest = "digest",
        EnvelopeSchema = Schema,
        EnvelopeSchemaDigest = "digest"
    };

    private static IResourceLifecycleStore Lifecycle(params ResourceLifecycleTarget[] hidden)
    {
        var state = new Mock<IResourceLifecycleStore>(MockBehavior.Strict);
        state.Setup(repository => repository.FindUnlistedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), default)).ReturnsAsync(new HashSet<Guid>());
        state.Setup(repository => repository.FindUnlistedTargetsAsync(It.IsAny<IReadOnlyCollection<ResourceLifecycleTarget>>(), default))
            .ReturnsAsync((IReadOnlyCollection<ResourceLifecycleTarget> candidates, CancellationToken _) => candidates.Intersect(hidden).ToHashSet());
        return state.Object;
    }

    private static void Prepare<T>(Mock<IResourceStore> store, T resource) where T : Resource
    {
        store.Setup(repository => repository.ListAllAsync<T>(resource.Kind, default)).ReturnsAsync([Stored(resource)]);
        store.Setup(repository => repository.GetExactAsync<T>(Address(resource), default)).ReturnsAsync(Stored(resource));
    }

    private static StoredResource<T> Stored<T>(T resource) where T : Resource => new(resource, "etag", DateTimeOffset.UnixEpoch);

    private static ResourceLifecycleTarget Target(Resource resource, string kind, string version) =>
        new(resource.Uid, Address(resource) with { Kind = kind }, version);

    private static ScopedResourceAddress Address(Resource resource) => new(Owner, Namespace, resource.Kind, resource.Name);
}
