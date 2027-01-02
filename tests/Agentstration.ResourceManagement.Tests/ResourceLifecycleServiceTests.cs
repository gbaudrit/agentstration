using System.Text.Json;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using CatalogueOperation = Agentstration.ResourceManagement.Contracts.ResourceLifecycleOperation;

namespace Agentstration.ResourceManagement.Tests;

[TestClass]
public sealed class ResourceLifecycleServiceTests
{
    [TestMethod]
    public async Task PublicationCanBeUnlistedAndDeprecatedWithoutChangingItsExactIdentity()
    {
        var fixture = new Fixture();
        var original = fixture.Add("SchemaVersion", "schema-v1", "1.0.0");
        var replacement = fixture.Add("SchemaVersion", "schema-v2", "2.0.0");
        var initial = await fixture.Service.GetAsync(original.Uid, null, default);
        Assert.IsTrue(initial.State.IsListed);
        Assert.IsFalse(initial.State.IsDeprecated);
        var hidden = await fixture.ChangeAsync(original, CatalogueOperation.Unlist, initial.ETag);
        Assert.IsFalse(hidden.State.IsListed);
        Assert.IsFalse(hidden.State.IsDeprecated);

        var deprecated = await fixture.ChangeAsync(original, CatalogueOperation.Deprecate, hidden.ETag);
        var linked = await fixture.ChangeAsync(original, CatalogueOperation.SetReplacement, deprecated.ETag, replacement);
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => fixture.ChangeAsync(original, CatalogueOperation.List, hidden.ETag));
        var relisted = await fixture.ChangeAsync(original, CatalogueOperation.List, linked.ETag);
        Assert.IsTrue(relisted.State.IsListed);
        Assert.IsTrue(relisted.State.IsDeprecated);
        Assert.AreEqual(replacement, relisted.State.Replacement);
        Assert.AreEqual(original, relisted.State.Target);
        Assert.AreEqual("native-publication-etag", fixture.Identities.Resources[original.Uid].Identity.ETag);
        var restored = await fixture.ChangeAsync(original, CatalogueOperation.Undeprecate, relisted.ETag);
        Assert.IsNull(restored.State.Replacement);
        Assert.IsFalse(restored.State.IsDeprecated);
        Assert.HasCount(5, fixture.Events);
        Assert.IsTrue(fixture.Events.All(entry => entry.Action == SecurityAuditActions.ResourceLifecycleChanged));
    }

    [TestMethod]
    public async Task LifecycleRequiresAnExactWritableOwnerAndRejectsAnUnauthorizedReplacement()
    {
        var fixture = new Fixture();
        var item = fixture.Add("Flow", "source");
        var external = fixture.Add("Flow", "foreign", scope: ResourceScopeRef.Workspace(Guid.NewGuid()));
        var managed = fixture.Add("Flow", "managed", governance: ResourceGovernance.Pack("installation", "publisher.pack", "1.0.0"));
        var denied = await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() => fixture.ChangeAsync(managed, CatalogueOperation.Unlist, null));
        Assert.AreEqual("resource_lifecycle_managed", denied.Code);
        await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() => fixture.Service.GetAsync(external.Uid, null, default));
        var deprecated = await fixture.ChangeAsync(item, CatalogueOperation.Deprecate, null);
        foreach (var invalid in new[] { item, external, item with { Uid = Guid.NewGuid() } })
        {
            var error = await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() =>
                fixture.ChangeAsync(item, CatalogueOperation.SetReplacement, deprecated.ETag, invalid));
            Assert.AreEqual("resource_lifecycle_replacement_invalid", error.Code);
        }
        Assert.HasCount(1, fixture.Events);
    }

    [TestMethod]
    public async Task EmbeddedPublicationKeepsPublisherDeprecationWhenListingChanges()
    {
        var fixture = new Fixture();
        var parent = fixture.Add("StorageType", "store");
        var owner = fixture.Identities.Resources[parent.Uid].Identity;
        using var payload = JsonDocument.Parse("""
            { "definition": { "preferredVersion": "1.0.0", "versions": [{ "version": "1.0.0", "deprecated": true }] } }
            """);
        var member = ResourceLifecycleIdentity.FromDocument(owner, ResourceGovernance.User, payload.RootElement, "1.0.0");
        Assert.IsNotNull(member);
        Assert.AreEqual(ResourceLifecycleKinds.StorageTypeVersion, member.Identity.Kind);
        Assert.AreEqual(parent.Uid, member.Identity.AccessPolicySource?.Uid);
        Assert.IsNull(ResourceLifecycleIdentity.FromDocument(owner, ResourceGovernance.User, payload.RootElement, "2.0.0"));
        fixture.Identities.Resources[parent.Uid] = member;
        var target = new ResourceLifecycleTarget(parent.Uid, parent.Address with { Kind = ResourceLifecycleKinds.StorageTypeVersion }, "1.0.0");
        var hidden = await fixture.ChangeAsync(target, CatalogueOperation.Unlist, null);
        Assert.IsTrue(hidden.PublisherDeprecated);
        Assert.IsTrue(hidden.State.IsDeprecated);
        Assert.IsFalse(hidden.State.IsListed);
        var error = await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() => fixture.ChangeAsync(target, CatalogueOperation.Undeprecate, hidden.ETag));
        Assert.AreEqual("resource_lifecycle_publisher_deprecated", error.Code);
    }

    private sealed class Fixture : IResourceScopeOperations, ISecurityAuditWriter
    {
        private readonly TestStore store = new();
        public readonly TestIdentities Identities = new();
        public readonly List<SecurityAuditWrite> Events = [];
        public ResourceScopeRef? CurrentScopeRef { get; } = ResourceScopeRef.Workspace(Guid.NewGuid());
        public ResourceLifecycleService Service { get; }

        public Fixture() => Service = new(Identities, store, this, new ResourceAccessPolicyService(Identities, null!, Identities, this, this),
            new ResourceGovernanceContext(), this);

        public ResourceLifecycleTarget Add(string kind, string name, string? version = null, ResourceScopeRef? scope = null,
            ResourceGovernance? governance = null)
        {
            var owner = scope ?? CurrentScopeRef!.Value;
            var uid = Guid.NewGuid();
            Identities.Resources.Add(uid, new(new(uid, owner, ResourceNamespace.Default, kind, name, 1, version, "native-publication-etag"),
                governance ?? ResourceGovernance.User, version));
            return new(uid, new(owner, ResourceNamespace.Default, kind, name), version);
        }

        public Task<ResourceLifecycleSnapshot> ChangeAsync(ResourceLifecycleTarget target, CatalogueOperation operation, string? etag,
            ResourceLifecycleTarget? replacement = null) => Service.ChangeAsync(new(target, operation, replacement), etag, default);

        public Task<bool> CanWriteAsync(ResourceScopeRef scopeRef, string permission, CancellationToken cancellationToken) => Task.FromResult(scopeRef == CurrentScopeRef);
        public ResourceScopeRef DefaultScopeRef(string kind) => CurrentScopeRef!.Value;
        public ResourceScopeRef TargetScopeRef(ResourceScopeKind kind) => throw new NotSupportedException();
        public Task<IReadOnlyList<ResourceScopeTarget>> ListTargetsAsync(string kind, string permission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<T> WriteAsync<T>(Resource resource, ResourceScopeRef scopeRef, string permission, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken) =>
            WriteAsync(resource.Kind, scopeRef, permission, operation, cancellationToken);
        public Task<T> WriteAsync<T>(string kind, ResourceScopeRef scopeRef, string permission, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken) =>
            scopeRef == CurrentScopeRef ? operation(cancellationToken) : throw new ResourceScopeAccessDeniedException(scopeRef);

        public Task WriteAsync(SecurityAuditWrite entry, CancellationToken cancellationToken)
        {
            Events.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class TestIdentities : IResourceIdentityCatalog, IResourceScopeResolver
    {
        public Dictionary<Guid, ResourceLifecycleIdentity> Resources { get; } = [];
        public Task<ResourceIdentitySnapshot?> GetIdentityByUidAsync(Guid uid, CancellationToken cancellationToken) =>
            Task.FromResult(Resources.GetValueOrDefault(uid)?.Identity);
        public Task<ResourceLifecycleIdentity?> GetLifecycleIdentityAsync(Guid uid, string? version, CancellationToken cancellationToken) =>
            Task.FromResult(Resources.TryGetValue(uid, out var identity) && (version is null || identity.Version == version) ? identity : null);
        public Task<IReadOnlyList<ResourceInventoryEntry>> ListExactInventoryAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResolvedResourceScope?> ResolveAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken) => Task.FromResult<ResolvedResourceScope?>(null);
    }

    private sealed class TestStore : IResourceLifecycleStore
    {
        private readonly Dictionary<ResourceLifecycleTarget, ResourceLifecycleSnapshot> rows = [];
        public Task<ResourceLifecycleSnapshot?> GetAsync(ResourceLifecycleTarget target, CancellationToken ct) => Task.FromResult(rows.GetValueOrDefault(target));
        public Task<ResourceLifecycleSnapshot> PutAsync(ResourceLifecycleState state, string? ifMatch, CancellationToken ct)
        {
            var stored = new ResourceLifecycleSnapshot(state, Guid.NewGuid().ToString("N"));
            rows[state.Target] = stored;
            return Task.FromResult(stored);
        }
        public Task<IReadOnlySet<Guid>> FindUnlistedAsync(IReadOnlyCollection<Guid> candidates, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlySet<ResourceLifecycleTarget>> FindUnlistedTargetsAsync(IReadOnlyCollection<ResourceLifecycleTarget> candidates, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ResourceLifecycleSnapshot>> ListAsync(ResourceScopeRef scopeRef, int skip, int take, CancellationToken ct) => throw new NotSupportedException();
    }
}
