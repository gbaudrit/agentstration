using Agentstration.Agents;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class ControlPlaneStoreHardeningTests
{
    [TestMethod]
    public async Task ExactReadOfAMissingOwnerReturnsMissingWithoutFallingBackToAHomonym()
    {
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());
        var known = await fixture.Store.PutExactAsync(ResourceScopeRef.Instance, new ExtensionResource
        {
            ApiVersion = "extensions.agentstration.io/v1",
            Kind = "MemoryProvider",
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "preview-homonym" },
            Definition = new ExtensionDefinition("local")
        }, null, true, default);
        var target = ScopedResourceAddress.Create(ResourceScopeRef.Workspace(Guid.NewGuid()), ResourceNamespace.Default, "MemoryProvider", "preview-homonym");
        Assert.IsNull(await fixture.Store.GetExactAsync<ExtensionResource>(target, default));
        Assert.AreEqual(known.Value.Uid, (await fixture.Store.GetExactAsync<ExtensionResource>(target with { ScopeRef = ResourceScopeRef.Instance }, default))!.Value.Uid);
    }

    [TestMethod]
    public async Task UnpinnedProfileResolutionReadsOnlyOneAddressPerVisibleScopeRegardlessOfCatalogSize()
    {
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());
        var tenantId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        await fixture.EnsureWorkspaceAsync(tenantId, workspaceId);
        var owner = ResourceScopeRef.Tenant(tenantId);
        var consumer = ResourceScopeRef.Workspace(workspaceId);
        var ns = new ResourceNamespace("shared.models");
        var profile = new ModelProfileResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ModelResourceKinds.ModelProfile,
            ScopeRef = owner,
            Metadata = new() { Name = "chosen", Namespace = ns },
            Definition = new() { DisplayName = "Chosen", Provider = new("provider", ResourceScopeRef.Instance), Model = new() { Name = "fixture" } }
        };
        var stored = await fixture.Store.PutExactAsync(owner, profile, null, true, default);
        var reads = new Mock<IResourceStore>(MockBehavior.Strict);
        reads.Setup(store => store.GetExactAsync<ModelProfileResource>(
                It.Is<ScopedResourceAddress>(address => address.Name == profile.Name && address.Namespace == ns && address.Kind == profile.Kind),
                It.IsAny<CancellationToken>()))
            .Returns((ScopedResourceAddress address, CancellationToken token) =>
                fixture.Store.GetExactAsync<ModelProfileResource>(address, token));
        var resolver = new ResourceReferenceResolver(reads.Object, fixture.ScopeResolver);
        var reference = new ResourceReference(profile.Name, @namespace: ns);

        async Task AssertBoundedAsync()
        {
            reads.Invocations.Clear();
            var resolved = await resolver.ResolveAsync<ModelProfileResource>(reference, ResourceNamespace.Default,
                profile.Kind, consumer, default);
            Assert.AreEqual(stored.Value.Uid, resolved!.Value.Uid);
            CollectionAssert.AreEquivalent(new[] { consumer, owner, ResourceScopeRef.Instance },
                reads.Invocations.Select(call => ((ScopedResourceAddress)call.Arguments[0]).ScopeRef).ToArray());
        }

        await AssertBoundedAsync();
        for (var index = 0; index < 25; index++)
            await fixture.Store.PutExactAsync(owner, profile with
            {
                Metadata = profile.Metadata with { Name = $"unrelated-{index}" }
            }, null, true, default);
        await AssertBoundedAsync();

        await fixture.Store.PutExactAsync(consumer, profile with { ScopeRef = consumer }, null, true, default);
        await Assert.ThrowsExactlyAsync<ResourceReferenceAmbiguousException>(() =>
            resolver.ResolveAsync<ModelProfileResource>(reference, ResourceNamespace.Default, profile.Kind, consumer, default));
    }

    [TestMethod]
    public async Task DiscoveryWindowDoesNotDeserializeResourcesOutsideItsBound()
    {
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());
        for (var index = 0; index < 26; index++)
        {
            await fixture.Store.PutAsync(new ExtensionResource
            {
                ApiVersion = "extensions.agentstration.io/v1",
                Kind = "CollectionProbe",
                Metadata = new ResourceMetadata { Name = $"item-{index:D3}" },
                Definition = new ExtensionDefinition("local")
            }, null, true, default);
        }
        await using (var connection = new SqliteConnection($"Data Source={fixture.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE ControlPlaneResources SET Payload = @payload WHERE Kind = 'CollectionProbe' AND Name = 'item-025'";
            command.Parameters.AddWithValue("@payload", """{"apiVersion":"extensions.agentstration.io/v1","kind":"CollectionProbe","metadata":{"name":"item-025"},"definition":42}""");
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync());
        }

        var first = await fixture.Store.ListDiscoveryWindowAsync<ExtensionResource>("CollectionProbe", null, 0, 20, default);
        Assert.HasCount(20, first.Value);
        Assert.AreEqual(20, first.NextOffset);
        var next = await fixture.Store.ListDiscoveryWindowAsync<ExtensionResource>("CollectionProbe", null, first.NextOffset!.Value, 5, default);
        CollectionAssert.AreEqual(new[] { "item-020", "item-021", "item-022", "item-023", "item-024" }, next.Value.Select(item => item.Value.Name).ToArray());
        Assert.AreEqual(25, next.NextOffset);
    }

    [TestMethod]
    public async Task TenantAndWorkspaceCreationAtomicallyCreatesTheirHierarchy()
    {
        var tenantId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());

        await fixture.EnsureWorkspaceAsync(tenantId, workspaceId);
        var resolved = await fixture.ScopeResolver.ResolveAsync(ResourceScopeRef.Workspace(workspaceId), default);

        Assert.IsNotNull(resolved);
        Assert.AreEqual(ResourceScopeKind.Workspace, resolved.Scope.Kind);
        CollectionAssert.AreEqual(
            new[] { ResourceScopeRef.Tenant(tenantId), ResourceScopeRef.Instance },
            resolved.Ancestors.Select(value => value.Ref).ToArray());
    }

    [TestMethod]
    public async Task PreScopeSqliteSchemaFailsWithoutDeletingOperatorData()
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-old-scope-schema", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "management.db");
        try
        {
            await using (var connection = new SqliteConnection($"Data Source={database}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE ControlPlaneResources (ResourceId TEXT NOT NULL PRIMARY KEY, Payload TEXT NOT NULL)";
                await command.ExecuteNonQueryAsync();
            }
            var services = new ServiceCollection()
                .AddSingleton(TimeProvider.System)
                .AddSingleton<ICurrentRequestContext, SystemOperationRequestContext>()
                .AddSqliteControlPlane($"Data Source={database}")
                .BuildServiceProvider();
            await using (services)
            {
                var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                    services.GetRequiredService<IResourceStore>().InitializeAsync(default));
                StringAssert.Contains(exception.Message, "Delete the pre-release database and reseed");
            }

            Assert.IsTrue(File.Exists(database));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public async Task StoreAppliesCommonSystemStateToUnknownResourceKindWithoutAdapterSwitch()
    {
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());
        var stored = await fixture.Store.PutAsync(new ExtensionResource
        {
            ApiVersion = "extensions.agentstration.io/v1",
            Kind = "MemoryProvider",
            Metadata = new ResourceMetadata { Name = "local-memory" },
            Definition = new ExtensionDefinition("sqlite")
        }, null, true, default);

        Assert.AreNotEqual(Guid.Empty, stored.Value.Uid);
        Assert.IsFalse(string.IsNullOrWhiteSpace(stored.ETag));
        Assert.AreEqual(stored.ETag, stored.Value.ETag);
        Assert.AreEqual(stored.ETag, stored.Value.Status.ResourceVersion);

        var loaded = await fixture.Store.GetAsync<ExtensionResource>(new ResourceKey("MemoryProvider", "local-memory"), default);
        Assert.IsNotNull(loaded);
        Assert.AreEqual("sqlite", loaded.Value.Definition.Provider);
    }

    [TestMethod]
    public async Task MissingRequestContextCannotImplicitlyReadAcrossScopes()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        Assert.IsInstanceOfType<UnavailableRequestContext>(fixture.RequestContext);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            fixture.Store.ListAsync<ExtensionResource>("MemoryProvider", 0, 10, default));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            fixture.Store.PutAsync(Resource("blocked"), null, true, default));
    }

    [TestMethod]
    public async Task WorkspaceContextScopesReadsAndWritesWhileExplicitSystemContextIsGlobal()
    {
        var tenantId = Guid.NewGuid();
        var firstWorkspaceId = Guid.NewGuid();
        var secondWorkspaceId = Guid.NewGuid();
        var context = new TestRequestContext();
        context.UseSystem();
        await using var fixture = await StoreFixture.CreateAsync(context);
        await fixture.EnsureWorkspaceAsync(tenantId, firstWorkspaceId);
        await fixture.EnsureWorkspaceAsync(tenantId, secondWorkspaceId);
        await fixture.Store.PutExactAsync(ResourceScopeRef.Workspace(firstWorkspaceId), Resource("first"), null, true, default);
        await fixture.Store.PutExactAsync(ResourceScopeRef.Workspace(secondWorkspaceId), Resource("second"), null, true, default);

        context.UseWorkspace(new RequestContext(Guid.NewGuid(), tenantId, firstWorkspaceId));
        var scoped = await fixture.Store.ListAllAsync<ExtensionResource>("MemoryProvider", default);
        CollectionAssert.AreEqual(new[] { "first" }, scoped.Select(value => value.Value.Metadata.Name).ToArray());
        Assert.IsNull(await fixture.Store.GetAsync<ExtensionResource>(new ResourceKey("MemoryProvider", "second"), default));
        var workspaceOwned = await fixture.Store.PutAsync(Resource("workspace-owned"), null, true, default);
        Assert.AreEqual(ResourceScopeRef.Workspace(firstWorkspaceId), workspaceOwned.Value.ScopeRef);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            fixture.Store.PutExactAsync(ResourceScopeRef.Workspace(secondWorkspaceId), Resource("cross-scope"), null, true, default));

        context.UseSystem();
        Assert.HasCount(3, await fixture.Store.ListAllAsync<ExtensionResource>("MemoryProvider", default));
    }

    [TestMethod]
    public async Task ExactScopesAllowHomonymousResourcesAndKeepUidAsPhysicalIdentity()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var workspaceA = Guid.NewGuid();
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());
        await fixture.EnsureTenantAsync(tenantA);
        await fixture.EnsureTenantAsync(tenantB);
        await fixture.EnsureWorkspaceAsync(tenantA, workspaceA);
        var scopes = new[]
        {
            ResourceScopeRef.Instance,
            ResourceScopeRef.Tenant(tenantA),
            ResourceScopeRef.Tenant(tenantB),
            ResourceScopeRef.Workspace(workspaceA)
        };

        var stored = new List<StoredResource<ExtensionResource>>();
        foreach (var scope in scopes)
            stored.Add(await fixture.Store.PutExactAsync(scope, Resource("shared"), null, true, default));

        Assert.AreEqual(4, stored.Select(value => value.Value.Uid).Distinct().Count());
        CollectionAssert.AreEqual(scopes, stored.Select(value => value.Value.ScopeRef!.Value).ToArray());
        await Assert.ThrowsExactlyAsync<AmbiguousResourceException>(() =>
            fixture.Store.GetAsync<ExtensionResource>(new ResourceKey("MemoryProvider", "shared"), default));
        foreach (var value in stored)
        {
            var byAddress = await fixture.Store.GetExactAsync<ExtensionResource>(new ScopedResourceAddress(value.Value.ScopeRef!.Value, ResourceNamespace.Default, "MemoryProvider", "shared"), default);
            var byUid = await fixture.Store.GetByUidAsync<ExtensionResource>(value.Value.Uid, default);
            Assert.AreEqual(value.Value.Uid, byAddress?.Value.Uid);
            Assert.AreEqual(value.Value.Uid, byUid?.Value.Uid);
        }

        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            fixture.Store.PutExactAsync(ResourceScopeRef.Tenant(tenantA), Resource("shared"), null, true, default));
        Assert.HasCount(1, await fixture.Store.ListExactAsync<ExtensionResource>(ResourceScopeRef.Tenant(tenantA), "MemoryProvider", 0, 10, default));

        var workspaceAddress = new ScopedResourceAddress(ResourceScopeRef.Workspace(workspaceA), ResourceNamespace.Default, "MemoryProvider", "shared");
        await fixture.Store.DeleteExactAsync(workspaceAddress, stored[3].ETag, default);
        Assert.IsNull(await fixture.Store.GetExactAsync<ExtensionResource>(workspaceAddress, default));
    }

    [TestMethod]
    public async Task VisibleQueriesAreDownwardOnlyAndDoNotMergeOrShadowHomonyms()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var workspaceA = Guid.NewGuid();
        var workspaceB = Guid.NewGuid();
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());
        await fixture.EnsureTenantAsync(tenantA);
        await fixture.EnsureTenantAsync(tenantB);
        await fixture.EnsureWorkspaceAsync(tenantA, workspaceA);
        await fixture.EnsureWorkspaceAsync(tenantA, workspaceB);
        await fixture.Store.PutExactAsync(ResourceScopeRef.Instance, Resource("shared"), null, true, default);
        await fixture.Store.PutExactAsync(ResourceScopeRef.Tenant(tenantA), Resource("shared"), null, true, default);
        await fixture.Store.PutExactAsync(ResourceScopeRef.Tenant(tenantB), Resource("shared"), null, true, default);
        await fixture.Store.PutExactAsync(ResourceScopeRef.Workspace(workspaceA), Resource("shared"), null, true, default);
        await fixture.Store.PutExactAsync(ResourceScopeRef.Workspace(workspaceB), Resource("shared"), null, true, default);

        var visible = await fixture.Store.ListVisibleAsync<ExtensionResource>(ResourceScopeRef.Workspace(workspaceA), "MemoryProvider", 0, 10, default);

        CollectionAssert.AreEquivalent(
            new[] { ResourceScopeRef.Instance.Value, ResourceScopeRef.Tenant(tenantA).Value, ResourceScopeRef.Workspace(workspaceA).Value },
            visible.Select(value => value.Value.ScopeRef!.Value.Value).ToArray());
        Assert.IsTrue(visible.All(value => value.Value.Name == "shared"));
    }

    [TestMethod]
    public async Task TenantContextDiscoversOnlyAuthorizedAncestorsAndCannotCrossTenantOrWriteAnotherScope()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var context = new TestRequestContext();
        context.UseSystem();
        await using var fixture = await StoreFixture.CreateAsync(context);
        await fixture.EnsureTenantAsync(tenantA);
        await fixture.EnsureTenantAsync(tenantB);
        var sharedInstance = await fixture.Store.PutExactAsync(ResourceScopeRef.Instance, Resource("shared-instance"), null, true, default);
        var hiddenInstance = await fixture.Store.PutExactAsync(ResourceScopeRef.Instance, Resource("hidden-instance"), null, true, default);
        var own = await fixture.Store.PutExactAsync(ResourceScopeRef.Tenant(tenantA), Resource("own"), null, true, default);
        var foreign = await fixture.Store.PutExactAsync(ResourceScopeRef.Tenant(tenantB), Resource("foreign"), null, true, default);
        await fixture.PolicyStore.PutAsync(new(new(sharedInstance.Value.Uid, ResourceScopeRef.Instance,
                ResourceNamespace.Default, "MemoryProvider"),
            [new(ResourceScopeRef.Tenant(tenantA), [ResourceAccessAction.Discover])]), null, default);

        context.UseTenant(Guid.NewGuid(), tenantA);
        var visible = await fixture.Store.ListVisibleAsync<ExtensionResource>(ResourceScopeRef.Tenant(tenantA), "MemoryProvider", 0, 10, default);
        CollectionAssert.AreEquivalent(new[] { "shared-instance", "own" }, visible.Select(value => value.Value.Name).ToArray());
        Assert.AreEqual(sharedInstance.Value.Uid, (await fixture.Store.GetByUidAsync<ExtensionResource>(sharedInstance.Value.Uid, default))?.Value.Uid);
        Assert.IsNull(await fixture.Store.GetByUidAsync<ExtensionResource>(hiddenInstance.Value.Uid, default));
        Assert.AreEqual(own.Value.Uid, (await fixture.Store.GetByUidAsync<ExtensionResource>(own.Value.Uid, default))?.Value.Uid);
        Assert.IsNull(await fixture.Store.GetByUidAsync<ExtensionResource>(foreign.Value.Uid, default));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            fixture.Store.PutExactAsync(ResourceScopeRef.Instance, Resource("blocked"), null, true, default));
        await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
            fixture.Store.GetExactAsync<ExtensionResource>(new ScopedResourceAddress(ResourceScopeRef.Tenant(tenantB), ResourceNamespace.Default, "MemoryProvider", "foreign"), default));
    }

    [TestMethod]
    public async Task WorkspaceExactReadsRejectLateralScopesWithAuthorizationFailure()
    {
        var tenantId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var siblingWorkspaceId = Guid.NewGuid();
        var foreignTenantId = Guid.NewGuid();
        var foreignWorkspaceId = Guid.NewGuid();
        var context = new TestRequestContext();
        context.UseSystem();
        await using var fixture = await StoreFixture.CreateAsync(context);
        await fixture.EnsureWorkspaceAsync(tenantId, workspaceId);
        await fixture.EnsureWorkspaceAsync(tenantId, siblingWorkspaceId);
        await fixture.EnsureWorkspaceAsync(foreignTenantId, foreignWorkspaceId);
        var lateralScopes = new[]
        {
            ResourceScopeRef.Workspace(siblingWorkspaceId),
            ResourceScopeRef.Workspace(foreignWorkspaceId)
        };
        foreach (var scope in lateralScopes)
            await fixture.Store.PutExactAsync(scope, Resource("foreign"), null, true, default);

        context.UseWorkspace(new RequestContext(Guid.NewGuid(), tenantId, workspaceId));
        foreach (var scope in lateralScopes)
        {
            await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
                fixture.Store.GetExactAsync<ExtensionResource>(
                    new ScopedResourceAddress(scope, ResourceNamespace.Default, "MemoryProvider", "foreign"), default));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TenantAndWorkspaceDiscoveryHonorGrantsWhileOwnershipRemainsExact(bool includeDescendants)
    {
        var principalId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var context = new TestRequestContext();
        context.UseSystem();
        await using var fixture = await StoreFixture.CreateAsync(context);
        await fixture.EnsureWorkspaceAsync(tenantId, workspaceId);
        var sharedInstance = await fixture.Store.PutExactAsync(ResourceScopeRef.Instance,
            Resource("shared-instance"), null, true, default);
        var hiddenInstance = await fixture.Store.PutExactAsync(ResourceScopeRef.Instance,
            Resource("hidden-instance"), null, true, default);
        var sharedTenant = await fixture.Store.PutExactAsync(ResourceScopeRef.Tenant(tenantId),
            Resource("shared-tenant"), null, true, default);
        var tenantOnly = await fixture.Store.PutExactAsync(ResourceScopeRef.Tenant(tenantId),
            Resource("tenant-only"), null, true, default);
        var workspaceOwned = await fixture.Store.PutExactAsync(ResourceScopeRef.Workspace(workspaceId),
            Resource("workspace-owned"), null, true, default);
        await fixture.PolicyStore.PutAsync(new(new(sharedInstance.Value.Uid, ResourceScopeRef.Instance,
                ResourceNamespace.Default, "MemoryProvider"),
            [new(ResourceScopeRef.Tenant(tenantId), [ResourceAccessAction.Discover], includeDescendants)]), null, default);
        await fixture.PolicyStore.PutAsync(new(new(sharedTenant.Value.Uid, ResourceScopeRef.Tenant(tenantId),
                ResourceNamespace.Default, "MemoryProvider"),
            [new(ResourceScopeRef.Workspace(workspaceId), [ResourceAccessAction.Discover])]), null, default);

        context.UseWorkspace(new RequestContext(principalId, tenantId, workspaceId));
        var workspaceVisible = await fixture.Store.ListAsync<ExtensionResource>("MemoryProvider", 0, 20, default);

        CollectionAssert.AreEquivalent(
            includeDescendants ? new[] { "shared-instance", "shared-tenant", "workspace-owned" } : new[] { "shared-tenant", "workspace-owned" },
            workspaceVisible.Select(value => value.Value.Name).ToArray());
        Assert.IsNull(await fixture.Store.GetByUidAsync<ExtensionResource>(hiddenInstance.Value.Uid, default));
        Assert.AreEqual(includeDescendants, await fixture.Store.GetByUidAsync<ExtensionResource>(sharedInstance.Value.Uid, default) is not null);
        Assert.IsFalse((await fixture.PolicyStore.GetAsync(sharedInstance.Value.Uid,
            ResourceScopeRef.Instance, default))!.Policy.Grants.Single().Actions.Contains(ResourceAccessAction.Use),
            "Discover must not implicitly grant Use.");

        context.UseTenantAdministration(principalId, tenantId);
        var tenantVisible = await fixture.Store.ListAsync<ExtensionResource>("MemoryProvider", 0, 20, default);
        CollectionAssert.AreEquivalent(
            new[] { sharedInstance.Value.Name, sharedTenant.Value.Name, tenantOnly.Value.Name },
            tenantVisible.Select(value => value.Value.Name).ToArray());
        var tenantDesignerVisible = await fixture.Store.ListVisibleAsync<ExtensionResource>(
            ResourceScopeRef.Tenant(tenantId), "MemoryProvider", 0, 20, default);
        CollectionAssert.AreEquivalent(
            new[] { sharedInstance.Value.Name, sharedTenant.Value.Name, tenantOnly.Value.Name },
            tenantDesignerVisible.Select(value => value.Value.Name).ToArray());
        Assert.IsNotNull(await fixture.Store.GetByUidAsync<ExtensionResource>(sharedInstance.Value.Uid, default));
        Assert.IsNull(await fixture.Store.GetByUidAsync<ExtensionResource>(hiddenInstance.Value.Uid, default));
        Assert.AreEqual(sharedInstance.Value.Uid, (await fixture.Store.GetExactAsync<ExtensionResource>(
            new(ResourceScopeRef.Instance, ResourceNamespace.Default, "MemoryProvider", "shared-instance"), default))!.Value.Uid);
        Assert.IsNull(await fixture.Store.GetExactAsync<ExtensionResource>(
            new(ResourceScopeRef.Instance, ResourceNamespace.Default, "MemoryProvider", "hidden-instance"), default));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Store.PutExactAsync(ResourceScopeRef.Instance,
            sharedInstance.Value, sharedInstance.ETag, false, default));
        Assert.IsNull(await fixture.Store.GetByUidAsync<ExtensionResource>(workspaceOwned.Value.Uid, default));
        await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
            fixture.Store.ListExactInventoryAsync(ResourceScopeRef.Instance, 0, 20, default));
        await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
            fixture.Store.ListExactAsync<ExtensionResource>(ResourceScopeRef.Instance, "MemoryProvider", 0, 20, default));
        await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
            ((IAgentProfileUsageQueries)fixture.Store).FindProfileCandidatesAsync(ResourceScopeRef.Instance, "private-profile", null, 0, 20, default));
    }

    [TestMethod]
    public async Task ExistingUidCannotMoveToAnotherOwnershipScope()
    {
        var tenantId = Guid.NewGuid();
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());
        await fixture.EnsureTenantAsync(tenantId);
        var stored = await fixture.Store.PutExactAsync(ResourceScopeRef.Instance, Resource("fixed"), null, true, default);

        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => fixture.Store.PutExactAsync(
            ResourceScopeRef.Tenant(tenantId),
            Resource("fixed") with { Uid = stored.Value.Uid },
            stored.ETag,
            false,
            default));
    }

    [TestMethod]
    public async Task ResourceAccessPoliciesPersistOutsideResourcesAndEnforceTheirOwnConcurrency()
    {
        var tenantId = Guid.NewGuid();
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());
        await fixture.EnsureTenantAsync(tenantId);
        var resource = await fixture.Store.PutExactAsync(ResourceScopeRef.Instance,
            Resource("shared") with { Generation = 3 }, null, true, default);
        var identity = await fixture.Store.GetIdentityByUidAsync(resource.Value.Uid, default);

        Assert.IsNotNull(identity);
        Assert.AreEqual(3, identity.Generation);
        var policy = new ResourceAccessPolicy(
            new(resource.Value.Uid, ResourceScopeRef.Instance, ResourceNamespace.Default, "MemoryProvider", 3),
            [new(ResourceScopeRef.Tenant(tenantId), [ResourceAccessAction.Discover, ResourceAccessAction.Use])]);
        var created = await fixture.PolicyStore.PutAsync(policy, null, default);
        var loaded = await fixture.PolicyStore.GetAsync(resource.Value.Uid, ResourceScopeRef.Instance, default);

        Assert.IsNotNull(loaded);
        Assert.AreEqual(created.ETag, loaded.ETag);
        Assert.AreEqual(resource.ETag, (await fixture.Store.GetByUidAsync<ExtensionResource>(resource.Value.Uid, default))?.ETag,
            "Changing the access overlay must not mutate the governed resource.");
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => fixture.PolicyStore.PutAsync(
            policy with { Grants = [] }, "\"stale\"", default));
        var updated = await fixture.PolicyStore.PutAsync(policy with { Grants = [] }, created.ETag, default);
        Assert.AreNotEqual(created.ETag, updated.ETag);
        Assert.IsEmpty(updated.Policy.Grants);

        await fixture.Store.DeleteExactAsync(ScopedResourceAddress.Create(ResourceScopeRef.Instance,
            ResourceNamespace.Default, "MemoryProvider", "shared"), resource.ETag, default);
        Assert.IsNull(await fixture.PolicyStore.GetAsync(resource.Value.Uid, ResourceScopeRef.Instance, default),
            "Deleting a resource must atomically remove its access overlay.");
    }

    [TestMethod]
    public async Task RuntimeResolverReturnsWorkerExecutionMaterialForExactGeneration()
    {
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());
        var packNamespace = new ResourceNamespace("agentstration.sample-pack");
        var agent = await fixture.Store.PutAsync(new AgentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new ResourceMetadata { Name = "sql-expert", Namespace = packNamespace },
            Generation = 3,
            Definition = new AgentProperties
            {
                DisplayName = "SQL Expert",
                Instructions = "Help with SQL.",
                ModelProfile = new ResourceReference("reasoning-default")
            }
        }, null, true, default);
        var revision = await fixture.Store.CreateImmutableAsync(new AgentRevision
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.AgentRevision,
            Metadata = new ResourceMetadata { Name = "sql-expert--000003", Namespace = packNamespace },
            AgentUid = agent.Value.Uid,
            AgentName = "sql-expert",
            AgentVersion = 3,
            DefinitionHash = "hash",
            CreatedAt = DateTimeOffset.UtcNow,
            ProvisioningState = ProvisioningState.Succeeded,
            Definition = Definition(agent.Value.Uid)
        }, default);
        var runtimeContext = new CurrentRequestContext();
        using var runtimeScope = runtimeContext.PushSystem();
        var resolver = new ResourceRuntimeAgentResolver(fixture.Store, fixture.Queries,
            new AllowAccessPolicies(), runtimeContext, runtimeContext);
        var resolved = await resolver.ResolveAsync(new RuntimeAgentReference("sql-expert", 3) { Namespace = packNamespace }, default);

        Assert.AreEqual(agent.Value.Uid, resolved.AgentId);
        Assert.AreEqual(string.Empty, resolved.DeploymentId);
        Assert.AreEqual("reasoning-default", resolved.ModelProfileName);
        Assert.AreEqual(packNamespace, resolved.ModelProfileNamespace);
        Assert.IsTrue(resolved.Ready);
        var missingAgent = await Assert.ThrowsExactlyAsync<RuntimeAgentResolutionException>(() =>
            resolver.ResolveAsync(new RuntimeAgentReference("missing-agent", 1) { Namespace = packNamespace }, default));
        Assert.AreEqual("agent_not_found", missingAgent.Code);
        var exception = await Assert.ThrowsExactlyAsync<RuntimeAgentResolutionException>(() =>
            resolver.ResolveAsync(new RuntimeAgentReference("sql-expert", 2) { Namespace = packNamespace }, default));
        Assert.AreEqual("agent_version_not_found", exception.Code);

        await fixture.Store.CreateImmutableAsync(new AgentRevision
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.AgentRevision,
            Metadata = new ResourceMetadata { Name = "sql-expert--000004", Namespace = packNamespace },
            AgentUid = agent.Value.Uid,
            AgentName = "sql-expert",
            AgentVersion = 4,
            DefinitionHash = "hash-4",
            CreatedAt = DateTimeOffset.UtcNow,
            ProvisioningState = ProvisioningState.Succeeded,
            Definition = Definition(agent.Value.Uid) with { AgentVersion = 4 }
        }, default);
        var undeployedRevision = await resolver.ResolveAsync(
            new RuntimeAgentReference("sql-expert", 4) { Namespace = packNamespace }, default);
        Assert.AreEqual(string.Empty, undeployedRevision.DeploymentId);
        Assert.AreEqual(packNamespace, undeployedRevision.AgentNamespace);
        Assert.AreEqual(4, undeployedRevision.Generation);
        Assert.IsTrue(undeployedRevision.Ready);
    }

    [TestMethod]
    public async Task ConcurrentCreationCannotAllocateTheSameAgentRevisionTwice()
    {
        await using var fixture = await StoreFixture.CreateAsync(new SystemOperationRequestContext());
        var agentId = Guid.NewGuid();
        var revision = new AgentRevision
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.AgentRevision,
            Metadata = new ResourceMetadata { Name = "sql-expert--000003" },
            AgentUid = agentId,
            AgentName = "sql-expert",
            AgentVersion = 3,
            DefinitionHash = "hash",
            CreatedAt = DateTimeOffset.UnixEpoch,
            ProvisioningState = ProvisioningState.Succeeded,
            Definition = Definition(agentId)
        };

        var attempts = await Task.WhenAll(CreateAsync(), CreateAsync());

        Assert.AreEqual(1, attempts.Count(succeeded => succeeded));
        Assert.HasCount(1, await fixture.Store.ListAsync<AgentRevision>(AgentResourceKinds.AgentRevision, 0, 10, default));

        async Task<bool> CreateAsync()
        {
            try
            {
                _ = await fixture.Store.CreateImmutableAsync(revision, default);
                return true;
            }
            catch (ResourceConcurrencyException)
            {
                return false;
            }
        }
    }

    private static ResolvedAgentDefinition Definition(Guid agentId) => new()
    {
        AgentId = agentId,
        AgentKey = "sql-expert",
        DisplayName = "SQL Expert",
        Description = "SQL specialist",
        AgentVersion = 3,
        EffectiveInstructions = "Help with SQL.",
        ModelProfileName = "reasoning-default",
        RuntimeProfileName = "maf-builtin",
        EffectiveToolNames = [],
        MiddlewareIds = [],
        ContextProviderIds = [],
        Capabilities = [],
        Handler = "prompt-agent",
        DefinitionHash = "hash"
    };

    private sealed record ExtensionDefinition(string Provider);

    private sealed record ExtensionResource : Resource
    {
        public ExtensionDefinition Definition { get; init; } = null!;
    }

    private static ExtensionResource Resource(string name) => new()
    {
        ApiVersion = "extensions.agentstration.io/v1",
        Kind = "MemoryProvider",
        Metadata = new ResourceMetadata { Name = name },
        Definition = new ExtensionDefinition("sqlite")
    };

    private sealed class TestRequestContext : ICurrentRequestContext
    {
        private RequestContext? current;
        public bool IsInitialized => AccessMode == ControlPlaneAccessMode.Workspace;
        public ControlPlaneAccessMode AccessMode { get; private set; } = ControlPlaneAccessMode.Unavailable;
        public RequestContext Current => current ?? throw new InvalidOperationException("No workspace context is active.");
        public void UseSystem() { current = null; AccessMode = ControlPlaneAccessMode.System; }
        public void UseTenant(Guid principalId, Guid tenantId) { current = new RequestContext(principalId, tenantId, Guid.Empty); AccessMode = ControlPlaneAccessMode.Tenant; }
        public void UseTenantAdministration(Guid principalId, Guid tenantId) { current = new RequestContext(principalId, tenantId, Guid.Empty); AccessMode = ControlPlaneAccessMode.TenantAdministration; }
        public void UseWorkspace(RequestContext value) { current = value; AccessMode = ControlPlaneAccessMode.Workspace; }
    }

    private sealed class StoreFixture(
        string directory,
        ServiceProvider provider,
        IResourceStore store,
        IAgentResourceQueries queries) : IAsyncDisposable
    {
        public IResourceStore Store { get; } = store;
        public string DatabasePath => Path.Combine(directory, "management.db");
        public IAgentResourceQueries Queries { get; } = queries;
        public IResourceScopeResolver ScopeResolver => Provider.GetRequiredService<IResourceScopeResolver>();
        public IResourceAccessPolicyStore PolicyStore => Provider.GetRequiredService<IResourceAccessPolicyStore>();
        public ICurrentRequestContext RequestContext => Provider.GetRequiredService<ICurrentRequestContext>();

        public async Task EnsureTenantAsync(Guid tenantId)
        {
            var identities = Provider.GetRequiredService<IIdentityStore>();
            if (await identities.GetTenantAsync(tenantId, default) is null)
                await identities.AddTenantAsync(new(tenantId, $"tenant-{tenantId:N}", "Test tenant", TenantStatus.Active, DateTimeOffset.UtcNow), default);
        }

        public async Task EnsureWorkspaceAsync(Guid tenantId, Guid workspaceId)
        {
            await EnsureTenantAsync(tenantId);
            var identities = Provider.GetRequiredService<IIdentityStore>();
            if (await identities.GetWorkspaceAsync(tenantId, workspaceId, default) is null)
                await identities.AddWorkspaceAsync(new(workspaceId, tenantId, $"workspace-{workspaceId:N}", "Test workspace", WorkspaceStatus.Active, DateTimeOffset.UtcNow), default);
        }

        public static async Task<StoreFixture> CreateAsync(ICurrentRequestContext? context = null)
        {
            var directory = Path.Combine(Path.GetTempPath(), "agentstration-store-hardening", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var services = new ServiceCollection();
            services.AddSingleton(TimeProvider.System);
            if (context is not null) services.AddSingleton<ICurrentRequestContext>(context);
            services.AddSqliteControlPlane($"Data Source={Path.Combine(directory, "management.db")}");
            var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            return new StoreFixture(directory, provider, store, provider.GetRequiredService<IAgentResourceQueries>());
        }

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }

        public ServiceProvider Provider { get; } = provider;
    }

    private sealed class AllowAccessPolicies : IResourceAccessPolicyService
    {
        public Task<IReadOnlyList<ResourceAccessPolicyResponse>> ListAsync(ResourceScopeRef ownerScopeRef,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ResourceAccessPolicyResponse>>([]);

        public Task<ResourceAccessPolicyResponse?> GetAsync(Guid resourceUid,
            CancellationToken cancellationToken) =>
            Task.FromResult<ResourceAccessPolicyResponse?>(null);

        public Task<ResourceAccessPolicyResponse> PutAsync(ResourceAccessPolicy policy, string? ifMatch,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(Guid resourceUid, string? ifMatch,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ResourceAccessDecision> EvaluateAsync(ResourceAccessIdentity resource,
            ResourceScopeRef consumerScopeRef, ResourceAccessAction action, CancellationToken cancellationToken) =>
            Task.FromResult(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.ExactGrant));
    }
}
