using System.Text.Json;
using Agentstration.Artifacts.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSources.Tests;

[TestClass]
public sealed class StructuredPublicationContractTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public void DataSourceContractRejectsTheRetiredCollectionMember()
    {
        using var request = JsonDocument.Parse("""{"documentCollectionUid":"94a26d61-ab6d-433f-8bf5-74e42c12d9b8"}""");
        var error = Assert.ThrowsExactly<JsonException>(() => request.RootElement.Deserialize<DataSourceDatasetProperties>(JsonSerializerOptions.Web));
        Assert.AreEqual("$.documentCollectionUid", error.Path);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void StructuredArtifactIdentityIncludesPublicationWhileContentIdentityRemainsStable()
    {
        // The full publication/Artifact registration path is verified by V3; here the wire identity is the invariant.
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var address = new ScopedResourceAddress(scope, default, StorageResourceKinds.Storage, "documents");
        var storage = new StorageRevisionReference(address, Guid.NewGuid(), 1, "binding");
        var consumer = new StorageResolutionContext(scope, address.Address);
        var target = new StorageContentRequest(storage, consumer, new());
        var content = new StoragePublicationReference(target, "doc", "revision", 2, new string('a', 64));
        Assert.AreEqual("publication:" + storage.StorageUid.ToString("N") + ":doc",
            ArtifactStorageReferences.PublicationIdentity(content));
        var pin = new StorageQueryProfilePin("fixture", "1", "json", "model");
        var documents = new StorageDocumentTarget(storage, consumer,
            new(new(storage.Storage.ScopeRef, storage.Storage.Namespace, "Store", "documents"), Guid.NewGuid(), Guid.NewGuid()), new());
        StoragePublicationReference Publication(string name) => content with
        { Document = new(new(documents with { Publication = name }, new(name, "digest", 1, "model"), pin), "doc", "revision") };
        Assert.AreNotEqual(ArtifactStorageReferences.PublicationIdentity(Publication("a")),
            ArtifactStorageReferences.PublicationIdentity(Publication("b")));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DocumentBatchesAndMembersKeepTheExactStoreIdentity()
    {
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var address = new ScopedResourceAddress(scope, ResourceNamespace.Default, "Store", "documents");
        var storage = new StorageRevisionReference(new(scope, ResourceNamespace.Default, StorageResourceKinds.Storage, "shared"),
            Guid.NewGuid(), 1, "binding");
        var consumer = new StorageResolutionContext(scope, address.Address);
        var collection = new StoreDocumentCollectionReference(address, Guid.NewGuid(), Guid.NewGuid());
        var digest = StorageRecordSets.Digest("[{}]"u8);
        var member = new StorageRecordMember("item", 2, StorageRecordSets.Digest("{}"u8));
        var publication = new StorageDocumentPublication("frozen", digest, 1, "schema");

        StoragePublicationReference Batch(StoreDocumentCollectionReference selected) =>
            new(new(storage, consumer, new()) { DocumentCollection = selected }, "batch", digest, 4, digest)
            {
                Records = new([member], new(new(storage, consumer, selected, new(), publication.Id),
                    publication, new("fixture", "1", "json", "model")))
            };

        var first = Batch(collection);
        var second = Batch(collection with { StoreUid = Guid.NewGuid() });
        var firstItem = StorageRecordSets.Members(first).Single();
        var secondItem = StorageRecordSets.Members(second).Single();
        Assert.AreNotEqual(ArtifactStorageReferences.PublicationIdentity(first), ArtifactStorageReferences.PublicationIdentity(second));
        Assert.AreNotEqual(ArtifactStorageReferences.PublicationIdentity(firstItem), ArtifactStorageReferences.PublicationIdentity(secondItem));
        Assert.ThrowsExactly<ArgumentException>(() => StorageRecordSets.Members(first with { Target = second.Target }));
        Assert.ThrowsExactly<ArgumentException>(() => StorageRecordSets.Members(second with { Target = first.Target }));
    }
}
