using System.Text.Json;
using Agentstration.Aep.Abstractions;

namespace Agentstration.Aep.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class StoreTypeDescriptorTests
{
    private static readonly JsonElement EmptySchema = JsonSerializer.SerializeToElement(new { type = "object" });
    private static readonly AepStorageTypeVersion Storage = new("2.0.0", AepSchemaDigest.Compute(EmptySchema), EmptySchema,
        AepSchemaDigest.Compute(EmptySchema), EmptySchema, false, [], new(false, false, false, false), new(1, 1, 1), null);
    private static readonly AepStorageTypePin StoragePin = new("backend", Storage.Version, AepStorageProtocol.Digest(Storage));
    private static readonly AepStorageOperationBinding Ensure = Operation("store.ensure", "ensure");
    private static readonly AepStorageOperationBinding Inspect = Operation("store.inspect", "inspect");
    private static readonly AepStorageOperationBinding Read = Operation("read_text", "read");

    [TestMethod]
    public void NativeOnlyStorageHasNoAscMappingAndNoProvisioningProfile()
    {
        var backend = Storage with { NativeOperations = [Operation("discover", "discover")] };
        var manifest = Manifest(backend);
        Assert.IsEmpty(AepDescriptorValidator.Validate(manifest));
        Assert.IsNull(manifest.Contributions.StorageTypes!.Single().Versions.Single().Asc);
        Assert.IsEmpty(manifest.Contributions.StoreTypes!);
    }

    [TestMethod]
    public void CompatibleStoreTypesKeepExactVersionsAndIndependentCapabilities()
    {
        var minimal = TypeVersion([Profile(AepStoreTypeProtocol.LifecycleProfile, "1.0.0", Ensure)]);
        var combined = TypeVersion([
            Profile(AepStoreTypeProtocol.LifecycleProfile, "1.0.0", Ensure),
            Profile(AepStoreTypeProtocol.LifecycleProfile, "1.1.0", Ensure, Inspect),
            Profile("asc.content/1", "1.0.0", Read)
        ]);
        var manifest = Manifest(Storage, Type("minimal", minimal), Type("combined", combined));
        var json = JsonSerializer.Serialize(manifest, AepProtocol.JsonOptions);
        var copy = JsonSerializer.Deserialize<AepManifest>(json, AepProtocol.JsonOptions)!;
        Assert.IsEmpty(AepDescriptorValidator.Validate(copy));
        var types = copy.Contributions.StoreTypes!;
        var resolved = types.Single(type => type.Id == "combined").Versions.Single();
        Assert.AreEqual(AepStoreTypeProtocol.Digest(combined), AepStoreTypeProtocol.Digest(resolved));
        Assert.IsTrue(resolved.Supports(StoragePin));
        Assert.IsFalse(resolved.Supports(StoragePin with { Digest = "sha256:different" }));
        Assert.IsNull(resolved.FindOperation(AepStoreTypeProtocol.LifecycleProfile, "1.0.0", Inspect.Operation));
        Assert.IsNotNull(resolved.FindOperation(AepStoreTypeProtocol.LifecycleProfile, "1.1.0", Inspect.Operation));
        Assert.IsNull(types.Single(type => type.Id == "minimal").Versions.Single()
            .FindOperation("asc.content/1", "1.0.0", Read.Operation));
    }

    [TestMethod]
    public void StoreTypePublicationKeepsBackendAndSiblingLimitsAndGuaranteesIndependent()
    {
        const string lifecycle = AepStoreTypeProtocol.LifecycleProfile;
        var small = TypeVersion([Profile(lifecycle, "1.0.0", Ensure with { MaximumArgumentBytes = 512 })]);
        var delete = Operation("store.delete", "remove") with { DeletionGuarantee = AepStoreDeletionGuarantee.ActiveData };
        var managed = TypeVersion([Profile(lifecycle, "1.0.0", Operation("store.ensure", "prepare"), delete)]);
        var original = Manifest(Storage, Type("small", small), Type("managed", managed));
        Assert.IsEmpty(AepDescriptorValidator.Validate(original));

        var next = managed with
        {
            Version = "4.0.0",
            Profiles = [Profile(lifecycle, "1.0.0",
            Operation("store.ensure", "prepare_v4"), delete)]
        };
        var revised = Manifest(Storage, Type("small", small), Type("managed", next) with { Versions = [managed, next] });
        var copy = JsonSerializer.Deserialize<AepManifest>(JsonSerializer.Serialize(revised, AepProtocol.JsonOptions), AepProtocol.JsonOptions)!;
        Assert.IsEmpty(AepDescriptorValidator.Validate(copy));
        Assert.AreEqual(AepStorageProtocol.Digest(original.Contributions.StorageTypes!.Single().Versions.Single()),
            AepStorageProtocol.Digest(copy.Contributions.StorageTypes!.Single().Versions.Single()));
        var sibling = copy.Contributions.StoreTypes!.Single(type => type.Id == "small").Versions.Single();
        Assert.AreEqual(AepStoreTypeProtocol.Digest(small), AepStoreTypeProtocol.Digest(sibling));
        Assert.AreEqual(512, sibling.FindOperation(lifecycle, "1.0.0", Ensure.Operation)!.MaximumArgumentBytes);
        Assert.IsNull(sibling.FindOperation(lifecycle, "1.0.0", delete.Operation));
        var versions = copy.Contributions.StoreTypes!.Single(type => type.Id == "managed").Versions;
        Assert.AreEqual(AepStoreTypeProtocol.Digest(managed), AepStoreTypeProtocol.Digest(versions.Single(item => item.Version == managed.Version)));
        var published = versions.Single(item => item.Version == next.Version);
        Assert.AreEqual("prepare_v4", published.FindOperation(lifecycle, "1.0.0", Ensure.Operation)!.Mcp.Tool);
        Assert.AreEqual(16_384, published.FindOperation(lifecycle, "1.0.0", Ensure.Operation)!.MaximumArgumentBytes);
        Assert.AreEqual(AepStoreDeletionGuarantee.ActiveData, published.FindOperation(lifecycle, "1.0.0", delete.Operation)!.DeletionGuarantee);
    }

    [TestMethod]
    public void MissingEnsureUnsupportedProfilesAndUnpinnedStorageAreRejected()
    {
        var lifecycle = Profile(AepStoreTypeProtocol.LifecycleProfile, "1.0.0", Ensure);
        var valid = TypeVersion([lifecycle]);
        foreach (var bad in new[]
        {
            TypeVersion([lifecycle with { Operations = [Inspect] }]),
            TypeVersion([lifecycle with { Version = "2.0.0" }]),
            TypeVersion([lifecycle with { Profile = "asc.memory/1" }]),
            TypeVersion([lifecycle, lifecycle]),
            valid with { CompatibleStorageTypes = [StoragePin with { Digest = "sha256:wrong" }] }
        })
            Assert.IsNotEmpty(AepDescriptorValidator.Validate(Manifest(Storage, Type("store", bad))));
    }

    [TestMethod]
    public void LifecycleCannotBeDeclaredAsAnOrdinaryToolOrNativeOperation()
    {
        var version = TypeVersion([Profile(AepStoreTypeProtocol.LifecycleProfile, "1.0.0", Ensure)]);
        var manifest = Manifest(Storage, Type("store", version));
        var aliased = manifest with { Contributions = manifest.Contributions with { Tools = [new("alias", "Alias", Ensure.Mcp)] } };
        Assert.IsNotEmpty(AepDescriptorValidator.Validate(aliased));
        Assert.IsNotEmpty(AepDescriptorValidator.Validate(Manifest(Storage, Type("store",
            version with { NativeOperations = [Ensure with { Operation = "alias" }] }))));
    }

    [TestMethod]
    public void NativeBindingValidatesItsSchemaDigestAndProtectedInputPath()
    {
        var properties = JsonSerializer.SerializeToElement(new { type = "object", properties = new { storeUid = new { type = "string" } } });
        var native = Operation("recall", "recall") with
        {
            Input = AepStorageOperationSchema.From(properties),
            ProtectedInputs = [new("/storeUid", "target", "Store")]
        };
        var valid = TypeVersion([]) with { NativeOperations = [native] };
        Assert.IsEmpty(AepDescriptorValidator.Validate(Manifest(Storage, Type("store", valid))));
        foreach (var invalid in new[]
        {
            native with { ProtectedInputs = [new("/unknown", "target", "Store")] },
            native with { Input = native.Input with { Digest = "sha256:wrong" } },
            native with { Mcp = native.Mcp with { Server = "foreign" } },
            native with { ProtectedInputs = [new("/storeUid", "target", "Store"), new("/storeUid", "other", "Store")] }
        })
            Assert.IsNotEmpty(AepDescriptorValidator.Validate(Manifest(Storage, Type("store", valid with { NativeOperations = [invalid] }))));
        Assert.IsNotEmpty(AepDescriptorValidator.Validate(Manifest(Storage with { NativeOperations = [native] })));
    }

    private static AepStorageOperationBinding Operation(string id, string tool) => new(id, new("stores", tool),
        AepStorageProtocol.McpProtocolVersion, AepStorageOperationSchema.From(EmptySchema), AepStorageOperationSchema.From(EmptySchema), []);

    private static AepStoreProfileBinding Profile(string profile, string version, params AepStorageOperationBinding[] operations) =>
        new(profile, version, AepStorageProtocol.Contract, AepStorageProtocol.ContractRevision, operations);

    private static AepStoreTypeVersion TypeVersion(IReadOnlyList<AepStoreProfileBinding> profiles) =>
        new("3.0.0", AepSchemaDigest.Compute(EmptySchema), EmptySchema, [StoragePin], profiles, []);

    private static AepStoreTypeContribution Type(string id, AepStoreTypeVersion version) =>
        new(id, id, version.Version, [version]);

    private static AepManifest Manifest(AepStorageTypeVersion storage, params AepStoreTypeContribution[] types)
    {
        var capabilities = new Dictionary<string, AepCapabilityDescriptor>(StringComparer.Ordinal)
        {
            [AepStorageProtocol.Capability] = new(AepStorageProtocol.Version)
        };
        if (types.Length > 0) capabilities[AepStoreTypeProtocol.Capability] = new(AepStoreTypeProtocol.Version);
        return new(AepProtocol.Version, new("fixture", "Fixture", "1.0.0"), capabilities,
            new([], StorageTypes: [new("backend", "Backend", storage.Version, [storage])], StoreTypes: types),
            new([new("stores", "/stores")]));
    }
}
