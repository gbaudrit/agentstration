using Agentstration.Artifacts.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class ArtifactStorageReferenceLimitTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EncodeAndReadUseTheExactLimitForTheReferenceKind(bool store)
    {
        var materialization = Reference(store);
        var encoded = ArtifactStorageReferences.Encode(materialization);
        var exact = LimitsFor(store, encoded.Length);
        var oneBelow = LimitsFor(store, encoded.Length - 1);

        ArtifactStorageReferences.ValidateSize(materialization, exact);
        Assert.AreEqual(encoded, ArtifactStorageReferences.Encode(materialization, exact));
        Assert.AreEqual(materialization.Key, ArtifactStorageReferences.Parse(encoded, exact)!.Key);

        var refused = Assert.ThrowsExactly<ArtifactValidationException>(() => ArtifactStorageReferences.ValidateSize(materialization, oneBelow));
        Assert.AreEqual("artifact_storage_reference_limit", refused.Code);
        Assert.AreEqual(refused.Code,
            Assert.ThrowsExactly<ArtifactValidationException>(() => ArtifactStorageReferences.Encode(materialization, oneBelow)).Code);
        Assert.AreEqual("artifact_storage_reference_invalid",
            Assert.ThrowsExactly<ArtifactValidationException>(() => ArtifactStorageReferences.Parse(encoded, oneBelow)).Code);
    }

    [TestMethod]
    public void StoreReferenceAboveTheOrdinaryBudgetRoundTripsAllThousandMembers()
    {
        var materialization = Reference(store: true, count: 1_000);

        var encoded = ArtifactStorageReferences.Encode(materialization);
        var decoded = ArtifactStorageReferences.Parse(encoded)!.Publication!.Store!;

        Assert.IsGreaterThan(ArtifactStorageReferenceLimits.DefaultMaximumReferenceCharacters, encoded.Length);
        var expected = materialization.Publication!.Store!;
        Assert.AreEqual(expected.PublicationDigest, decoded.PublicationDigest);
        Assert.AreEqual(expected.EntitySetUid, decoded.EntitySetUid);
        CollectionAssert.AreEqual(expected.Members.ToArray(), decoded.Members.ToArray());
    }

    private static ArtifactStorageReferenceLimits LimitsFor(bool store, int limit) => new()
    {
        MaximumReferenceCharacters = store ? limit + 100 : limit,
        MaximumStoreReferenceCharacters = store ? limit : limit + 100
    };

    private static ArtifactStorageMaterialization Reference(bool store, int count = 1)
    {
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var source = new ScopedResourceAddress(scope, ResourceNamespace.Default, "KnowledgeSource", "source");
        var target = new StorageContentRequest(new(new(scope, ResourceNamespace.Default, "Storage", "output"),
            Guid.NewGuid(), 1, "binding"), new(scope, source.Address), new());
        var digest = StorageRecordSets.Digest("{}"u8);
        var materialization = new ArtifactStorageMaterialization(new(scope.TargetId!.Value), target, "output", "v1", 2, digest);
        if (!store) return materialization;

        var members = Enumerable.Range(0, count)
            .Select(index => new StoreMaterializedRecord($"materialized-document-{index:D5}", StorageRecordSets.Digest(System.Text.Encoding.UTF8.GetBytes($"{index}"))))
            .ToArray();
        var publication = new StoragePublicationReference(target, "output", "v1", 2, digest)
        {
            Store = new(new(scope, ResourceNamespace.Default, "Store", "output"), Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), "publication", digest, "model", "mapping", null, members)
        };
        return materialization with { Publication = publication };
    }
}
