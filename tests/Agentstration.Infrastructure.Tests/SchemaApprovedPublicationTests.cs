using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Security.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class SchemaApprovedPublicationTests
{
    [TestMethod]
    public async Task ApprovedPublicationRequiresTheExactDraftAndDoesNotReuseAnOccupiedVersion()
    {
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var ns = new ResourceNamespace("catalogue");
        const string name = "successor";
        const string version = "1.0.0";
        const string etag = "\"draft-2\"";
        var now = DateTimeOffset.UnixEpoch;
        var versionName = SchemaManagementService.VersionResourceName(name, version);
        var draft = new SchemaResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SchemaResourceKinds.Schema,
            ScopeRef = owner,
            Metadata = new() { Name = name, Namespace = ns },
            Uid = Guid.NewGuid(),
            Generation = 2,
            Definition = new() { DisplayName = "Successor", Format = SchemaFormatIds.JsonSchema, Content = JsonSerializer.SerializeToElement(new { type = "object" }) }
        };
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        store.Setup(port => port.GetExactAsync<SchemaResource>(new(owner, ns, SchemaResourceKinds.Schema, name), default))
            .ReturnsAsync(new StoredResource<SchemaResource>(draft, etag, now));
        StoredResource<SchemaVersionResource>? occupied = null;
        var publicationAddress = new ScopedResourceAddress(owner, ns, SchemaResourceKinds.SchemaVersion, versionName);
        store.Setup(port => port.GetExactAsync<SchemaVersionResource>(publicationAddress, default)).ReturnsAsync(() => occupied);
        store.Setup(port => port.CreateImmutableAsync(It.IsAny<SchemaVersionResource>(), default))
            .Returns((SchemaVersionResource value, CancellationToken _) =>
            {
                var stored = new StoredResource<SchemaVersionResource>(value with { Uid = Guid.NewGuid() }, "\"version-1\"", now);
                occupied = stored;
                return Task.FromResult(stored);
            });
        var scopes = new Mock<IResourceScopeOperations>(MockBehavior.Strict);
        scopes.Setup(port => port.WriteAsync(draft, owner, AuthorizationPermissions.ResourcesWrite,
                It.IsAny<Func<CancellationToken, Task<StoredResource<SchemaVersionResource>>>>(), default))
            .Returns((Resource _, ResourceScopeRef _, string _, Func<CancellationToken, Task<StoredResource<SchemaVersionResource>>> write, CancellationToken token) => write(token));
        var audit = new Mock<ISecurityAuditWriter>(MockBehavior.Strict);
        audit.Setup(port => port.WriteAsync(It.IsAny<SecurityAuditWrite>(), default)).Returns(Task.CompletedTask);
        var service = new SchemaManagementService(store.Object, scopes.Object, new(Mock.Of<IResourceScopeResolver>()),
            Mock.Of<ISchemaFormatRegistry>(MockBehavior.Strict), audit.Object, TimeProvider.System);

        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            service.PublishApprovedAsync(owner, ns, name, version, draft.Uid, draft.Generation, "\"draft-1\"", default));
        store.Verify(port => port.GetExactAsync<SchemaVersionResource>(publicationAddress, default), Times.Never);

        var published = await service.PublishApprovedAsync(owner, ns, name, version, draft.Uid, draft.Generation, etag, default);
        Assert.AreEqual(versionName, published.Value.Name);
        Assert.AreEqual(draft.Uid, published.Value.SchemaUid);
        Assert.AreEqual(draft.Generation, published.Value.SchemaGeneration);
        Assert.AreEqual(SchemaManagementService.DefinitionHash(draft), published.Value.DefinitionHash);

        var collision = await Assert.ThrowsExactlyAsync<SchemaValidationException>(() =>
            service.PublishApprovedAsync(owner, ns, name, version, draft.Uid, draft.Generation, etag, default));
        Assert.AreEqual("schema_version_immutable", collision.Code);
        Assert.AreEqual(published, await service.PublishAsync(owner, ns, name, version, default));
        store.Verify(port => port.CreateImmutableAsync(It.IsAny<SchemaVersionResource>(), default), Times.Once);
    }
}
