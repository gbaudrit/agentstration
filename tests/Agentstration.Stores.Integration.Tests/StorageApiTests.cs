using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed partial class StorageApiTests : ModelManagementApiTestBase
{
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });

    [TestMethod]
    public async Task BuiltinCatalogIsGovernedAndLocalStorageUsesCanonicalIdentity()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        await factory.Services.GetRequiredService<IWorkspacePlatformResourceProvisioner>().EnsureAllAsync(default);
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        var catalog = await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types");
        var type = catalog!.Value.Single(t => t.Name == StoragePlatformResourceProvisioner.LocalTypeName);
        Assert.AreEqual(ResourceOriginKind.BuiltIn, type.Governance.Origin.Kind);
        Assert.AreEqual(ResourceManagementAuthorityKind.Core, type.Governance.ManagedBy?.Kind);
        Assert.IsTrue(type.ObservedVersions.All(v => v.Availability == StorageAvailability.Ready));
        Assert.AreEqual("1.0.0", type.Definition.PreferredVersion);
        Assert.HasCount(1, type.Definition.Versions);
        Assert.IsTrue(type.Definition.Versions.Single(v => v.Version == "1.0.0").Capabilities.Write);

        using var createdResponse = await client.PostAsJsonAsync("/api/storages",
            new CreateStorageRequest("local-test", Properties(type), ResourceScopeRef.Instance));
        await Status(createdResponse, HttpStatusCode.Created);
        var created = (await createdResponse.Content.ReadFromJsonAsync<StorageResource>())!;
        Assert.AreEqual(ResourceScopeRef.Instance, created.ScopeRef);
        Assert.IsNull(created.Definition.ConnectedService);
        Assert.AreNotEqual(Guid.Empty, created.Uid);
        Assert.IsNotNull(createdResponse.Headers.ETag);
        using var detail = await client.GetAsync(Path(created));
        await Status(detail, HttpStatusCode.OK);
        Assert.AreEqual(createdResponse.Headers.ETag, detail.Headers.ETag);
        var list = await client.GetFromJsonAsync<PagedResponse<StorageResource>>("/api/storages?take=1");
        Assert.HasCount(1, list!.Value);
        using var invalidPage = await client.GetAsync("/api/storages?take=101");
        await Problem(invalidPage, HttpStatusCode.UnprocessableEntity, "storage_page_invalid");
    }

    [TestMethod]
    public async Task StoreProfilePublicationsRemainExactAcrossReservationsAndAdoption()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        await factory.Services.GetRequiredService<IWorkspacePlatformResourceProvisioner>().EnsureAllAsync(default);
        var scope = ResourceScopeRef.Instance;
        SelectConsoleContext(client, scope);
        var catalog = await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types");
        var local = catalog!.Value.Single(type => type.Name == StoragePlatformResourceProvisioner.LocalTypeName);
        using var backendResponse = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("profile-storage", Properties(local), scope));
        await Status(backendResponse, HttpStatusCode.Created);
        var backend = (await backendResponse.Content.ReadFromJsonAsync<StorageResource>())!;
        var storage = new StorageRevisionReference(new(scope, backend.Namespace, backend.Kind, backend.Name), backend.Uid,
            backend.Generation, StorageDigests.Binding(backend.Definition));
        using var choicesResponse = await client.PostAsJsonAsync("/api/store-profiles/compatible-types?scopeRef=%2Finstance", storage);
        await Status(choicesResponse, HttpStatusCode.OK);
        var choice = (await choicesResponse.Content.ReadFromJsonAsync<StoreProfileTypeOption[]>())!.Single(type => type.Type.Version == "1.0.0");
        var ensure = choice.Operations.Single(item => item.Operation == "store.ensure");
        var list = choice.Operations.Single(item => item.Operation == "list");
        Assert.IsFalse(choice.Operations.Any(item => item.Operation == "write_blob"));
        var properties = new StoreProfileProperties("Notes", storage, choice.Type, Empty,
            [ensure, list, .. choice.Operations.Where(item => item.Operation is "read_text" or "read_blob")]);
        using var restrictedResponse = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("restricted-storage",
            Properties(local) with { Envelope = JsonSerializer.SerializeToElement(new { list = false }) }, scope));
        await Status(restrictedResponse, HttpStatusCode.Created);
        var restricted = (await restrictedResponse.Content.ReadFromJsonAsync<StorageResource>())!;
        var restrictedRef = new StorageRevisionReference(new(scope, restricted.Namespace, restricted.Kind, restricted.Name),
            restricted.Uid, restricted.Generation, StorageDigests.Binding(restricted.Definition));
        foreach (var invalid in new[]
        {
            properties with { Operations = [list] },
            properties with { Storage = restrictedRef, Operations = [ensure, list] },
            properties with { Operations = [ensure, new("write_blob", "asc.content/1", "1.0.0")] }
        })
        {
            using var refused = await client.PostAsJsonAsync("/api/stores", new CreateStoreRequest("invalid-local", "Invalid", scope, NewProfile: invalid));
            await Problem(refused, HttpStatusCode.UnprocessableEntity, "store_profile_type_incompatible");
        }
        using var invalidOptions = await client.PostAsJsonAsync("/api/store-profiles", new CreateStoreProfileDefinitionRequest("bad-options",
            properties with { Options = JsonSerializer.SerializeToElement(new { unsupported = true }) }, scope));
        await Problem(invalidOptions, HttpStatusCode.UnprocessableEntity, "store_profile_options_invalid");
        using var invalidGuarantee = await client.PostAsJsonAsync("/api/store-profiles", new CreateStoreProfileDefinitionRequest("bad-guarantee",
            properties with { MinimumDeletionGuarantee = StoreDeletionGuarantee.ActiveData }, scope));
        await Problem(invalidGuarantee, HttpStatusCode.UnprocessableEntity, "store_profile_deletion_guarantee_unavailable");
        using var definition = await client.PostAsJsonAsync("/api/store-profiles", new CreateStoreProfileDefinitionRequest("notes", properties, scope));
        await Status(definition, HttpStatusCode.Created);
        using var publication = await Send(client, HttpMethod.Post, "/api/store-profiles/notes/versions/1.0.0?scopeRef=%2Finstance",
            null, definition.Headers.ETag!.ToString());
        await Status(publication, HttpStatusCode.Created);
        var version = (await publication.Content.ReadFromJsonAsync<StoreProfileVersionResource>())!;
        var reference = StoreProfileManagementService.Reference(version);
        var request = new CreateStoreRequest("notes-first", "First notes", scope, ProfileVersion: reference);
        using var missingProfile = await client.PostAsJsonAsync("/api/stores", request with { ProfileVersion = null });
        await Problem(missingProfile, HttpStatusCode.UnprocessableEntity, "store_invalid");
        using var competingProfile = await client.PostAsJsonAsync("/api/stores", request with { NewProfile = properties });
        await Problem(competingProfile, HttpStatusCode.UnprocessableEntity, "store_invalid");
        using var firstResponse = await client.PostAsJsonAsync("/api/stores", request);
        await Status(firstResponse, HttpStatusCode.Created);
        using var secondResponse = await client.PostAsJsonAsync("/api/stores", request with { Name = "notes-second" });
        await Status(secondResponse, HttpStatusCode.Created);
        var first = (await firstResponse.Content.ReadFromJsonAsync<StoreResource>())!;
        var second = (await secondResponse.Content.ReadFromJsonAsync<StoreResource>())!;
        Assert.AreNotEqual(first.Uid, second.Uid);
        Assert.AreEqual(reference, first.Definition.ProfileVersion);
        Assert.AreEqual(reference, second.Definition.ProfileVersion);
        Assert.AreEqual(storage, first.Definition.Storage);
        using var invalidReference = await client.PostAsJsonAsync("/api/stores",
            request with { Name = "notes-invalid", ProfileVersion = reference with { Uid = Guid.NewGuid() } });
        await Problem(invalidReference, HttpStatusCode.Forbidden, "store_profile_version_unavailable");

        using var renamed = await Send(client, HttpMethod.Put, Path(backend),
            new PutStorageRequest(backend.Definition with { DisplayName = "Renamed" }), backendResponse.Headers.ETag!.ToString());
        await Status(renamed, HttpStatusCode.OK);
        Assert.AreNotEqual(backendResponse.Headers.ETag, renamed.Headers.ETag);
        Assert.AreEqual(storage.Generation, (await renamed.Content.ReadFromJsonAsync<StorageResource>())!.Generation);
        using var updated = await Send(client, HttpMethod.Put, "/api/store-profiles/notes?scopeRef=%2Finstance",
            properties with { DisplayName = "Updated notes" }, definition.Headers.ETag!.ToString());
        await Status(updated, HttpStatusCode.OK);
        using var republished = await Send(client, HttpMethod.Post, "/api/store-profiles/notes/versions/1.1.0?scopeRef=%2Finstance",
            null, updated.Headers.ETag!.ToString());
        await Status(republished, HttpStatusCode.Created);
        var replacement = StoreProfileManagementService.Reference((await republished.Content.ReadFromJsonAsync<StoreProfileVersionResource>())!);
        Assert.AreNotEqual(reference, replacement);
        var retained = await client.GetFromJsonAsync<StoreResource>("/api/stores/notes-first?scopeRef=%2Finstance");
        Assert.AreEqual(reference, retained!.Definition.ProfileVersion);
        using var adoptedResponse = await Send(client, HttpMethod.Put, "/api/stores/notes-first/profile?scopeRef=%2Finstance",
            replacement, firstResponse.Headers.ETag!.ToString());
        await Status(adoptedResponse, HttpStatusCode.OK);
        var adopted = (await adoptedResponse.Content.ReadFromJsonAsync<StoreResource>())!;
        Assert.AreEqual(first.Uid, adopted.Uid);
        Assert.AreEqual(storage, adopted.Definition.Storage);
        Assert.AreEqual(replacement, adopted.Definition.ProfileVersion);
        var original = await client.GetFromJsonAsync<StoreProfileVersionResource>("/api/store-profiles/notes/versions/1.0.0?scopeRef=%2Finstance");
        Assert.AreEqual(reference, StoreProfileManagementService.Reference(original!));
    }

    private static async Task<(StoreProfileProperties Properties, StoreProfileVersionReference Profile)> CreateBindingProfileAsync(
        HttpClient client, bool inspect)
    {
        var catalog = await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types");
        var local = catalog!.Value.Single(type => type.Name == StoragePlatformResourceProvisioner.LocalTypeName);
        using var backendResponse = await client.PostAsJsonAsync("/api/storages",
            new CreateStorageRequest("binding-storage", Properties(local) with
            { Envelope = JsonSerializer.SerializeToElement(new { write = true }) }, ResourceScopeRef.Instance));
        await Status(backendResponse, HttpStatusCode.Created);
        var backend = (await backendResponse.Content.ReadFromJsonAsync<StorageResource>())!;
        var storage = new StorageRevisionReference(new(ResourceScopeRef.Instance, backend.Namespace, backend.Kind, backend.Name), backend.Uid,
            backend.Generation, StorageDigests.Binding(backend.Definition));
        using var choicesResponse = await client.PostAsJsonAsync("/api/store-profiles/compatible-types?scopeRef=%2Finstance", storage);
        await Status(choicesResponse, HttpStatusCode.OK);
        var choice = (await choicesResponse.Content.ReadFromJsonAsync<StoreProfileTypeOption[]>())!.Single(type => type.Type.Version == "1.1.0");
        var operations = choice.Operations.Where(item => inspect || item.Operation != "store.inspect").ToArray();
        var properties = new StoreProfileProperties("Binding notes", storage, choice.Type, Empty, operations);
        using var definition = await client.PostAsJsonAsync("/api/store-profiles",
            new CreateStoreProfileDefinitionRequest("binding-notes", properties, ResourceScopeRef.Instance));
        await Status(definition, HttpStatusCode.Created);
        using var publication = await Send(client, HttpMethod.Post, "/api/store-profiles/binding-notes/versions/1.0.0?scopeRef=%2Finstance",
            null, definition.Headers.ETag!.ToString());
        await Status(publication, HttpStatusCode.Created);
        var profile = StoreProfileManagementService.Reference((await publication.Content.ReadFromJsonAsync<StoreProfileVersionResource>())!);
        return (properties, profile);
    }

    [TestMethod]
    public async Task StoresFromTheSameProfileKeepIndependentContentAfterCoreRestart()
    {
        var root = Directory.CreateTempSubdirectory("store-profile-restart-");
        var scope = ResourceScopeRef.Instance;
        const string key = "notes.txt";
        var firstContent = Convert.ToBase64String("first notes"u8);
        var secondContent = Convert.ToBase64String("second notes"u8);
        try
        {
            StoreResource firstStore;
            StoreResource secondStore;
            StoreResource durable;
            StorageObject retained;
            var clock = new RetirementClock();
            var occurrence = new InitiatorRun(InitiatorKind.User, Guid.NewGuid());
            var until = clock.GetUtcNow().AddHours(1);
            StorageObject firstItem;
            StorageObject secondItem;
            await using (var first = Factory().WithWebHostBuilder(ConfigureCore))
            {
                using var client = first.CreateClient();
                SelectConsoleContext(client, scope);
                var (_, profile) = await CreateBindingProfileAsync(client, inspect: true);
                firstStore = await CreateBoundStoreAsync(client, new(Guid.NewGuid(), "First partition", Profile: profile, ScopeRef: scope));
                secondStore = await CreateBoundStoreAsync(client, new(Guid.NewGuid(), "Second partition", Profile: profile, ScopeRef: scope));
                Assert.AreNotEqual(firstStore.Uid, secondStore.Uid);
                Assert.AreEqual(profile, firstStore.Definition.ProfileVersion);
                Assert.AreEqual(profile, secondStore.Definition.ProfileVersion);
                Assert.AreEqual(firstStore.Definition.Storage, secondStore.Definition.Storage);

                using var caller = first.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
                var gateway = first.Services.GetRequiredService<IStorageContentGateway>();
                var deadline = first.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(1);
                firstItem = await gateway.WriteAsync(Target(firstStore), new("write", deadline, key, firstContent));
                secondItem = await gateway.WriteAsync(Target(secondStore), new("write", deadline, key, secondContent));

                var policy = new StoreBindingPolicy(StoreVisibility.Private, StoreLifetime.Durable, InitiatorIsolationMode.PerInitiatorRun,
                    MinimumRemoval: StoreDeletionGuarantee.ActiveData, RetainUntil: until, RetireOnExpiry: true);
                var context = new StoreBindingResolutionContext(new("Agent", Guid.NewGuid()), Guid.NewGuid(), [],
                    new(InitiatorKind.User, Guid.NewGuid()), occurrence);
                durable = await first.Services.GetRequiredService<StoreBindingService>().ResolveAsync(
                    new(null, profile, policy), scope, ResourceNamespace.Default, context, "Run notes", default);
                var target = new BorrowedStoreReference(Exact(durable), durable.Uid);
                var lifecycle = first.Services.GetRequiredService<StoreRetirementService>();
                var use = new StoreUseLease(Guid.NewGuid(), null);
                await lifecycle.AcquireUseAsync(target, scope, use, default);
                retained = await gateway.WriteAsync(Target(durable), new("write", deadline, key, firstContent));
                await lifecycle.ReleaseUseAsync(target, use.GrantUid, default);
                Assert.AreEqual("retained", (await lifecycle.PreviewAsync(target.Address, default)).BlockReason);
            }

            await using var restarted = Factory().WithWebHostBuilder(ConfigureCore);
            using var resumed = restarted.CreateClient();
            SelectConsoleContext(resumed, scope);
            var firstTarget = await RestoreTargetAsync(firstStore);
            var secondTarget = await RestoreTargetAsync(secondStore);
            using var system = restarted.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var restored = restarted.Services.GetRequiredService<IStorageContentGateway>();
            Assert.AreEqual(firstContent, (await restored.ReadAsync(firstTarget, firstItem.Reference, 0, 100)).ContentBase64);
            Assert.AreEqual(secondContent, (await restored.ReadAsync(secondTarget, secondItem.Reference, 0, 100)).ContentBase64);
            await Assert.ThrowsExactlyAsync<StorageException>(() => restored.ReadAsync(firstTarget, secondItem.Reference, 0, 100));
            await Assert.ThrowsExactlyAsync<StorageException>(() => restored.ReadAsync(secondTarget, firstItem.Reference, 0, 100));

            await VerifyListingAsync(firstTarget, firstItem, firstContent);
            await VerifyListingAsync(secondTarget, secondItem, secondContent);

            var retirement = restarted.Services.GetRequiredService<StoreRetirementService>();
            var stores = restarted.Services.GetRequiredService<StoreService>();
            clock.Advance(TimeSpan.FromMinutes(59));
            await retirement.ReconcileExpiredAsync(default);
            var held = (await stores.GetAsync(scope, durable.Namespace, durable.Name, default)).Value;
            Assert.AreEqual(occurrence, held.Provisioning!.ResolutionKey!.InitiatorRun);
            Assert.AreEqual("retained", (await retirement.PreviewAsync(Exact(held), default)).BlockReason);
            await VerifyListingAsync(Target(held), retained, firstContent);
            clock.Advance(TimeSpan.FromMinutes(1));
            await retirement.ReconcileExpiredAsync(default);
            var retired = (await stores.GetAsync(scope, durable.Namespace, durable.Name, default)).Value;
            Assert.AreEqual(durable.Uid, retired.Uid);
            Assert.AreEqual(ProvisioningState.Canceled, retired.Status.ProvisioningState);
            Assert.AreEqual("retired", retired.Provisioning!.Observation);
            await VerifyListingAsync(secondTarget, secondItem, secondContent);

            async Task VerifyListingAsync(StorageContentRequest target, StorageObject expected, string content)
            {
                var listed = (await restored.ListAsync(target, "", 10)).Objects.Single();
                Assert.AreEqual(expected.Key, listed.Key);
                Assert.AreEqual(expected.Version, listed.Version);
                Assert.AreEqual(expected.Sha256, listed.Sha256);
                Assert.AreEqual(content, (await restored.ReadAsync(target, listed.Reference, 0, 100)).ContentBase64);
            }

            void ConfigureCore(IWebHostBuilder builder)
            {
                ConfigurePersistentCore(builder, root.FullName);
                builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
            }

            async Task<StorageContentRequest> RestoreTargetAsync(StoreResource expected)
            {
                using var observed = await resumed.PostAsync($"/api/stores/{expected.Name}/provisioning?scopeRef=%2Finstance", null);
                await Status(observed, HttpStatusCode.OK);
                var store = (await observed.Content.ReadFromJsonAsync<StoreResource>())!;
                Assert.AreEqual(ProvisioningState.Succeeded, store.Status.ProvisioningState);
                Assert.AreEqual(expected.Uid, store.Uid);
                Assert.AreEqual(expected.Definition.ProfileVersion, store.Definition.ProfileVersion);
                Assert.AreEqual(expected.Definition.Storage, store.Definition.Storage);
                return Target(store);
            }

            StorageContentRequest Target(StoreResource store) => new(store.Definition.Storage, new(scope, store.Address), new(Write: true))
            { ManagedStore = new(new(scope, store.Namespace, store.Kind, store.Name), store.Uid) };
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task RestoredInstallationReusesItsAllocationOnTheSharedBackend()
    {
        var root = Directory.CreateTempSubdirectory("store-installation-restore-");
        try
        {
            var originalDirectory = root.CreateSubdirectory("original");
            var restoredDirectory = System.IO.Path.Combine(root.FullName, "restored");
            var otherDirectory = root.CreateSubdirectory("independent");
            var backend = root.CreateSubdirectory("shared-storage").FullName;
            var scope = ResourceScopeRef.Instance;
            var binding = Guid.NewGuid();
            var content = Convert.ToBase64String("original installation"u8);
            StoreResource originalStore;
            StoreProfileVersionReference originalProfile;
            StorageObject originalItem;
            InstallationUid originalIdentity;
            await using (var original = Factory().WithWebHostBuilder(builder => ConfigurePersistentCore(builder, originalDirectory.FullName, backend)))
            {
                using var client = original.CreateClient();
                SelectConsoleContext(client, scope);
                var (_, profile) = await CreateBindingProfileAsync(client, inspect: true);
                originalProfile = profile;
                originalStore = await CreateBoundStoreAsync(client, new(binding, "Notes", Profile: profile, ScopeRef: scope));
                using var caller = original.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
                originalIdentity = await original.Services.GetRequiredService<IInstallationIdentity>().ReadAsync(default);
                var deadline = original.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(1);
                originalItem = await original.Services.GetRequiredService<IStorageContentGateway>()
                    .WriteAsync(Target(originalStore), new("write", deadline, "notes.txt", content));
            }

            // Restore the Core files in a different directory while leaving the backend in place.
            originalDirectory.MoveTo(restoredDirectory);
            await using (var independent = Factory().WithWebHostBuilder(builder => ConfigurePersistentCore(builder, otherDirectory.FullName, backend)))
            {
                using var client = independent.CreateClient();
                SelectConsoleContext(client, scope);
                var (_, profile) = await CreateBindingProfileAsync(client, inspect: true);
                var otherStore = await CreateBoundStoreAsync(client, new(binding, "Notes", Profile: profile, ScopeRef: scope));
                Assert.AreNotEqual(originalStore.Uid, otherStore.Uid);
                using var caller = independent.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
                Assert.AreNotEqual(originalIdentity, await independent.Services.GetRequiredService<IInstallationIdentity>().ReadAsync(default));
                var gateway = independent.Services.GetRequiredService<IStorageContentGateway>();
                Assert.IsEmpty((await gateway.ListAsync(Target(otherStore), "", 10)).Objects);
                await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.ReadAsync(Target(otherStore), originalItem.Reference, 0, 100));
            }

            await using var restored = Factory().WithWebHostBuilder(builder => ConfigurePersistentCore(builder, restoredDirectory, backend));
            using var resumed = restored.CreateClient();
            SelectConsoleContext(resumed, scope);
            var recovered = await CreateBoundStoreAsync(resumed, new(binding, "Notes", Profile: originalProfile, ScopeRef: scope));
            Assert.AreEqual(originalStore.Uid, recovered.Uid);
            Assert.AreEqual(originalStore.Provisioning!.ResolutionKey, recovered.Provisioning!.ResolutionKey);
            using var system = restored.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            Assert.AreEqual(originalIdentity, await restored.Services.GetRequiredService<IInstallationIdentity>().ReadAsync(default));
            var item = await restored.Services.GetRequiredService<IStorageContentGateway>().ReadAsync(Target(recovered), originalItem.Reference, 0, 100);
            Assert.AreEqual(content, item.ContentBase64);

            StorageContentRequest Target(StoreResource store) => new(store.Definition.Storage, new(scope, store.Address), new(Write: true))
            { ManagedStore = new(new(scope, store.Namespace, store.Kind, store.Name), store.Uid) };
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task StoreRetirementRecoversALostDeleteReplyWithoutAllowingLateWrites()
    {
        var root = Directory.CreateTempSubdirectory("store-retirement-restart-");
        try
        {
            var scope = ResourceScopeRef.Instance;
            var clock = new RetirementClock();
            StoreResource store;
            StoreProfileVersionReference profile;
            await using (var first = Factory().WithWebHostBuilder(builder =>
            {
                ConfigurePersistentCore(builder, root.FullName);
                builder.ConfigureServices(services =>
                {
                    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                    var allocation = services.Single(service => service.ServiceType == typeof(IStoreAllocation));
                    services.Replace(ServiceDescriptor.Singleton<IStoreAllocation>(provider =>
                        new LostDeleteReply((IStoreAllocation)allocation.ImplementationFactory!(provider))));
                });
            }))
            {
                using var client = first.CreateClient();
                SelectConsoleContext(client, scope);
                (_, profile) = await CreateBindingProfileAsync(client, inspect: true);
                store = await CreateBoundStoreAsync(client, new(Guid.NewGuid(), "Retiring notes", Profile: profile, ScopeRef: scope));
                var uri = $"/api/stores/{store.Name}?scopeRef=%2Finstance";
                using var resource = await client.GetAsync(uri);
                using var retired = await Send(client, HttpMethod.Post, $"/api/stores/{store.Name}/retirement?scopeRef=%2Finstance",
                    null, resource.Headers.ETag!.ToString());
                await Status(retired, HttpStatusCode.Accepted);
                var pending = (await retired.Content.ReadFromJsonAsync<StoreResource>())!;
                Assert.IsFalse(pending.Definition.Enabled);
                Assert.AreEqual(ProvisioningState.Deleting, pending.Status.ProvisioningState);
                Assert.AreEqual("retirement-uncertain", pending.Provisioning!.Observation);
            }

            clock.Advance(TimeSpan.FromSeconds(3));
            await using var restarted = Factory().WithWebHostBuilder(builder =>
            {
                ConfigurePersistentCore(builder, root.FullName);
                builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
            });
            using var resumed = restarted.CreateClient();
            SelectConsoleContext(resumed, scope);
            var retirementUri = $"/api/stores/{store.Name}/retirement?scopeRef=%2Finstance";
            using var observed = await resumed.GetAsync($"/api/stores/{store.Name}?scopeRef=%2Finstance");
            var address = new ScopedResourceAddress(scope, store.Namespace, store.Kind, store.Name);
            using (restarted.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            {
                var target = new StorageContentRequest(store.Definition.Storage, new(scope, store.Address), new(Write: true))
                { ManagedStore = new(address, store.Uid) };
                var gateway = restarted.Services.GetRequiredService<IStorageContentGateway>();
                var lateWrite = new StorageWrite("late", clock.GetUtcNow().AddMinutes(1), "late.txt", Convert.ToBase64String("late"u8));
                await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.WriteAsync(target, lateWrite));
                var identity = await restarted.Services.GetRequiredService<IInstallationIdentity>().ReadAsync(default);
                var snapshot = (await restarted.Services.GetRequiredService<StoreProfileManagementService>()
                    .ResolveAsync(profile, new(scope, store.Address), default)).Snapshot;
                var lateEnsure = await restarted.Services.GetRequiredService<IStoreAllocation>().EnsureAsync(identity, store, snapshot, default);
                Assert.AreEqual(StoreAllocationObservation.Missing, lateEnsure);
            }
            using var retry = await Send(resumed, HttpMethod.Post, retirementUri, null, observed.Headers.ETag!.ToString());
            await Status(retry, HttpStatusCode.OK);
            var completed = (await retry.Content.ReadFromJsonAsync<StoreResource>())!;
            Assert.AreEqual(store.Uid, completed.Uid);
            Assert.AreEqual(ProvisioningState.Canceled, completed.Status.ProvisioningState);
            Assert.AreEqual("retired", completed.Provisioning!.Observation);
            Assert.IsFalse(root.EnumerateFiles("objects.json", SearchOption.AllDirectories).Any());
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class RetirementClock : TimeProvider
    {
        private DateTimeOffset now = TimeProvider.System.GetUtcNow();

        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private sealed class LostDeleteReply(IStoreAllocation inner) : IStoreAllocation
    {
        public Task<StoreAllocationObservation> EnsureAsync(InstallationUid installation, StoreResource store,
            StoreProfileSnapshot profile, CancellationToken ct) => inner.EnsureAsync(installation, store, profile, ct);

        public Task<StoreAllocationObservation> InspectAsync(InstallationUid installation, StoreResource store,
            StoreProfileSnapshot profile, CancellationToken ct) => inner.InspectAsync(installation, store, profile, ct);

        public async Task<StoreAllocationObservation> DeleteAsync(InstallationUid installation, StoreResource store,
            StoreProfileSnapshot profile, CancellationToken ct)
        {
            var outcome = await inner.DeleteAsync(installation, store, profile, ct);
            Assert.AreEqual(StoreAllocationObservation.Deleted, outcome);
            return StoreAllocationObservation.Uncertain;
        }
    }

    private static async Task<StoreResource> CreateBoundStoreAsync(HttpClient client, ManualStoreBindingRequest request)
    {
        using var response = await client.PostAsJsonAsync("/api/stores/bindings", request);
        await Status(response, HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<StoreResource>())!;
    }

    private static void ConfigurePersistentCore(IWebHostBuilder builder, string directory, string? storageDirectory = null) => builder
        .UseSetting("Data:Directory", directory)
        .UseSetting("Data:WorkPlanePath", System.IO.Path.Combine(directory, "work.db"))
        .UseSetting("Data:FlowPath", System.IO.Path.Combine(directory, "flow.db"))
        .UseSetting("Data:RuntimePath", System.IO.Path.Combine(directory, "runtime.db"))
        .UseSetting("Data:ControlPlanePath", System.IO.Path.Combine(directory, "control-plane.db"))
        .UseSetting("ConnectionStrings:Identity", "Data Source=" + System.IO.Path.Combine(directory, "identity.db"))
        .UseSetting("Agentstration:Authentication:DataProtectionKeysPath", System.IO.Path.Combine(directory, "keys"))
        .UseSetting(LocalStorageOptions.ConfigurationKey, storageDirectory ?? System.IO.Path.Combine(directory, "storage"));

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LocalStoreUseRefusesMissingOrReplacedAllocations(bool inspect)
    {
        var root = Directory.CreateTempSubdirectory("store-allocation-");
        try
        {
            StoreResource store;
            string directory;
            await using (var factory = Factory().WithWebHostBuilder(builder => ConfigurePersistentCore(builder, root.FullName)))
            {
                using var client = factory.CreateClient();
                SelectConsoleContext(client, ResourceScopeRef.Instance);
                var (properties, profile) = await CreateBindingProfileAsync(client, inspect);
                var request = new ManualStoreBindingRequest(Guid.NewGuid(), "Bound notes", Profile: profile, ScopeRef: ResourceScopeRef.Instance);
                using var created = await client.PostAsJsonAsync("/api/stores/bindings", request);
                await Status(created, HttpStatusCode.OK);
                store = (await created.Content.ReadFromJsonAsync<StoreResource>())!;
                var marker = root.EnumerateFiles("store-configuration.json", SearchOption.AllDirectories).Single();
                directory = marker.Directory!.FullName;
                var target = new StorageContentRequest(properties.Storage, new(ResourceScopeRef.Instance, store.Address), new(Write: true))
                { ManagedStore = new(new(ResourceScopeRef.Instance, store.Namespace, store.Kind, store.Name), store.Uid) };
                var actor = await GetBootstrapContextAsync(factory);
                using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor))
                {
                    var gateway = factory.Services.GetRequiredService<IStorageContentGateway>();
                    var deadline = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(1);
                    var write = new StorageWrite("original", deadline, "notes.txt", Convert.ToBase64String("original"u8));
                    var original = await gateway.WriteAsync(target, write);
                    var replacement = write with { RequestId = "replacement", Key = "other.txt" };
                    foreach (var file in new[] { marker.FullName, System.IO.Path.Combine(directory, "objects.json") })
                    {
                        File.Move(file, file + ".missing");
                        await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.WriteAsync(target, replacement));
                        await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.ListAsync(target, "", 10));
                        Assert.IsFalse(File.Exists(file));
                        File.Move(file + ".missing", file);
                    }
                    var proof = await File.ReadAllTextAsync(marker.FullName);
                    await File.WriteAllTextAsync(marker.FullName, new string('0', proof.Length));
                    await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.WriteAsync(target, replacement));
                    await File.WriteAllTextAsync(marker.FullName, proof);
                    Assert.AreEqual(write.ContentBase64, (await gateway.ReadAsync(target, original.Reference, 0, 100)).ContentBase64);
                    Directory.Move(directory, directory + ".missing");
                    await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.WriteAsync(target, replacement));
                    await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.RetireAsync(target, original));
                    Assert.IsFalse(Directory.Exists(directory));
                    await gateway.WriteAsync(target with { ManagedStore = null }, replacement);
                }
                if (!inspect) return;
                using var replayed = await client.PostAsJsonAsync("/api/stores/bindings", request);
                await Status(replayed, HttpStatusCode.Conflict);
                var failed = (await replayed.Content.ReadFromJsonAsync<StoreResource>())!;
                Assert.AreEqual(ProvisioningState.Failed, failed.Status.ProvisioningState);
                var persisted = (await client.GetFromJsonAsync<StoreResource>($"/api/stores/{store.Name}?scopeRef=%2Finstance"))!;
                Assert.AreEqual(failed.Status.ProvisioningState, persisted.Status.ProvisioningState);
                Assert.AreEqual(store.Generation, persisted.Generation);
                await AssertMissingAsync(client, store, directory);
            }

            // A new Core with the same control plane must remember the loss and never replay ensure.
            await using var restarted = Factory().WithWebHostBuilder(builder => ConfigurePersistentCore(builder, root.FullName));
            using var resumed = restarted.CreateClient();
            SelectConsoleContext(resumed, ResourceScopeRef.Instance);
            await AssertMissingAsync(resumed, store, directory);
        }
        finally { root.Delete(recursive: true); }

        static async Task AssertMissingAsync(HttpClient client, StoreResource store, string directory)
        {
            var uri = $"/api/stores/{store.Name}";
            using var response = await client.PostAsync(uri + "/provisioning?scopeRef=%2Finstance", null);
            await Status(response, HttpStatusCode.OK);
            var observed = (await response.Content.ReadFromJsonAsync<StoreResource>())!;
            var persisted = (await client.GetFromJsonAsync<StoreResource>(uri + "?scopeRef=%2Finstance"))!;
            Assert.AreEqual(ProvisioningState.Failed, observed.Status.ProvisioningState);
            Assert.AreEqual(ProvisioningState.Failed, persisted.Status.ProvisioningState);
            Assert.AreEqual("previous-allocation-unavailable", persisted.Provisioning!.Observation);
            Assert.AreEqual(store.Uid, persisted.Uid);
            Assert.IsFalse(Directory.Exists(directory));
        }
    }

    [TestMethod]
    public async Task LocalInventoryMustMatchItsAllocationForAccessAndRetirement()
    {
        var root = Directory.CreateTempSubdirectory("store-restore-");
        try
        {
            await using var factory = Factory().WithWebHostBuilder(builder =>
                builder.UseSetting(LocalStorageOptions.ConfigurationKey, System.IO.Path.Combine(root.FullName, "storage")));
            using var client = factory.CreateClient();
            var scope = ResourceScopeRef.Instance;
            SelectConsoleContext(client, scope);
            // Without optional inspection, content operations must still enforce ownership under the provider lock.
            var (properties, profile) = await CreateBindingProfileAsync(client, inspect: false);
            var first = await CreateAsync();
            var marker = root.EnumerateFiles("store-configuration.json", SearchOption.AllDirectories).Single();
            var inventory = System.IO.Path.Combine(marker.Directory!.FullName, "objects.json");
            var retired = System.IO.Path.Combine(marker.Directory.FullName, "retired-store");
            var second = await CreateAsync();
            var other = root.EnumerateFiles("objects.json", SearchOption.AllDirectories).Single(file => file.FullName != inventory);
            var target = Target(first);
            var actor = await GetBootstrapContextAsync(factory);
            using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
            var gateway = factory.Services.GetRequiredService<IStorageContentGateway>();
            var deadline = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(1);
            var write = new StorageWrite("original", deadline, "first.txt", Convert.ToBase64String("first"u8));
            var original = await gateway.WriteAsync(target, write);
            await gateway.WriteAsync(Target(second), write with { Key = "second.txt" });
            var profileStore = factory.Services.GetRequiredService<StoreProfileManagementService>();
            var snapshot = (await profileStore.ResolveAsync(profile, new(scope, first.Address), default)).Snapshot;
            var identity = await factory.Services.GetRequiredService<IInstallationIdentity>().ReadAsync(default);
            var allocation = factory.Services.GetRequiredService<IStoreAllocation>();
            var saved = await File.ReadAllBytesAsync(inventory);
            File.Copy(other.FullName, inventory, overwrite: true);
            await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.ListAsync(target, "", 10));
            await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.ReadAsync(target, original.Reference, 0, 100));
            await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.WriteAsync(target, write));
            await Assert.ThrowsExactlyAsync<StorageException>(() => gateway.RetireAsync(target, original));
            Assert.AreEqual(StoreAllocationObservation.Conflict, await allocation.EnsureAsync(identity, first, snapshot, default));
            Assert.AreEqual(StoreAllocationObservation.Conflict, await allocation.DeleteAsync(identity, first, snapshot, default));
            Assert.IsFalse(File.Exists(retired));
            CollectionAssert.AreEqual(await File.ReadAllBytesAsync(other.FullName), await File.ReadAllBytesAsync(inventory));
            await File.WriteAllBytesAsync(inventory, saved);
            Assert.AreEqual(write.ContentBase64, (await gateway.ReadAsync(target, original.Reference, 0, 100)).ContentBase64);

            // Missing proof cannot authorize a fresh deletion. A matching, pre-existing fence can complete a prior delete.
            var proof = await File.ReadAllTextAsync(marker.FullName);
            File.Delete(marker.FullName);
            Assert.AreEqual(StoreAllocationObservation.Conflict, await allocation.DeleteAsync(identity, first, snapshot, default));
            Assert.IsFalse(File.Exists(retired));
            await File.WriteAllTextAsync(retired, "foreign");
            Assert.AreEqual(StoreAllocationObservation.Conflict, await allocation.DeleteAsync(identity, first, snapshot, default));
            CollectionAssert.AreEqual(saved, await File.ReadAllBytesAsync(inventory));
            await File.WriteAllTextAsync(retired, proof);
            Assert.AreEqual(StoreAllocationObservation.Deleted, await allocation.DeleteAsync(identity, first, snapshot, default));
            Assert.IsFalse(File.Exists(inventory));
            Assert.AreEqual(StoreAllocationObservation.Deleted, await allocation.DeleteAsync(identity, first, snapshot, default));

            // Total absence is also safe to fence and must prevent a delayed ensure.
            Directory.Delete(other.Directory!.FullName, recursive: true);
            Assert.AreEqual(StoreAllocationObservation.Deleted, await allocation.DeleteAsync(identity, second, snapshot, default));
            Assert.AreEqual(StoreAllocationObservation.Missing, await allocation.EnsureAsync(identity, second, snapshot, default));

            async Task<StoreResource> CreateAsync()
            {
                var request = new ManualStoreBindingRequest(Guid.NewGuid(), "Bound notes", Profile: profile, ScopeRef: scope);
                using var result = await client.PostAsJsonAsync("/api/stores/bindings", request);
                await Status(result, HttpStatusCode.OK);
                return (await result.Content.ReadFromJsonAsync<StoreResource>())!;
            }

            StorageContentRequest Target(StoreResource store) => new(properties.Storage, new(scope, store.Address), new(Write: true))
            { ManagedStore = new(new(scope, store.Namespace, store.Kind, store.Name), store.Uid) };
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task StoreBindingPreviewIsReadOnlyAndConcurrentReservationsUseTheSameAllocation()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        await factory.Services.GetRequiredService<IWorkspacePlatformResourceProvisioner>().EnsureAllAsync(default);
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        var (properties, profile) = await CreateBindingProfileAsync(client, inspect: true);
        var storage = properties.Storage;
        var request = new ManualStoreBindingRequest(Guid.NewGuid(), "Bound notes", Profile: profile, ScopeRef: ResourceScopeRef.Instance);
        using var previewResponse = await client.PostAsJsonAsync("/api/stores/bindings/preview", request);
        await Status(previewResponse, HttpStatusCode.OK);
        var preview = (await previewResponse.Content.ReadFromJsonAsync<StoreBindingPreview>())!;
        Assert.IsNull(preview.StoreUid);
        Assert.IsFalse(preview.Borrows);
        using var absent = await client.GetAsync($"/api/stores/{preview.Target.Name}?scopeRef=%2Finstance");
        await Problem(absent, HttpStatusCode.NotFound, "store_not_found");

        var namespaced = request with { Namespace = new ResourceNamespace("another") };
        var concurrent = await Task.WhenAll(client.PostAsJsonAsync("/api/stores/bindings", request),
            client.PostAsJsonAsync("/api/stores/bindings", request), client.PostAsJsonAsync("/api/stores/bindings", namespaced));
        foreach (var response in concurrent)
        {
            using (response)
                Assert.IsTrue(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        }
        using var backend = await client.GetAsync("/api/storages/binding-storage?scopeRef=%2Finstance");
        await Status(backend, HttpStatusCode.OK);
        var originalStorage = (await backend.Content.ReadFromJsonAsync<StorageResource>())!;
        using var renamed = await Send(client, HttpMethod.Put, Path(originalStorage),
            new PutStorageRequest(originalStorage.Definition with { DisplayName = "Renamed" }), backend.Headers.ETag!.ToString());
        await Status(renamed, HttpStatusCode.OK);
        using var rebound = await Send(client, HttpMethod.Post, Path(originalStorage, "/reconcile"),
            new ReconcileStorageRequest(originalStorage.Definition with { Envelope = Empty }), renamed.Headers.ETag!.ToString());
        await Problem(rebound, HttpStatusCode.Conflict, "storage_in_use");

        using var recoveredResponse = await client.PostAsJsonAsync("/api/stores/bindings", request);
        await Status(recoveredResponse, HttpStatusCode.OK);
        var recovered = (await recoveredResponse.Content.ReadFromJsonAsync<StoreResource>())!;
        Assert.AreEqual(preview.Target.Name, recovered.Name);
        using var repeated = await client.PostAsJsonAsync("/api/stores/bindings", namespaced);
        await Status(repeated, HttpStatusCode.OK);
        var separate = (await repeated.Content.ReadFromJsonAsync<StoreResource>())!;
        Assert.AreNotEqual(recovered.Uid, separate.Uid);
        Assert.AreNotEqual(recovered.Provisioning!.ResolutionKey, separate.Provisioning!.ResolutionKey);
        Assert.AreEqual(namespaced.Namespace, separate.Provisioning.ResolutionKey!.OwningNamespace);
        Assert.AreEqual(separate.Name, StoreBindingIdentity.AddressName(separate.Provisioning.ResolutionKey));
        Assert.AreEqual("ready", recovered.Provisioning?.Observation);
        Assert.AreEqual(ProvisioningState.Succeeded, recovered.Status.ProvisioningState);
        using var borrowedResponse = await client.PostAsJsonAsync("/api/stores/bindings",
            request with { BindingUid = Guid.NewGuid(), Existing = new(preview.Target, recovered.Uid), Profile = null });
        await Status(borrowedResponse, HttpStatusCode.OK);
        var borrowed = (await borrowedResponse.Content.ReadFromJsonAsync<StoreResource>())!;
        Assert.AreEqual(recovered.Uid, borrowed.Uid);
        Assert.AreEqual(recovered.Provisioning!.ResolutionKey, borrowed.Provisioning!.ResolutionKey);

        using var anotherResponse = await client.PostAsJsonAsync("/api/stores/bindings", request with { BindingUid = Guid.NewGuid() });
        await Status(anotherResponse, HttpStatusCode.OK);
        var another = (await anotherResponse.Content.ReadFromJsonAsync<StoreResource>())!;
        Assert.AreNotEqual(recovered.Uid, another.Uid);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var gateway = factory.Services.GetRequiredService<IStorageContentGateway>();
            var firstTarget = new StorageContentRequest(storage, new(ResourceScopeRef.Instance, recovered.Address), new(Write: true))
            { ManagedStore = new(preview.Target, recovered.Uid) };
            var otherTarget = firstTarget with
            { ManagedStore = new(new(ResourceScopeRef.Instance, another.Namespace, another.Kind, another.Name), another.Uid) };
            var deadline = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(1);
            var firstData = Convert.ToBase64String(Encoding.UTF8.GetBytes("first partition"));
            var otherData = Convert.ToBase64String(Encoding.UTF8.GetBytes("other partition"));
            var firstItem = await gateway.WriteAsync(firstTarget, new("write", deadline, "common.json", firstData));
            var otherItem = await gateway.WriteAsync(otherTarget, new("write", deadline, "common.json", otherData));
            Assert.AreEqual(firstData, (await gateway.ReadAsync(firstTarget, firstItem.Reference, 0, 100)).ContentBase64);
            Assert.AreEqual(otherData, (await gateway.ReadAsync(otherTarget, otherItem.Reference, 0, 100)).ContentBase64);
            await Assert.ThrowsAsync<StorageException>(() => gateway.ReadAsync(firstTarget, otherItem.Reference, 0, 100));
            Assert.HasCount(1, (await gateway.ListAsync(firstTarget, "", 10)).Objects);
            Assert.HasCount(1, (await gateway.ListAsync(otherTarget, "", 10)).Objects);
            Assert.IsEmpty((await gateway.ListAsync(firstTarget with { ManagedStore = null }, "", 10)).Objects);
        }

        using var optionalInspection = await client.PostAsJsonAsync("/api/store-profiles", new CreateStoreProfileDefinitionRequest(
            "binding-without-inspection", properties with
            { Operations = properties.Operations.Where(item => item.Operation != "store.inspect").ToArray() }, ResourceScopeRef.Instance));
        await Status(optionalInspection, HttpStatusCode.Created);
        using var publishedWithoutInspection = await Send(client, HttpMethod.Post,
            "/api/store-profiles/binding-without-inspection/versions/1.0.0?scopeRef=%2Finstance", null, optionalInspection.Headers.ETag!.ToString());
        await Status(publishedWithoutInspection, HttpStatusCode.Created);
        var withoutInspection = StoreProfileManagementService.Reference((await publishedWithoutInspection.Content.ReadFromJsonAsync<StoreProfileVersionResource>())!);
        using var provisioned = await client.PostAsJsonAsync("/api/stores/bindings", request with { BindingUid = Guid.NewGuid(), Profile = withoutInspection });
        await Status(provisioned, HttpStatusCode.OK);
        var withoutObservation = (await provisioned.Content.ReadFromJsonAsync<StoreResource>())!;
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var gateway = factory.Services.GetRequiredService<IStorageContentGateway>();
            var address = new ScopedResourceAddress(ResourceScopeRef.Instance, withoutObservation.Namespace, withoutObservation.Kind, withoutObservation.Name);
            var target = new StorageContentRequest(storage, new(ResourceScopeRef.Instance, withoutObservation.Address), new(Write: true))
            { ManagedStore = new(address, withoutObservation.Uid) };
            var deadline = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(1);
            var data = Convert.ToBase64String(Encoding.UTF8.GetBytes("a Store with optional inspection"));
            var item = await gateway.WriteAsync(target, new("write", deadline, "test.json", data));
            Assert.AreEqual(data, (await gateway.ReadAsync(target, item.Reference, 0, 100)).ContentBase64);
        }

        var retiringAddress = new ScopedResourceAddress(ResourceScopeRef.Instance, another.Namespace, another.Kind, another.Name);
        var use = new BorrowedStoreReference(retiringAddress, another.Uid);
        var grant = new StoreUseLease(Guid.NewGuid(), null);
        var retirement = factory.Services.GetRequiredService<StoreRetirementService>();
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            await retirement.AcquireUseAsync(use, ResourceScopeRef.Instance, grant, default);
        var uri = $"/api/stores/{another.Name}?scopeRef=%2Finstance";
        var retiringUri = $"/api/stores/{another.Name}/retirement?scopeRef=%2Finstance";
        using var held = await client.GetAsync(uri);
        var blocked = await client.GetFromJsonAsync<StoreRetirementPreview>(retiringUri);
        Assert.AreEqual(1, blocked!.ActiveReferences);
        Assert.AreEqual("referenced", blocked.BlockReason);
        using var refused = await Send(client, HttpMethod.Post, retiringUri, null, held.Headers.ETag!.ToString());
        await Problem(refused, HttpStatusCode.Conflict, "store_retirement_referenced");
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            await retirement.ReleaseUseAsync(use, grant.GrantUid, default);
        using var released = await client.GetAsync(uri);
        var storeService = factory.Services.GetRequiredService<StoreService>();
        StoredResource<StoreResource> previous;
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            previous = await storeService.GetAsync(ResourceScopeRef.Instance, another.Namespace, another.Name, default);
        using var deleted = await Send(client, HttpMethod.Post, retiringUri, null, released.Headers.ETag!.ToString());
        await Status(deleted, HttpStatusCode.OK);
        var retired = (await deleted.Content.ReadFromJsonAsync<StoreResource>())!;
        Assert.AreEqual(another.Uid, retired.Uid);
        Assert.IsFalse(retired.Definition.Enabled);
        Assert.AreEqual(ProvisioningState.Canceled, retired.Status.ProvisioningState);
        using var retry = await Send(client, HttpMethod.Post, retiringUri, null, deleted.Headers.ETag!.ToString());
        await Status(retry, HttpStatusCode.OK);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var profileStore = factory.Services.GetRequiredService<StoreProfileManagementService>();
            var exact = await profileStore.ResolveAsync(profile, new(ResourceScopeRef.Instance, another.Address), default);
            var identity = await factory.Services.GetRequiredService<IInstallationIdentity>().ReadAsync(default);
            var allocation = factory.Services.GetRequiredService<IStoreAllocation>();
            var lateEnsure = await allocation.EnsureAsync(identity, another, exact.Snapshot, default);
            Assert.AreEqual(StoreAllocationObservation.Missing, lateEnsure);
            var bindings = factory.Services.GetRequiredService<StoreBindingService>();
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => bindings.ReconcileManualAsync(previous, default));
            var final = await storeService.GetAsync(ResourceScopeRef.Instance, another.Namespace, another.Name, default);
            Assert.AreEqual(ProvisioningState.Canceled, final.Value.Status.ProvisioningState);
        }
    }

    [TestMethod]
    public async Task HttpUpdatesRequireETagAndExplicitReconciliation()
    {
        // Development throws on JSON binding failures before the Storage handlers execute.
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true)));
        using var client = factory.CreateClient();
        var scope = await TenantScope(client);
        SelectConsoleContext(client, scope);
        var type = await CreateType(client, scope);
        var create = new CreateStorageRequest("concurrent", Properties(type), scope);
        var obsolete = JsonSerializer.SerializeToNode(create, JsonSerializerOptions.Web)!;
        obsolete["properties"]!["collections"] = JsonSerializer.SerializeToNode(new[] { new { name = "retired-collection" } });
        using var rejected = await client.PostAsJsonAsync("/api/storages", obsolete);
        await InvalidStorageBody(rejected);
        using var missingName = await client.GetAsync($"/api/storages/concurrent?scopeRef={Uri.EscapeDataString(scope.Value)}");
        await Status(missingName, HttpStatusCode.NotFound);

        using var response = await client.PostAsJsonAsync("/api/storages", create);
        await Status(response, HttpStatusCode.Created);
        var resource = (await response.Content.ReadFromJsonAsync<StorageResource>())!;
        var edit = JsonSerializer.SerializeToNode(new PutStorageRequest(resource.Definition), JsonSerializerOptions.Web)!;
        edit["properties"]!["Collections"] = new System.Text.Json.Nodes.JsonArray();
        using var update = await Send(client, HttpMethod.Put, Path(resource), edit, resource.ETag!);
        await InvalidStorageBody(update);
        using var reconcile = await Send(client, HttpMethod.Post, Path(resource, "/reconcile"), edit, resource.ETag!);
        await InvalidStorageBody(reconcile);
        Assert.AreEqual(resource.ETag, (await client.GetFromJsonAsync<StorageResource>(Path(resource)))!.ETag);
        Assert.IsEmpty((await client.GetFromJsonAsync<PagedResponse<StoreResource>>("/api/stores"))!.Value);
        using var missing = await client.PutAsJsonAsync(Path(resource), new PutStorageRequest(resource.Definition));
        await Problem(missing, (HttpStatusCode)428, "storage_etag_required");
        using var first = await Send(client, HttpMethod.Put, Path(resource), new PutStorageRequest(resource.Definition with { DisplayName = "Changed" }), resource.ETag!);
        await Status(first, HttpStatusCode.OK);
        using var stale = await Send(client, HttpMethod.Put, Path(resource), new PutStorageRequest(resource.Definition), resource.ETag!);
        await Problem(stale, HttpStatusCode.Conflict, "storage_version_conflict");
        using var noBinding = await Send(client, HttpMethod.Put, Path(resource), new PutStorageRequest(resource.Definition with { Type = resource.Definition.Type with { Version = "2.0.0" } }), first.Headers.ETag!.ToString());
        await Problem(noBinding, HttpStatusCode.Conflict, "storage_reconciliation_required");
        using var observe = await Send(client, HttpMethod.Post, Path(resource, "/reconcile"), new ReconcileStorageRequest(), first.Headers.ETag!.ToString());
        await Status(observe, HttpStatusCode.OK);
        using var disable = await Send(client, HttpMethod.Post, Path(resource, "/deactivate"), null, observe.Headers.ETag!.ToString());
        await Status(disable, HttpStatusCode.OK);
        Assert.AreEqual(StorageAvailability.Disabled, (await disable.Content.ReadFromJsonAsync<StorageResource>())!.ObservedState?.Availability);
        using var missingResource = await client.GetAsync($"/api/storages/missing?scopeRef={Uri.EscapeDataString(scope.Value)}");
        await Problem(missingResource, HttpStatusCode.NotFound, "storage_not_found");
    }

    [TestMethod]
    public async Task RemoteStorageRequiresManualMappingAndNeverResolvesSecretsDuringManagementOrResolution()
    {
        var secrets = new NeverResolveSecrets();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ISecretResolver>();
            services.AddSingleton<ISecretResolver>(secrets);
        }));
        using var client = factory.CreateClient();
        var scope = await TenantScope(client);
        SelectConsoleContext(client, scope);
        var serviceVersion = new ConnectedServiceTypeVersionDescriptor("1.0.0", StorageDigests.Schema(Schema), Schema,
            [new("credential", true, ConnectedServiceValueType.Text, ConnectedServiceValueProtection.Secured)],
            [new("token", ConnectedServiceValueType.Text, ConnectedServiceValueProtection.Secured, SourceInputId: "credential")]);
        using var serviceTypeResponse = await client.PostAsJsonAsync("/api/connected-service-types",
            new CreateConnectedServiceTypeRequest("account-type", new() { DisplayName = "Account", PreferredVersion = "1.0.0", Versions = [serviceVersion] }, scope));
        await Status(serviceTypeResponse, HttpStatusCode.Created);
        var serviceType = (await serviceTypeResponse.Content.ReadFromJsonAsync<ConnectedServiceTypeResource>())!;
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            await factory.Services.GetRequiredService<IResourceStore>().PutExactAsync(scope, new SecretResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SecretResourceKinds.Secret,
                Metadata = new() { Name = "credential" },
                ScopeRef = scope,
                Definition = new() { DisplayName = "Credential", Vault = new("vault", scope), Key = "fixture-key" }
            }, null, true, default);
        using var serviceResponse = await client.PostAsJsonAsync("/api/connected-services", new CreateConnectedServiceRequest("account", new()
        {
            DisplayName = "Account",
            Type = new()
            {
                Type = new(serviceType.Name, scope),
                TypeUid = serviceType.Uid,
                Version = "1.0.0",
                SchemaDigest = serviceVersion.SchemaDigest
            },
            Options = Empty,
            Bindings = [new() { InputId = "credential", Kind = ConnectedServiceBindingKind.Secret,
                Secret = new SecretReference(new(ResourceNamespace.Default, SecretResourceKinds.Secret, "credential"), scope) }]
        }, scope));
        await Status(serviceResponse, HttpStatusCode.Created);
        var service = (await serviceResponse.Content.ReadFromJsonAsync<ConnectedServiceResource>())!;
        var type = await CreateType(client, scope, remote: true);
        var properties = Properties(type) with
        {
            ConnectedService = new() { Service = new(service.Address, scope), ServiceUid = service.Uid, Generation = service.Generation },
            ConnectedServiceType = service.Definition.Type,
            Bindings = [new("connection", serviceVersion.Exports.Single())]
        };
        using var missingMapping = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("unbound", properties with { Bindings = [] }, scope));
        await Problem(missingMapping, HttpStatusCode.UnprocessableEntity, "storage_mapping_incomplete");
        using var first = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("first", properties, scope));
        await Status(first, HttpStatusCode.Created);
        using var second = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("second", properties, scope));
        await Status(second, HttpStatusCode.Created);
        var storage = (await first.Content.ReadFromJsonAsync<StorageResource>())!;
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var resolved = await factory.Services.GetRequiredService<IStorageResolver>().ResolveAsync(new(
                new(scope, storage.Namespace, storage.Kind, storage.Name), storage.Uid, storage.Generation,
                storage.ObservedState!.BindingDigest!), new(scope, storage.Address));
            Assert.AreEqual("[REDACTED]", resolved.ToString());
        }
        Assert.AreEqual(0, secrets.Calls);
        using var deleteService = await Send(client, HttpMethod.Delete,
            $"/api/connected-services/account?scopeRef={Uri.EscapeDataString(scope.Value)}", null, service.ETag!);
        await Status(deleteService, HttpStatusCode.Conflict);
        using var disabled = await Send(client, HttpMethod.Post,
            $"/api/connected-services/account/deactivate?scopeRef={Uri.EscapeDataString(scope.Value)}", null, service.ETag!);
        await Status(disabled, HttpStatusCode.OK);
        var unavailable = await client.GetFromJsonAsync<StorageResource>(Path(storage));
        Assert.AreEqual(StorageAvailability.Stale, unavailable!.ObservedState?.Availability);
        Assert.AreEqual(service.Uid, unavailable.Definition.ConnectedService?.ServiceUid);
        Assert.AreEqual(0, secrets.Calls);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            await factory.Services.GetRequiredService<IResourceStore>().DeleteExactAsync(new(scope, service.Namespace,
                service.Kind, service.Name), disabled.Headers.ETag!.ToString(), default);
        using var recreated = await client.PostAsJsonAsync("/api/connected-services", new CreateConnectedServiceRequest(
            service.Name, service.Definition, scope));
        await Status(recreated, HttpStatusCode.Created);
        var replacement = (await recreated.Content.ReadFromJsonAsync<ConnectedServiceResource>())!;
        Assert.AreNotEqual(service.Uid, replacement.Uid);
        Assert.AreEqual(service.Generation, replacement.Generation);
        var staleStorage = await client.GetFromJsonAsync<StorageResource>(Path(storage));
        Assert.AreEqual(StorageAvailability.Stale, staleStorage!.ObservedState?.Availability);
    }

    [TestMethod]
    public async Task ExtensionTypesRemainGovernedAndBecomeUnavailableWithoutLosingTheCatalog()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var scope = await TenantScope(client);
        SelectConsoleContext(client, scope);
        StorageTypeResource type;
        StoredResource<ExtensionRegistrationResource> registration;
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            registration = await factory.Services.GetRequiredService<IResourceStore>().PutExactAsync(scope, new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                Metadata = new() { Name = "storage-extension" },
                ScopeRef = scope,
                Generation = 1,
                Definition = new() { DisplayName = "Storage extension", Endpoint = new("http://127.0.0.1:1"), ExpectedExtensionId = "extension.storage" }
            }, null, true, default);
            var address = new ScopedResourceAddress(scope, registration.Value.Namespace, registration.Value.Kind, registration.Value.Name);
            using var authority = factory.Services.GetRequiredService<IResourceGovernanceContext>().Push(ResourceGovernance.Extension(
                $"{scope.Value}/{address.Kind}/{address.Namespace}/{address.Name}", "extension.storage", "1.0.0"));
            type = (await factory.Services.GetRequiredService<StorageTypeManagementService>().SynchronizeManagedAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StorageResourceKinds.StorageType,
                Metadata = new() { Name = "object-store", Namespace = ResourceNamespace.Parse("extension.storage") },
                ScopeRef = scope,
                Definition = TypeProperties() with
                {
                    Versions = [TypeProperties().Versions.Single() with
                { Contribution = new(address, registration.Value.Uid, registration.Value.Generation, "object-store", "1.0.0", "sha256:fixture") }]
                }
            }, default)).Value;
        }
        var catalog = await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types");
        Assert.AreEqual(ResourceOriginKind.Extension, catalog!.Value.Single(t => t.Uid == type.Uid).Governance.Origin.Kind);
        var workspace = ResourceScopeRef.Workspace((await GetBootstrapContextAsync(factory)).WorkspaceId);
        var policyPath = $"/api/resource-access-policies/{type.Uid}";
        var policy = new ResourceAccessPolicy(new(type.Uid, scope, type.Namespace, type.Kind),
            [new(workspace, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]);
        using var grant = await client.PutAsJsonAsync(policyPath, policy);
        await Status(grant, HttpStatusCode.OK);
        var policyEtag = grant.Headers.ETag!.ToString();
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            using (factory.Services.GetRequiredService<IResourceGovernanceContext>().Push(type.Governance))
                type = (await factory.Services.GetRequiredService<StorageTypeManagementService>().SynchronizeManagedAsync(type with
                { Definition = type.Definition with { DisplayName = "Updated extension metadata" } }, default)).Value;
            registration = await factory.Services.GetRequiredService<IResourceStore>().PutExactAsync(scope,
                registration.Value with { Definition = registration.Value.Definition with { Enabled = false } }, registration.ETag, false, default);
        }
        var offlineType = await client.GetFromJsonAsync<StorageTypeResource>($"/api/storage-types/{type.Name}?scopeRef={Uri.EscapeDataString(scope.Value)}&namespace={type.Namespace}");
        Assert.AreEqual(StorageAvailability.Unavailable, offlineType!.ObservedVersions.Single().Availability);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            registration = await factory.Services.GetRequiredService<IResourceStore>().PutExactAsync(scope,
                registration.Value with { Definition = registration.Value.Definition with { Enabled = true } }, registration.ETag, false, default);
        using var retainedPolicy = await client.GetAsync(policyPath);
        Assert.AreEqual(policyEtag, retainedPolicy.Headers.ETag!.ToString());
        var returnedType = await client.GetFromJsonAsync<StorageTypeResource>($"/api/storage-types/{type.Name}?scopeRef={Uri.EscapeDataString(scope.Value)}&namespace={type.Namespace}");
        Assert.AreEqual(StorageAvailability.Ready, returnedType!.ObservedVersions.Single().Availability);
        Assert.AreEqual(type.Uid, returnedType.Uid);
        using var created = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("extension-store", Properties(type), scope));
        await Status(created, HttpStatusCode.Created);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            registration = await factory.Services.GetRequiredService<IResourceStore>().PutExactAsync(scope,
                registration.Value with { Generation = 2 }, registration.ETag, false, default);
        var unavailable = await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types");
        Assert.AreEqual(StorageAvailability.Unavailable, unavailable!.Value.Single(t => t.Uid == type.Uid).ObservedVersions.Single().Availability);
        var storage = (await created.Content.ReadFromJsonAsync<StorageResource>())!;
        var observed = await client.GetFromJsonAsync<StorageResource>(Path(storage));
        Assert.AreEqual(storage.Uid, observed!.Uid);
        Assert.AreEqual(StorageAvailability.Unavailable, observed.ObservedState?.Availability);
        Assert.AreEqual(1, type.Definition.Versions.Single().Contribution?.ProviderGeneration);
        using var revoke = await Send(client, HttpMethod.Put, policyPath, policy with { Grants = [] }, policyEtag);
        await Status(revoke, HttpStatusCode.OK);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            using var authority = factory.Services.GetRequiredService<IResourceGovernanceContext>().Push(type.Governance);
            await factory.Services.GetRequiredService<StorageTypeManagementService>().SynchronizeManagedAsync(type with
            { Definition = type.Definition with { DisplayName = "Retained after revocation" } }, default);
        }
        Assert.IsEmpty((await client.GetFromJsonAsync<ResourceAccessPolicy>(policyPath))!.Grants);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            await factory.Services.GetRequiredService<IResourceStore>().DeleteExactAsync(new(scope, registration.Value.Namespace,
                registration.Value.Kind, registration.Value.Name), registration.ETag, default);
        var missing = await client.GetFromJsonAsync<StorageResource>(Path(storage));
        Assert.AreEqual(storage.Uid, missing!.Uid);
        Assert.AreEqual(StorageAvailability.Unavailable, missing.ObservedState?.Availability);
    }

    [TestMethod]
    public async Task BuiltinTenantPropagatedUsePermitsWorkspaceCreationAndRevocationRefusesIt()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var targets = (await client.GetFromJsonAsync<ResourceScopeTargetResponse[]>("/api/resource-scopes/targets?kind=Storage"))!;
        var tenant = targets.Single(t => t.Kind == ResourceScopeKind.Tenant).ScopeRef;
        var workspace = targets.Single(t => t.Kind == ResourceScopeKind.Workspace).ScopeRef;
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        var type = (await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types"))!.Value.Single(t => t.Name == "local");
        Assert.IsEmpty(type.Definition.UsePolicy.Grants);
        var policy = new ResourceAccessPolicy(new(type.Uid, ResourceScopeRef.Instance, type.Namespace, type.Kind),
            [new(tenant, [ResourceAccessAction.Discover], IncludeDescendants: true)]);
        var policyPath = $"/api/resource-access-policies/{type.Uid:D}";
        using var discoverOnly = await client.PutAsJsonAsync(policyPath, policy);
        await Status(discoverOnly, HttpStatusCode.OK);
        var policyEtag = discoverOnly.Headers.ETag!.ToString();
        SelectConsoleContext(client, workspace);
        var visible = await client.GetFromJsonAsync<PagedResponse<StorageTypeResource>>("/api/storage-types");
        Assert.IsTrue(visible!.Value.Any(t => t.Uid == type.Uid));
        using var denied = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("discover-only", Properties(type), workspace));
        await Problem(denied, HttpStatusCode.Forbidden, "storage_access_denied");
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        var usable = policy with { Grants = [new(tenant, [ResourceAccessAction.Discover, ResourceAccessAction.Use], IncludeDescendants: true)] };
        using var grant = await Send(client, HttpMethod.Put, policyPath, usable, policyEtag);
        await Status(grant, HttpStatusCode.OK);
        policyEtag = grant.Headers.ETag!.ToString();
        SelectConsoleContext(client, workspace);
        using var created = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("tenant-shared-local", Properties(type), workspace));
        await Status(created, HttpStatusCode.Created);
        var storage = (await created.Content.ReadFromJsonAsync<StorageResource>())!;
        Assert.AreEqual(workspace, storage.ScopeRef);
        Assert.AreEqual(type.Uid, storage.Definition.Type.TypeUid);
        Assert.IsEmpty(storage.Definition.UsePolicy.Grants);
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        using var revoked = await Send(client, HttpMethod.Put, policyPath, policy, policyEtag);
        await Status(revoked, HttpStatusCode.OK);
        SelectConsoleContext(client, workspace);
        using var refusal = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("revoked-local", Properties(type), workspace));
        await Problem(refusal, HttpStatusCode.Forbidden, "storage_access_denied");
        var observed = (await client.GetFromJsonAsync<StorageResource>(Path(storage)))!;
        Assert.AreEqual(StorageAvailability.Unavailable, observed.ObservedState!.Availability);
        Assert.IsTrue(observed.ObservedState.Diagnostics.Any(d => d.Code == "storage_access_denied"));
    }

    [TestMethod]
    public async Task TypeDeletionSeesWorkspaceDependenciesAndRequiresHierarchicalGrants()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var targets = (await client.GetFromJsonAsync<ResourceScopeTargetResponse[]>("/api/resource-scopes/targets?kind=Storage"))!;
        var tenant = targets.Single(t => t.Kind == ResourceScopeKind.Tenant).ScopeRef;
        var workspace = targets.Single(t => t.Kind == ResourceScopeKind.Workspace).ScopeRef;
        SelectConsoleContext(client, tenant);
        using var typeResponse = await client.PostAsJsonAsync("/api/storage-types", new CreateStorageTypeRequest("ancestor", TypeProperties() with
        { UsePolicy = new() { Grants = [new(workspace)] } }, tenant));
        await Status(typeResponse, HttpStatusCode.Created);
        var type = (await typeResponse.Content.ReadFromJsonAsync<StorageTypeResource>())!;
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            await factory.Services.GetRequiredService<IResourceAccessPolicyService>().PutAsync(new(
                new(type.Uid, tenant, type.Namespace, type.Kind, type.Generation),
                [new(workspace, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, default);
        SelectConsoleContext(client, workspace);
        using var storage = await client.PostAsJsonAsync("/api/storages", new CreateStorageRequest("descendant", Properties(type), workspace));
        await Status(storage, HttpStatusCode.Created);
        SelectConsoleContext(client, tenant);
        using var deletion = await Send(client, HttpMethod.Delete, $"/api/storage-types/ancestor?scopeRef={Uri.EscapeDataString(tenant.Value)}", null, type.ETag!);
        await Problem(deletion, HttpStatusCode.Conflict, "storage_type_in_use");
    }

    [TestMethod]
    public async Task BootstrapSupportsScopedTypesAndStorageWithPinnedExistingType()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var scope = await TenantScope(client);
        await using var services = factory.Services.CreateAsyncScope();
        using var system = services.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var operation = new BootstrapResourceOperationContext("storage", "storage", BootstrapProfileScope.Tenant, new(TenantId: scope.TargetId));
        var handlers = services.ServiceProvider.GetServices<IBootstrapResourceHandler>().ToArray();
        var typeHandler = handlers.Single(h => h.Kind == StorageResourceKinds.StorageType);
        var typeDocument = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.StorageType,
            Metadata = new() { Name = "bootstrap-storage-type" },
            Definition = JsonSerializer.SerializeToElement(TypeProperties())
        };
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await typeHandler.PlanAsync(typeDocument, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await typeHandler.ApplyAsync(typeDocument, operation, default));
        var type = (await services.ServiceProvider.GetRequiredService<StorageTypeManagementService>()
            .GetExactAsync(scope, ResourceNamespace.Default, "bootstrap-storage-type", default))!.Value;
        var storageDocument = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            Metadata = new() { Name = "bootstrap-storage" },
            Definition = JsonSerializer.SerializeToElement(Properties(type))
        };
        var handler = handlers.Single(h => h.Kind == StorageResourceKinds.Storage);
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await handler.PlanAsync(storageDocument, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(storageDocument, operation, default));
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(storageDocument, operation, default));
        var stored = await services.ServiceProvider.GetRequiredService<StorageManagementService>().GetExactAsync(scope, ResourceNamespace.Default, "bootstrap-storage", default);
        Assert.IsNotNull(stored);
        Assert.AreEqual(scope, stored.Value.ScopeRef);
    }

    private static StorageTypeProperties TypeProperties(bool remote = false) => new()
    {
        DisplayName = "Storage type",
        PreferredVersion = "1.0.0",
        Versions =
        [new() { Version = "1.0.0", ConfigurationSchema = Schema, SchemaDigest = StorageDigests.Schema(Schema),
            EnvelopeSchema = Schema, EnvelopeSchemaDigest = StorageDigests.Schema(Schema), RequiresConnectedService = remote,
            Requirements = remote ? [new("connection", true, ConnectedServiceValueType.Text, ConnectedServiceValueProtection.Secured)] : [] }]
    };
    private static StorageProperties Properties(StorageTypeResource type)
    {
        var version = type.Definition.Versions.Single(v => v.Version == "1.0.0");
        return new()
        {
            DisplayName = "Storage",
            Configuration = Empty,
            Envelope = Empty,
            Type = new()
            {
                Type = new(type.Name, type.ScopeRef, type.Namespace),
                TypeUid = type.Uid,
                Version = version.Version,
                SchemaDigest = version.SchemaDigest,
                ContractDigest = StorageDigests.Version(version)
            }
        };
    }
    private static async Task<StorageTypeResource> CreateType(HttpClient client, ResourceScopeRef scope, bool remote = false)
    {
        using var response = await client.PostAsJsonAsync("/api/storage-types", new CreateStorageTypeRequest("test-type", TypeProperties(remote), scope));
        await Status(response, HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<StorageTypeResource>())!;
    }
    private static async Task<ResourceScopeRef> TenantScope(HttpClient client) =>
        (await client.GetFromJsonAsync<ResourceScopeTargetResponse[]>("/api/resource-scopes/targets?kind=Storage"))!
        .Single(t => t.Kind == ResourceScopeKind.Tenant).ScopeRef;
    private static string Path(StorageResource resource, string suffix = "") =>
        $"/api/storages/{resource.Name}{suffix}?scopeRef={Uri.EscapeDataString(resource.ScopeRef!.Value.Value)}&namespace={resource.Namespace}";
    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, object? body, string etag)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }
    private static async Task Status(HttpResponseMessage response, HttpStatusCode status) =>
        Assert.AreEqual(status, response.StatusCode, await response.Content.ReadAsStringAsync());
    private static async Task InvalidStorageBody(HttpResponseMessage response)
    {
        await Status(response, HttpStatusCode.BadRequest);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("retired-collection", body);
        using var json = JsonDocument.Parse(body);
        Assert.AreEqual(400, json.RootElement.GetProperty("status").GetInt32());
    }

    private static async Task Problem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        await Status(response, status);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(code, json.RootElement.GetProperty("code").GetString());
    }
    private sealed class NeverResolveSecrets : ISecretResolver
    {
        public int Calls { get; private set; }
        public Task<ResolvedSecret?> ResolveAsync(SecretReference reference, SecretResolutionContext context,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("Management must never resolve Secret values.");
        }
    }
}
