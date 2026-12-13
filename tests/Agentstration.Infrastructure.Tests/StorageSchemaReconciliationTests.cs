using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class StorageSchemaReconciliationTests
{
    [TestMethod]
    [DataRow("""{"type":"object","properties":{"status":{"type":"string","pattern":"^ok$"}}}""", "pattern")]
    [DataRow("""{"type":"object","properties":{"status":{"type":"string","format":"unsupported"}}}""", "format")]
    public async Task IncompatibleDocumentSchemaIsRejectedBeforePhysicalAccess(string invalidSchema, string keyword)
    {
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        var empty = JsonSerializer.SerializeToElement(new { });
        var version = new StorageTypeVersionDescriptor
        {
            Version = "1.0.0",
            ConfigurationSchema = schema,
            SchemaDigest = StorageDigests.Schema(schema),
            EnvelopeSchema = schema,
            EnvelopeSchemaDigest = StorageDigests.Schema(schema),
            RequiresConnectedService = true,
            Documents = new(true, true, false, false, true, []),
            Asc = new(AscDocuments.Profile, "fixture", "asc", "fixture", "1.0.0", "/binding")
            {
                Contract = AscContract.Identity,
                Revision = AscContract.Version,
                McpProtocolVersion = AscContract.McpProtocolVersion
            }
        };
        var type = new StorageTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.StorageType,
            Metadata = new() { Name = "document-type" },
            ScopeRef = owner,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new() { DisplayName = "Document type", PreferredVersion = version.Version, Versions = [version] }
        };
        var collection = new StorageDocumentCollection
        {
            Name = "documents",
            DisplayName = "Documents",
            Uid = Guid.NewGuid(),
            Policy = new(Query: false, QueryProfiles: [])
        };
        var storage = new StorageResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            Metadata = new() { Name = "fixture-storage" },
            ScopeRef = owner,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Fixture storage",
                Type = new() { Type = new(type.Name, owner), TypeUid = type.Uid, Version = version.Version, SchemaDigest = version.SchemaDigest, ContractDigest = version.ContractDigest },
                Configuration = empty,
                Envelope = empty,
                Collections = [collection],
                ConnectedService = new()
                {
                    Service = new(ResourceAddress.Create(ResourceNamespace.Default, ConnectedServiceResourceKinds.ConnectedService, "account"), owner),
                    ServiceUid = Guid.NewGuid(),
                    Generation = 1
                }
            }
        };
        const string etag = "storage-etag";
        var store = new Mock<IResourceStore>(MockBehavior.Loose);
        store.Setup(value => value.GetExactAsync<StorageResource>(new(owner, storage.Namespace, storage.Kind, storage.Name), default))
            .ReturnsAsync(new StoredResource<StorageResource>(storage, etag, DateTimeOffset.UnixEpoch));
        store.Setup(value => value.GetExactAsync<StorageTypeResource>(new(owner, type.Namespace, type.Kind, type.Name), default))
            .ReturnsAsync(new StoredResource<StorageTypeResource>(type, "type-etag", DateTimeOffset.UnixEpoch));
        var hierarchy = new Mock<IResourceScopeResolver>(MockBehavior.Loose);
        hierarchy.Setup(value => value.ResolveAsync(owner, default))
            .ReturnsAsync(new ResolvedResourceScope(new(1, owner, ResourceScopeKind.Workspace, owner.TargetKey, null), []));
        var access = new Mock<IResourceAccessPolicyService>(MockBehavior.Loose);
        access.Setup(value => value.EvaluateAsync(new(type.Uid, owner, type.Namespace, type.Kind, type.Generation), owner, ResourceAccessAction.Use, default))
            .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
        var availability = new Mock<IStorageTypeAvailabilityProvider>(MockBehavior.Loose);
        availability.Setup(value => value.IsAvailableAsync(type, version, default)).ReturnsAsync(true);
        var exports = new Mock<IConnectedServiceExportInspector>(MockBehavior.Loose);
        var context = new CurrentRequestContext();
        using var caller = context.PushSystem();
        var scopes = new ResourceScopeOperationService(context, context, null!, null!, null!, hierarchy.Object);
        var manager = new StorageManagementService(store.Object, scopes, new(hierarchy.Object), access.Object,
            exports.Object, availability.Object, [], context, null!, null!, TimeProvider.System, [new AscDocumentSchemaDefinitionValidator()]);
        var invalid = storage.Definition with
        {
            Collections = [collection with { Schema = JsonSerializer.Deserialize<JsonElement>(invalidSchema) }]
        };

        var error = await Assert.ThrowsExactlyAsync<StorageException>(() => manager.ReconcileAsync(owner, storage.Namespace, storage.Name, invalid, etag, default));

        Assert.AreEqual("storage_collection_schema_invalid", error.Code);
        var issue = error.ValidationIssues.Single();
        Assert.AreEqual("unsupported_schema", issue.Code);
        Assert.AreEqual(keyword, issue.Keyword);
        Assert.AreEqual($"/definition/collections/0/schema/properties/status/{keyword}", issue.Path);
        store.Verify(value => value.GetExactAsync<ConnectedServiceResource>(It.IsAny<ScopedResourceAddress>(), default), Times.Never());
        exports.Verify(value => value.InspectAsync(It.IsAny<ConnectedServiceRevisionReference>(), It.IsAny<ConnectedServiceResolutionContext>(), default), Times.Never());
        store.Verify(value => value.PutExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<StorageResource>(), It.IsAny<string?>(), It.IsAny<bool>(), default), Times.Never());
    }
}
