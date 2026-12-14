using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Moq;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class LocalStoragePublicationTests
{
    [TestMethod]
    public async Task BoundedReadRejectsCorruptionOutsideTheRequestedRange()
    {
        const int offset = 2;
        const int length = 4;
        var owner = ResourceScopeRef.Instance;
        var caller = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var context = new CurrentRequestContext();
        using var request = context.PushInstance(caller);

        const string version = StoragePlatformResourceProvisioner.LocalTypeVersion;
        var type = new StorageTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.StorageType,
            Metadata = new() { Name = StoragePlatformResourceProvisioner.LocalTypeName },
            ScopeRef = owner,
            Uid = Guid.NewGuid(),
            Definition = new() { DisplayName = "Local storage", PreferredVersion = version },
            Governance = ResourceGovernance.Core("storage.local", version)
        };
        var storage = new StorageRevisionReference(
            new(owner, ResourceNamespace.Default, StorageResourceKinds.Storage, "retained-local"),
            Guid.NewGuid(), 1, "local-binding");
        var consumer = new StorageResolutionContext(owner, ResourceAddress.Create(ResourceNamespace.Default, "DataSource", "dataset"));
        var policy = new StorageContentPolicy(Write: true, Prefix: "datasets/", MaximumPageSize: 16,
            MaximumReadBytes: 1024, MaximumWriteBytes: 1024);
        var target = new StorageContentRequest(storage, consumer, policy);
        var binding = new ProtectedStorageContext(storage, new()
        {
            Type = new(type.Name, owner),
            TypeUid = type.Uid,
            Version = version,
            SchemaDigest = "schema",
            ContractDigest = "contract"
        }, null, null, JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(policy), [],
            new() { Stat = true, Read = true, Write = true }, new(16, 1024, 1024));

        var resolver = new Mock<IStorageResolver>(MockBehavior.Loose);
        resolver.Setup(port => port.ResolveAsync(storage, consumer, default)).ReturnsAsync(binding);
        var resources = new Mock<IResourceStore>(MockBehavior.Loose);
        resources.Setup(port => port.GetExactAsync<StorageTypeResource>(new(owner, type.Namespace, type.Kind, type.Name), default))
            .ReturnsAsync(new StoredResource<StorageTypeResource>(type, "storage-type-etag", DateTimeOffset.UnixEpoch));
        var content = new Mock<IStorageContentGateway>(MockBehavior.Loose);
        content.Setup(port => port.ValidateAsync(target, default)).Returns(Task.CompletedTask);
        var readTarget = target with { Policy = policy with { Write = false } };
        content.Setup(port => port.ValidateAsync(readTarget, default)).Returns(Task.CompletedTask);
        var authorization = new Mock<IAuthorizationService>(MockBehavior.Loose);
        authorization.Setup(port => port.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, default)).Returns(Task.CompletedTask);
        authorization.Setup(port => port.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsRead, default)).Returns(Task.CompletedTask);

        var directory = Directory.CreateTempSubdirectory("agentstration-local-publication-");
        try
        {
            var paths = new LocalStoragePaths(new(directory.FullName));
            var local = new LocalStoragePublicationGateway(resolver.Object, content.Object, resources.Object, paths,
                context, authorization.Object, TimeProvider.System);
            var publications = new StoragePublicationGateway(local, null!, resolver.Object, context);
            var record = JsonSerializer.SerializeToElement(new { dataset = "alpha" });
            var publication = await publications.PrepareRecordsAsync(target, "retained-record", [record], default);
            await publications.SealAsync(publication, default);
            var expectedSlice = StorageRecordSets.Encode([record]).AsSpan(offset, length).ToArray();
            var sealedSlice = await publications.ReadAsync(publication, offset, length, default);
            CollectionAssert.AreEqual(expectedSlice, sealedSlice.ToArray());

            var member = publication.Records!.Members.Single();
            var file = Path.Combine(paths.DirectoryFor(storage), "publications", caller.WorkspaceId.ToString("N"), member.Id + ".json");
            var bytes = await File.ReadAllBytesAsync(file);
            // Change the final value byte. The leading bracket in the aggregate places it one byte later.
            var changedIndex = bytes.Length - 3;
            Assert.IsTrue(changedIndex + 1 >= offset + length);
            Assert.AreEqual((byte)'a', bytes[changedIndex]);
            bytes[changedIndex] = (byte)'b';
            await File.WriteAllBytesAsync(file, bytes);

            var failure = await Assert.ThrowsExactlyAsync<StorageException>(() => publications.ReadAsync(publication, offset, length, default));

            Assert.AreEqual("storage_publication_integrity", failure.Code);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
