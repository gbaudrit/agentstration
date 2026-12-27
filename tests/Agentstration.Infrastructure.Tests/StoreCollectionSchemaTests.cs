using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class StoreCollectionSchemaTests
{
    [TestMethod]
    [DataRow("""{"type":"object","properties":{"status":{"type":"string","pattern":"^ok$"}}}""", "pattern")]
    [DataRow("""{"type":"object","properties":{"status":{"type":"string","format":"unsupported"}}}""", "format")]
    public async Task IncompatibleDocumentSchemaIsRejectedBeforePhysicalAccess(string invalidSchema, string keyword)
    {
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var empty = JsonSerializer.SerializeToElement(new { });
        var collection = new StoreDocumentCollection
        {
            Name = "documents",
            DisplayName = "Documents",
            Uid = Guid.NewGuid(),
            Policy = new(Query: false, QueryProfiles: [])
        };
        var storage = new StorageRevisionReference(new(owner, ResourceNamespace.Default, StorageResourceKinds.Storage, "backend"),
            Guid.NewGuid(), 1, "sha256:fixture");
        var resource = new StoreResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreResourceKinds.Store,
            Metadata = new() { Name = "fixture-store" },
            ScopeRef = owner,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new("Fixture Store", storage) { Collections = [collection] }
        };
        var store = new Mock<IResourceStore>();
        var address = new ScopedResourceAddress(owner, resource.Namespace, resource.Kind, resource.Name);
        store.Setup(value => value.GetExactAsync<StoreResource>(address, default))
            .ReturnsAsync(new StoredResource<StoreResource>(resource, "store-etag", DateTimeOffset.UnixEpoch));
        var resolver = new Mock<IStorageResolver>();
        resolver.Setup(value => value.ResolveAsync(storage, new(owner, resource.Address), default))
            .ReturnsAsync(new ProtectedStorageContext(storage, null!, null, null, empty, empty, [], new(), new(100, 65536, 65536),
                new(true, true, false, false, true, [])));
        var hierarchy = new Mock<IResourceScopeResolver>();
        hierarchy.Setup(value => value.ResolveAsync(owner, default))
            .ReturnsAsync(new ResolvedResourceScope(new(1, owner, ResourceScopeKind.Workspace, owner.TargetKey, null), []));
        var context = new CurrentRequestContext();
        using var caller = context.PushSystem();
        var scopes = new ResourceScopeOperationService(context, context, null!, null!, null!, hierarchy.Object);
        var manager = new StoreService(store.Object, scopes, null!, resolver.Object, null!, null!, [], TimeProvider.System,
            new AscDocumentSchemaDefinitionValidator());
        var invalid = collection with { Schema = JsonSerializer.Deserialize<JsonElement>(invalidSchema) };

        var error = await Assert.ThrowsExactlyAsync<StorageException>(() =>
            manager.ReplaceCollectionsAsync(owner, resource.Namespace, resource.Name, [invalid], "store-etag", default));

        Assert.AreEqual("store_collection_schema_invalid", error.Code);
        var issue = error.ValidationIssues.Single();
        Assert.AreEqual("unsupported_schema", issue.Code);
        Assert.AreEqual(keyword, issue.Keyword);
        Assert.AreEqual($"/definition/collections/0/schema/properties/status/{keyword}", issue.Path);
        store.Verify(value => value.PutExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<StoreResource>(), It.IsAny<string?>(), It.IsAny<bool>(), default), Times.Never());
    }
}
