using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Extensions;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class AepEnrollmentTests
{
    private static AepStorageTypeVersion NativeBackend()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        var native = new AepStorageOperationBinding("read", new("protected-storage", "native_read"),
            AepStorageProtocol.McpProtocolVersion, AepStorageOperationSchema.From(schema), AepStorageOperationSchema.From(schema), []);
        return new AepStorageTypeVersion("1.0.0", AepSchemaDigest.Compute(schema), schema,
            AepSchemaDigest.Compute(schema), schema, false, [], new(false, false, false, false), new(1, 1, 1), null)
        { NativeOperations = [native] };
    }

    private static AepManifest NativeManifest(string id, string name, params AepStorageTypeVersion[] versions) =>
        new(AepProtocol.Version, new(id, name, "1.0.0"),
            new Dictionary<string, AepCapabilityDescriptor> { [AepStorageProtocol.Capability] = new(AepStorageProtocol.Version) },
            new([], StorageTypes: [new("backend", "Backend", versions[^1].Version, versions)]), new([new("protected-storage", "/mcp")]));

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task PairingVerifiesTheAuthenticatedManifestAndLeavesResourcesUnprovisioned(bool advertisesStorage, bool enrollmentOnly)
    {
        const string extensionId = "extension.tools-test";
        var handler = new EnrollmentLifecycleHandler(extensionId, advertiseTool: true)
        {
            DiscoveryManifest = advertisesStorage ? NativeManifest(extensionId, "Tools test", NativeBackend()) : null
        };
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
        }));
        var context = await GetBootstrapContextAsync(factory);
        var service = factory.Services.GetRequiredService<AepEnrollmentService>();
        var instanceId = Guid.NewGuid();
        var target = ResourceScopeRef.Tenant(context.TenantId);
        _ = await service.AnnounceAsync(new(
            instanceId,
            new AepExtensionIdentity(extensionId, "Tools test", "1.0.0"),
            new Uri("https://tools.example/"),
            new Uri("https://tools.example/aep/enrollment/pair")), default);
        using var ownerScope = PushOwnerScope(factory, context, target);
        if (enrollmentOnly)
            await service.AssignEnrollmentOnlyAsync(context, instanceId, target, default);
        else
            await service.AssignAsync(context, instanceId, target, default);
        var code = await service.RotateAsync(context, instanceId, default);
        var credential = await service.ClaimAsync(new(instanceId, instanceId, code.Code), default);
        handler.ExpectedDiscoveryBearer = credential.AccessToken;

        var result = await service.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default);

        Assert.AreEqual("available", result.State);
        Assert.AreEqual(1, handler.DiscoveryCalls);
        var enrollment = (await service.ListAsync(context, default)).Single(value => value.Definition.InstanceId == instanceId);
        Assert.AreEqual(AepEnrollmentState.Available, enrollment.Definition.State);
        Assert.AreEqual(AepEnrollmentProvisioningState.NotRequested, enrollment.Definition.ProvisioningState);
        var registrationName = $"paired-{instanceId:N}";
        Assert.IsNotNull(await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>()
            .GetExactAsync(target, ResourceNamespace.Default, registrationName, default));
        Assert.IsNull(await factory.Services.GetRequiredService<StorageTypeManagementService>()
            .GetExactAsync(target, ResourceNamespace.Parse(extensionId), "backend", default));
        Assert.IsNull(await factory.Services.GetRequiredService<ToolManagementService>()
            .GetProviderExactAsync(target, registrationName, ResourceNamespace.Default, default));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task SharedKeyEnrollmentPreservesRegistrationAndPreviouslyPublishedStorage(bool hasHistoricalStorage, bool enrollmentOnly)
    {
        var backend = NativeBackend();
        var path = Path.GetTempFileName();
        var sharedKey = new string('s', 43);
        await File.WriteAllTextAsync(path, sharedKey + "\n");
        try
        {
            await using var factory = EnrollmentFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Agentstration:Extensions:extension.shared-key:EnrollmentMode", "SharedKeyFile");
                builder.UseSetting("Agentstration:Extensions:extension.shared-key:SharedKeyFile:Path", path);
            });
            var context = await GetBootstrapContextAsync(factory);
            var service = factory.Services.GetRequiredService<AepEnrollmentService>();
            var announcement = new AepEnrollmentAnnouncement(
                Guid.NewGuid(),
                new AepExtensionIdentity("extension.shared-key", "Shared key extension", "1.0.0"),
                new Uri("https://shared-key.example/"),
                null,
                AepEnrollmentMethod.SharedKeyFile);
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var proof = new AepEnrollmentProof(timestamp, AepEnrollmentProofs.Sign(announcement, timestamp, sharedKey));

            var response = await service.AnnounceAsync(announcement, proof, default);

            Assert.AreEqual("pending", response.State);
            var targetScope = ResourceScopeRef.Workspace(context.WorkspaceId);
            if (enrollmentOnly)
                await service.AssignEnrollmentOnlyAsync(context, announcement.InstanceId, targetScope, default);
            else
                await service.AssignAsync(context, announcement.InstanceId, targetScope, default);
            var enrollment = (await service.ListAsync(context, default)).Single(value => value.Definition.InstanceId == announcement.InstanceId);
            Assert.AreEqual(AepEnrollmentState.Available, enrollment.Definition.State);
            Assert.AreEqual(AepEnrollmentMode.SharedKeyFile, enrollment.Definition.EnrollmentMode);
            Assert.AreEqual(AepEnrollmentProvisioningState.NotRequested, enrollment.Definition.ProvisioningState);
            Assert.AreEqual("extension-shared-key", enrollment.Definition.RegistrationName);
            using var systemScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var registration = await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>().GetExactAsync(
                targetScope,
                ResourceNamespace.Default,
                "extension-shared-key",
                default);
            Assert.IsNotNull(registration);
            Assert.AreEqual(announcement.Endpoint, registration.Value.Definition.Endpoint);
            Assert.AreEqual(AepEnrollmentMode.SharedKeyFile, registration.Value.Definition.EnrollmentMode);
            var types = factory.Services.GetRequiredService<StorageTypeManagementService>();
            var ns = ResourceNamespace.Parse(announcement.Extension.Id);
            Assert.IsNull(await types.GetExactAsync(targetScope, ns, "backend", default));
            await service.AssignEnrollmentOnlyAsync(context, announcement.InstanceId, targetScope, default);
            await service.AssignAsync(context, announcement.InstanceId, targetScope, default);
            Assert.AreEqual(registration.ETag, (await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>()
                .GetExactAsync(targetScope, ResourceNamespace.Default, registration.Value.Name, default))!.ETag);
            var storageSeed = ActivatorUtilities.CreateInstance<AepStorageTypeProvisioner>(factory.Services);
            if (hasHistoricalStorage)
                await storageSeed.ProvisionAsync(registration.Value, NativeManifest(ns.Value, "Shared key extension", backend), default);
            var installed = await types.GetExactAsync(targetScope, ns, "backend", default);
            var selector = new BootstrapContributionSelector
            {
                Kind = StorageResourceKinds.StorageType,
                ExtensionId = ns.Value,
                ContributionId = "backend"
            };
            var resolver = new BootstrapStorageTypeContributionResolver(factory.Services.GetRequiredService<IResourceStore>());
            var storages = factory.Services.GetRequiredService<StorageManagementService>();
            var bootstrap = new StorageBootstrapResourceHandler(storages);
            var operation = new BootstrapResourceOperationContext("storage", ".", BootstrapProfileScope.Workspace,
                new(WorkspaceId: context.WorkspaceId));
            BootstrapResourceDocument? storage = null;
            string? storageETag = null;
            if (hasHistoricalStorage)
            {
                Assert.IsNotNull(installed);
                Assert.AreEqual(StorageAvailability.Ready, installed.Value.ObservedVersions.Single().Availability);
                var initial = await resolver.ResolveAsync(registration.Value, selector, default);
                storage = new()
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = StorageResourceKinds.Storage,
                    Metadata = new() { Name = "enrollment-storage" },
                    Definition = JsonSerializer.SerializeToElement(new
                    {
                        displayName = "Enrollment storage",
                        type = initial.TargetValue!.Value,
                        configuration = new { },
                        envelope = new { }
                    })
                };
                Assert.AreEqual(BootstrapResourceApplyResult.Created, await bootstrap.ApplyAsync(storage, operation, default));
                var created = await storages.GetExactAsync(targetScope, ResourceNamespace.Default, storage.Metadata.Name, default);
                Assert.IsNotNull(created);
                storageETag = created.ETag;
                Assert.AreEqual(BootstrapResourceDisposition.Skip, (await bootstrap.PlanAsync(storage, operation, new(), default)).Disposition);
                Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await bootstrap.ApplyAsync(storage, operation, default));
            }

            await service.UnenrollAsync(context, announcement.InstanceId, default);
            await service.UnenrollAsync(context, announcement.InstanceId, default);
            var unenrolled = (await service.ListAsync(context, default)).Single(value => value.Definition.InstanceId == announcement.InstanceId);
            Assert.AreEqual(AepEnrollmentState.Unpaired, unenrolled.Definition.State);
            var disabled = await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>().GetExactAsync(
                targetScope,
                ResourceNamespace.Default,
                "extension-shared-key",
                default);
            Assert.IsNotNull(disabled);
            Assert.IsFalse(disabled.Value.Definition.Enabled);

            await service.AssignAsync(context, announcement.InstanceId, targetScope, default);
            var reenrolled = (await service.ListAsync(context, default)).Single(value => value.Definition.InstanceId == announcement.InstanceId);
            Assert.AreEqual(AepEnrollmentState.Available, reenrolled.Definition.State);
            var enabled = await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>().GetExactAsync(
                targetScope,
                ResourceNamespace.Default,
                "extension-shared-key",
                default);
            Assert.IsNotNull(enabled);
            Assert.IsTrue(enabled.Value.Definition.Enabled);
            Assert.AreEqual(registration.Value.Uid, enabled.Value.Uid);
            Assert.IsTrue(enabled.Value.Generation > registration.Value.Generation);
            if (hasHistoricalStorage)
            {
                Assert.IsNotNull(installed);
                var retained = await types.GetExactAsync(targetScope, ns, "backend", default);
                Assert.IsNotNull(retained);
                Assert.AreEqual(installed.ETag, retained.ETag);
                Assert.AreEqual(registration.Value.Generation, retained.Value.Definition.Versions.Single().Contribution!.ProviderGeneration);
                Assert.AreEqual(StorageAvailability.Unavailable, retained.Value.ObservedVersions.Single().Availability);

                // Reapplying a previously resolved reference must not skip the unavailable provider.
                Assert.IsNotNull(storage);
                var planFailure = await Assert.ThrowsExactlyAsync<StorageException>(() => bootstrap.PlanAsync(storage, operation, new(), default));
                var applyFailure = await Assert.ThrowsExactlyAsync<StorageException>(() => bootstrap.ApplyAsync(storage, operation, default));
                Assert.AreEqual("storage_provider_unavailable", planFailure.Code);
                Assert.AreEqual("storage_provider_unavailable", applyFailure.Code);
                var unchanged = await storages.GetExactAsync(targetScope, ResourceNamespace.Default, storage.Metadata.Name, default);
                Assert.IsNotNull(unchanged);
                Assert.AreEqual(storageETag, unchanged.ETag);

                var unavailable = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() =>
                    resolver.ResolveAsync(enabled.Value, selector, default));
                Assert.AreEqual("contribution_unavailable", unavailable.Code);

                var changed = backend with { Limits = new(2, 1, 1) };
                var conflict = await Assert.ThrowsExactlyAsync<StorageException>(() =>
                    storageSeed.ProvisionAsync(enabled.Value, NativeManifest(ns.Value, "Shared key extension", changed), default));
                Assert.AreEqual("storage_type_version_immutable", conflict.Code);

                await storageSeed.ProvisionAsync(enabled.Value,
                    NativeManifest(ns.Value, "Shared key extension", backend, changed with { Version = "2.0.0" }), default);
                var updated = await types.GetExactAsync(targetScope, ns, "backend", default);
                Assert.IsNotNull(updated);
                Assert.AreEqual(installed.Value.Uid, updated.Value.Uid);
                Assert.AreEqual(StorageAvailability.Unavailable, updated.Value.ObservedVersions.Single(item => item.Version == "1.0.0").Availability);
                Assert.AreEqual(StorageAvailability.Ready, updated.Value.ObservedVersions.Single(item => item.Version == "2.0.0").Availability);
                var resolved = await resolver.ResolveAsync(enabled.Value, selector, default);
                Assert.AreEqual("2.0.0", resolved.TargetValue!.Value.GetProperty("version").GetString());
            }
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task SharedKeyAnnouncementRejectsAnInvalidProofBeforeRegistration()
    {
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, new string('s', 43) + "\n");
        try
        {
            await using var factory = EnrollmentFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Agentstration:Extensions:extension.invalid-proof:EnrollmentMode", "SharedKeyFile");
                builder.UseSetting("Agentstration:Extensions:extension.invalid-proof:SharedKeyFile:Path", path);
            });
            var context = await GetBootstrapContextAsync(factory);
            var announcement = new AepEnrollmentAnnouncement(
                Guid.NewGuid(),
                new AepExtensionIdentity("extension.invalid-proof", "Invalid proof", "1.0.0"),
                new Uri("https://invalid-proof.example/"),
                null,
                AepEnrollmentMethod.SharedKeyFile);

            var exception = await Assert.ThrowsAsync<AepEnrollmentException>(() => factory.Services
                .GetRequiredService<AepEnrollmentService>()
                .AnnounceAsync(announcement, new AepEnrollmentProof(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "invalid"), default));

            Assert.AreEqual("shared_key_proof_invalid", exception.Code);
            using var systemScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var registration = await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>().GetExactAsync(
                ResourceScopeRef.Instance,
                ResourceNamespace.Default,
                "extension-invalid-proof",
                default);
            Assert.IsNull(registration);
        }
        finally { File.Delete(path); }
    }
}
