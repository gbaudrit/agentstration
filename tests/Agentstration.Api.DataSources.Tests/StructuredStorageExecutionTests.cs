using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class StructuredStorageExecutionTests : ResourceManagementApiTestBase
{
    [TestMethod]
    public async Task StorageCollectionsNoLongerExposeMutableRoutes()
    {
        await using var product = Factory();
        using var client = product.CreateClient();
        using var result = await client.GetAsync($"/api/storages/example/collections/{Guid.NewGuid():D}/capabilities?scopeRef=/instance");
        Assert.AreEqual(System.Net.HttpStatusCode.NotFound, result.StatusCode);
    }
    [TestMethod]
    public void DataSourceContractRejectsTheRetiredCollectionMember()
    {
        using var request = JsonDocument.Parse("""{"documentCollectionUid":"94a26d61-ab6d-433f-8bf5-74e42c12d9b8"}""");
        var error = Assert.ThrowsExactly<JsonException>(() => request.RootElement.Deserialize<DataSourceDatasetProperties>(JsonSerializerOptions.Web));
        Assert.AreEqual("$.documentCollectionUid", error.Path);
    }

    [TestMethod]
    public void StructuredArtifactIdentityIncludesPublicationWhileContentIdentityRemainsStable()
    {
        // The full publication/Artifact registration path is verified by V3; here the wire identity is the invariant.
        var scope = Agentstration.Resources.ResourceScopeRef.Workspace(Guid.NewGuid());
        var address = new Agentstration.Resources.ScopedResourceAddress(scope, default, StorageResourceKinds.Storage, "documents");
        var storage = new StorageRevisionReference(address, Guid.NewGuid(), 1, "binding");
        var consumer = new StorageResolutionContext(scope, address.Address);
        var target = new StorageContentRequest(storage, consumer, new());
        var content = new StoragePublicationReference(target, "doc", "revision", 2, new string('a', 64));
        Assert.AreEqual("publication:" + storage.StorageUid.ToString("N") + ":doc",
            Agentstration.Artifacts.Contracts.ArtifactStorageReferences.PublicationIdentity(content));
        var pin = new StorageQueryProfilePin("fixture", "1", "json", "model");
        var documents = new StorageDocumentTarget(storage, consumer, Guid.NewGuid(), new());
        StoragePublicationReference Publication(string name) => content with
        { Document = new(new(documents with { Publication = name }, new(name, "digest", 1, "model"), pin), "doc", "revision") };
        Assert.AreNotEqual(Agentstration.Artifacts.Contracts.ArtifactStorageReferences.PublicationIdentity(Publication("a")),
            Agentstration.Artifacts.Contracts.ArtifactStorageReferences.PublicationIdentity(Publication("b")));
    }
}
