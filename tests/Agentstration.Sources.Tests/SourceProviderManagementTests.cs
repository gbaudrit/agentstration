using System.Text.Json;
using Agentstration.Extensions;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using Moq;
using static Agentstration.TestFixtures.SourceManifestFixtures;

namespace Agentstration.Management.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class SourceProviderManagementTests
{
    [TestMethod]
    public async Task SourceProviderBindsInstanceExtensionRegistrationAndContributionWithoutOwningEndpoint()
    {
        using var fixture = new Fixture();
        await fixture.Registrations.CreateAsync(Extension(), default);

        var created = await fixture.SourceProviders.CreateAsync(SourceProvider(), default);

        Assert.AreEqual(ResourceScopeRef.Instance, created.Value.ScopeRef);
        Assert.AreEqual("source-extension", created.Value.Definition.Extension.Name);
        Assert.AreEqual(ResourceScopeRef.Instance, created.Value.Definition.Extension.ScopeRef);
        Assert.AreEqual("git", created.Value.Definition.ContributionId);
        Assert.AreEqual(1, created.Value.Generation);
        Assert.AreEqual(ProvisioningState.Succeeded, created.Value.Status.ProvisioningState);
        Assert.IsFalse(typeof(SourceProviderProperties).GetProperties().Any(value => value.PropertyType == typeof(Uri)));
    }

    [TestMethod]
    public async Task SourceProviderRejectsMissingAndDescendantExtensionBindings()
    {
        using var fixture = new Fixture();

        await Assert.ThrowsAsync<SourceProviderValidationException>(() =>
            fixture.SourceProviders.CreateAsync(SourceProvider(), default));
        await fixture.Registrations.CreateAsync(Extension(), default);
        var tenantReference = SourceProvider() with
        {
            Definition = SourceProvider().Definition with
            {
                Extension = new ResourceReference(
                    "source-extension",
                    ResourceScopeRef.Tenant(Fixture.TenantId))
            }
        };

        await Assert.ThrowsAsync<ResourceReferenceOutsideScopeException>(() =>
            fixture.SourceProviders.CreateAsync(tenantReference, default));
    }

    [TestMethod]
    public async Task SourceProviderSupportsTenantAndWorkspaceOwnershipWithVisibleExtension()
    {
        using var fixture = new Fixture();
        var tenantScope = ResourceScopeRef.Tenant(Fixture.TenantId);
        var workspaceScope = ResourceScopeRef.Workspace(Fixture.WorkspaceId);
        await fixture.Registrations.CreateAsync(Extension(tenantScope), default);
        var tenantOwned = SourceProvider(tenantScope) with
        {
            Metadata = new ResourceMetadata { Name = "git-tenant" }
        };
        var workspaceOwned = SourceProvider(workspaceScope) with
        {
            Metadata = new ResourceMetadata { Name = "git-workspace" },
            Definition = SourceProvider(workspaceScope).Definition with
            {
                Extension = new("source-extension", tenantScope)
            }
        };

        var tenant = await fixture.SourceProviders.CreateAsync(tenantOwned, default);
        var workspace = await fixture.SourceProviders.CreateAsync(workspaceOwned, default);

        Assert.AreEqual(tenantScope, tenant.Value.ScopeRef);
        Assert.AreEqual(workspaceScope, workspace.Value.ScopeRef);
        Assert.AreEqual(tenantScope, workspace.Value.Definition.Extension.ScopeRef);
    }

    [TestMethod]
    public async Task ExtensionRegistrationUsageIncludesReferencingSourceProvider()
    {
        using var fixture = new Fixture();
        await fixture.Registrations.CreateAsync(Extension(), default);
        await fixture.SourceProviders.CreateAsync(SourceProvider(), default);

        var usages = await fixture.Registrations.GetUsagesAsync(
            ResourceNamespace.Default,
            "source-extension",
            default);

        Assert.AreEqual(SourceResourceKinds.SourceProvider, usages.Single().Kind);
    }

    [TestMethod]
    public async Task ReferencingSourceBindingIsReportedAndPreventsDeletion()
    {
        using var fixture = new Fixture();
        await fixture.Registrations.CreateAsync(Extension(), default);
        var provider = await fixture.SourceProviders.CreateAsync(SourceProvider(), default);
        await fixture.Store.PutExactAsync(ResourceScopeRef.Instance, new SourceConfigurationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SourceResourceKinds.SourceConfiguration,
            Metadata = new ResourceMetadata { Name = "catalog", Namespace = new("agentstration") },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new SourceConfigurationProperties
            {
                SourceUid = Guid.NewGuid(),
                DisplayName = "Catalog",
                Bindings = [new SourceBindingSelection
                {
                    Name = "git-distribution",
                    TargetKind = SourceKinds.SourceProvider,
                    Target = new(provider.Value.Name, ResourceScopeRef.Instance, provider.Value.Namespace)
                }]
            }
        }, null, true, default);

        var usage = (await fixture.SourceProviders.GetUsagesAsync(ResourceNamespace.Default, provider.Value.Name, default)).Single();

        Assert.AreEqual("agentstration", usage.Publisher);
        Assert.AreEqual("catalog", usage.SourceName);
        Assert.AreEqual("git-distribution", usage.BindingName);
        await Assert.ThrowsAsync<SourceProviderInUseException>(() =>
            fixture.SourceProviders.DeleteAsync(ResourceNamespace.Default, provider.Value.Name, provider.ETag, default));
    }

    [TestMethod]
    public async Task UsageLookupKeepsProvidersWithTheSameNameSeparatedByScope()
    {
        using var fixture = new Fixture();
        var tenantScope = ResourceScopeRef.Tenant(Fixture.TenantId);
        await fixture.Registrations.CreateAsync(Extension(), default);
        await fixture.Registrations.CreateAsync(Extension(tenantScope), default);
        await fixture.SourceProviders.CreateAsync(SourceProvider(), default);
        await fixture.SourceProviders.CreateAsync(SourceProvider(tenantScope), default);
        await fixture.Store.PutExactAsync(tenantScope, new SourceConfigurationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SourceResourceKinds.SourceConfiguration,
            Metadata = new ResourceMetadata { Name = "catalog", Namespace = new("agentstration") },
            ScopeRef = tenantScope,
            Definition = new SourceConfigurationProperties
            {
                SourceUid = Guid.NewGuid(),
                DisplayName = "Catalog",
                Bindings = [new SourceBindingSelection
                {
                    Name = "git-distribution",
                    TargetKind = SourceKinds.SourceProvider,
                    Target = new("git-local", tenantScope, ResourceNamespace.Default)
                }]
            }
        }, null, true, default);

        var instanceUsages = await fixture.SourceProviders.GetUsagesExactAsync(
            ResourceScopeRef.Instance, ResourceNamespace.Default, "git-local", default);
        var tenantUsages = await fixture.SourceProviders.GetUsagesExactAsync(
            tenantScope, ResourceNamespace.Default, "git-local", default);

        Assert.IsEmpty(instanceUsages);
        Assert.HasCount(1, tenantUsages);
    }

    [TestMethod]
    public async Task StatusValidatesTheAdvertisedSourceProviderContribution()
    {
        var inspector = new FakeInspector();
        using var fixture = new Fixture([inspector]);
        await fixture.Registrations.CreateAsync(Extension(), default);
        await fixture.SourceProviders.CreateAsync(SourceProvider(), default);

        var available = await fixture.SourceProviders.GetStatusAsync(ResourceNamespace.Default, "git-local", default);
        inspector.IncludeContribution = false;
        var incompatible = await fixture.SourceProviders.GetStatusAsync(ResourceNamespace.Default, "git-local", default);

        Assert.AreEqual("available", available.Status);
        Assert.AreEqual("incompatible", incompatible.Status);
    }

    [TestMethod]
    public async Task BindingConfigurationRejectsDuplicateUnknownWrongKindAndMissingSelectionsAsync()
    {
        using var fixture = new Fixture();
        await fixture.Registrations.CreateAsync(Extension(), default);
        await fixture.SourceProviders.CreateAsync(SourceProvider(), default);
        var (sources, bindings) = fixture.CreateBindingServices();
        var imported = await sources.ImportYamlAsync(Manifest("1", "Published name", includeChannel: true), default);
        var original = imported.Source.Configuration;
        var selection = new SourceBindingSelection
        {
            Name = "git-distribution",
            TargetKind = SourceKinds.SourceProvider,
            Target = new ResourceReference("git-local", @namespace: ResourceNamespace.Default)
        };

        await AssertRejectedAsync("source_binding_selection_duplicate", [selection, selection]);
        await AssertRejectedAsync("source_binding_selection_unknown", [selection with { Name = "other" }]);
        await AssertRejectedAsync("source_binding_selection_kind_invalid", [selection with { TargetKind = "modelProvider" }]);
        await AssertRejectedAsync("source_binding_provider_missing", [selection with { Target = new("missing") }]);

        async Task AssertRejectedAsync(string code, IReadOnlyList<SourceBindingSelection> selections)
        {
            var error = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => bindings.ConfigureAsync(
                "agentstration", "official-samples", imported.Version.Uid, selections, original.ETag!, default));

            Assert.AreEqual(code, error.Code);
            var view = await sources.GetAsync("agentstration", "official-samples", default);
            Assert.IsNotNull(view);
            Assert.AreEqual(original.ETag, view.Configuration.ETag);
            Assert.IsEmpty(view.Configuration.Definition.Bindings);
        }
    }

    [TestMethod]
    public async Task UnlistedOptionVersionBlocksNewBindingsAndPreservesTheExactExistingSelectionAsync()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        var digest = ExtensionOptionSchemaDigest.Compute(schema);
        var inspector = new FakeInspector
        {
            OptionSets = [new("git/source-channel", "source-provider", "git", ExtensionOptionScopes.SourceChannel,
                "1.0", [new("1.0", digest, schema, false)], [])]
        };
        using var fixture = new Fixture([inspector]);
        var registration = await fixture.Registrations.CreateAsync(Extension(), default);
        await fixture.SourceProviders.CreateAsync(SourceProvider(), default);
        await fixture.SourceProviders.CreateAsync(SourceProvider() with { Metadata = new ResourceMetadata { Name = "git-other" } }, default);
        var lifecycle = new Mock<IAepOptionSetLifecycle>(MockBehavior.Strict);
        var target = new ResourceLifecycleTarget(registration.Value.Uid, ScopedResourceAddress.Create(ResourceScopeRef.Instance,
            registration.Value.Namespace, ExtensionKinds.ExtensionRegistration, registration.Value.Name), "1.0");
        var unlisted = true;
        lifecycle.Setup(store => store.FindAsync(registration.Value.Uid, "source-provider", "git", ExtensionOptionScopes.SourceChannel,
                "git/source-channel", "1.0", digest, default))
            .ReturnsAsync(() => unlisted ? new ResourceLifecycleSnapshot(new(target, IsListed: false), null) : null);
        var (sources, bindings) = fixture.CreateBindingServices(lifecycle.Object);
        var manifest = Manifest("1", "Published name", includeChannel: true).Replace("sha256:test", digest, StringComparison.Ordinal);
        var imported = await sources.ImportYamlAsync(manifest, default);
        var selection = new SourceBindingSelection
        {
            Name = "git-distribution",
            TargetKind = SourceKinds.SourceProvider,
            Target = new ResourceReference("git-local")
        };
        var initial = await bindings.GetStatusAsync("agentstration", "official-samples", imported.Version.Uid, default);

        var refused = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => ConfigureAsync(selection, initial.ConfigurationETag));
        Assert.AreEqual("source_channel_option_version_unlisted", refused.Code);
        var unchanged = await bindings.GetStatusAsync("agentstration", "official-samples", imported.Version.Uid, default);
        Assert.AreEqual(initial.ConfigurationETag, unchanged.ConfigurationETag);
        Assert.IsFalse(unchanged.Ready);

        unlisted = false;
        var accepted = await ConfigureAsync(selection, initial.ConfigurationETag);
        Assert.IsTrue(accepted.Status.Ready);

        unlisted = true;
        var retained = await ConfigureAsync(selection, accepted.Status.ConfigurationETag);
        Assert.IsTrue(retained.Status.Ready);
        var rejectedRebind = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => ConfigureAsync(
            selection with { Target = new("git-other") }, retained.Status.ConfigurationETag));
        Assert.AreEqual("source_channel_option_version_unlisted", rejectedRebind.Code);
        var exact = await bindings.GetStatusExactAsync(ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, default);
        Assert.AreEqual(retained.Status.ConfigurationETag, exact.ConfigurationETag);
        Assert.IsTrue(exact.Ready);
        Assert.AreEqual("git-local", exact.Bindings.Single().Target!.Name);
        lifecycle.VerifyAll();
        lifecycle.VerifyNoOtherCalls();

        Task<SourceBindingConfigurationResult> ConfigureAsync(SourceBindingSelection selected, string etag) =>
            bindings.ConfigureExactAsync(ResourceScopeRef.Instance, "agentstration", "official-samples", imported.Version.Uid, [selected], etag, default);
    }

    [TestMethod]
    public async Task SourcePublicationChecksOnlyNewPinsWithAnExistingBindingAsync()
    {
        var digest = ExtensionOptionSchemaDigest.Compute(JsonSerializer.SerializeToElement(new { type = "object" }));
        using var fixture = new Fixture();
        var registration = await fixture.Registrations.CreateAsync(Extension(), default);
        await fixture.SourceProviders.CreateAsync(SourceProvider(), default);
        var lifecycle = new Mock<IAepOptionSetLifecycle>(MockBehavior.Strict);
        var uid = registration.Value.Uid;
        var target = new ResourceLifecycleTarget(uid, ScopedResourceAddress.Create(ResourceScopeRef.Instance,
            registration.Value.Namespace, ExtensionKinds.ExtensionRegistration, registration.Value.Name), "2.0");
        var canAdoptOriginal = true;
        lifecycle.Setup(store => store.FindAsync(uid, "source-provider", "git", ExtensionOptionScopes.SourceChannel,
                "git/source-channel", "1.0", digest, default))
            .ReturnsAsync(() => canAdoptOriginal ? null : new(new(target with { Version = "1.0" }, IsListed: false), null));
        lifecycle.Setup(store => store.FindAsync(uid, "source-provider", "git", ExtensionOptionScopes.SourceChannel,
                "git/source-channel", "2.0", digest, default))
            .ReturnsAsync(new ResourceLifecycleSnapshot(new(target, IsListed: false), null));
        var (sources, bindings) = fixture.CreateBindingServices(lifecycle.Object);
        var initialManifest = Publication("1");
        var published = await sources.ImportYamlAsync(initialManifest, default);
        var selection = new SourceBindingSelection
        {
            Name = "git-distribution",
            TargetKind = SourceKinds.SourceProvider,
            Target = new ResourceReference("git-local")
        };
        var binding = await bindings.ConfigureAsync("agentstration", "official-samples", published.Version.Uid,
            [selection], published.Source.Configuration.ETag!, default);

        canAdoptOriginal = false;
        var refusal = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => sources.ImportYamlAsync(Publication("2", "2.0"), default));
        Assert.AreEqual("source_channel_option_version_unlisted", refusal.Code);
        Assert.HasCount(1, await sources.ListVersionsAsync("agentstration", "official-samples", default));
        var unchanged = await sources.GetAsync("agentstration", "official-samples", default);
        Assert.IsNotNull(unchanged);
        Assert.AreEqual(published.Version.Uid, unchanged.Observed!.Definition.LastSuccessfulVersionUid);
        Assert.AreEqual(binding.Status.ConfigurationETag, unchanged.Configuration.ETag);

        var replay = await sources.ImportYamlAsync(initialManifest, default);
        Assert.AreEqual(SourceImportOutcome.Unchanged, replay.Outcome);
        Assert.AreEqual(published.Version.Uid, replay.Version.Uid);
        var retained = await sources.ImportYamlAsync(Publication("2"), default);
        Assert.AreEqual(SourceImportOutcome.Created, retained.Outcome);
        Assert.AreEqual("1.0", retained.Version.Definition.PublishedDefinition.Channels.Single().Configuration.Version);

        await sources.ImportYamlAsync(Publication("1").Replace("official-samples", "unbound-samples", StringComparison.Ordinal), default);
        var unbound = await sources.ImportYamlAsync(Publication("2", "2.0").Replace("official-samples", "unbound-samples", StringComparison.Ordinal), default);
        Assert.AreEqual(SourceImportOutcome.Created, unbound.Outcome);
        lifecycle.Verify(store => store.FindAsync(uid, "source-provider", "git", ExtensionOptionScopes.SourceChannel,
            "git/source-channel", "1.0", digest, default), Times.Once);
        lifecycle.Verify(store => store.FindAsync(uid, "source-provider", "git", ExtensionOptionScopes.SourceChannel,
            "git/source-channel", "2.0", digest, default), Times.Once);
        lifecycle.VerifyNoOtherCalls();

        string Publication(string version, string optionVersion = "1.0") => Manifest(version, "Published name", includeChannel: true)
            .Replace("version: \"1.0\"", $"version: \"{optionVersion}\"", StringComparison.Ordinal)
            .Replace("sha256:test", digest, StringComparison.Ordinal);
    }

    private static ExtensionRegistrationResource Extension(ResourceScopeRef? scopeRef = null) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ExtensionKinds.ExtensionRegistration,
        Metadata = new ResourceMetadata { Name = "source-extension" },
        ScopeRef = scopeRef ?? ResourceScopeRef.Instance,
        Definition = new ExtensionRegistrationProperties
        {
            DisplayName = "Source extension",
            Endpoint = new Uri("http://127.0.0.1:5300"),
            Source = scopeRef?.Kind == ResourceScopeKind.Tenant
                ? ExtensionRegistrationSource.Manual
                : ExtensionRegistrationSource.Configuration
        }
    };

    private static SourceProviderResource SourceProvider(ResourceScopeRef? scopeRef = null) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = SourceResourceKinds.SourceProvider,
        Metadata = new ResourceMetadata { Name = "git-local" },
        ScopeRef = scopeRef,
        Definition = new SourceProviderProperties
        {
            DisplayName = "Local Git provider",
            Extension = new("source-extension", scopeRef),
            ContributionId = "git"
        }
    };

    private sealed class Fixture : IDisposable
    {
        public static readonly Guid TenantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        public static readonly Guid WorkspaceId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        private readonly CurrentRequestContext context;
        private readonly IResourceReferenceResolver references;
        private readonly ResourceScopeOperationService operations;
        private readonly IDisposable systemScope;
        private readonly IEnumerable<IExtensionInspector> inspectors;

        public Fixture(IEnumerable<IExtensionInspector>? inspectors = null)
        {
            this.inspectors = inspectors ?? [];
            context = new CurrentRequestContext();
            systemScope = context.PushSystem();
            Store = new MemoryStore();
            var scopes = new TestScopeResolver();
            references = new ResourceReferenceResolver(Store, scopes);
            operations = new ResourceScopeOperationService(
                context,
                context,
                null!,
                null!,
                null!,
                scopes);
            Registrations = new ExtensionRegistrationManagementService(Store, references, operations);
            SourceProviders = new SourceProviderManagementService(Store, references, operations, this.inspectors, TimeProvider.System);
        }

        public MemoryStore Store { get; }
        public ExtensionRegistrationManagementService Registrations { get; }
        public SourceProviderManagementService SourceProviders { get; }

        public (SourceManagementService Sources, SourceBindingManagementService Bindings) CreateBindingServices(IAepOptionSetLifecycle? lifecycle = null)
        {
            var remoteManifests = new Mock<ISourceManifestRetriever>(MockBehavior.Strict);
            var verificationIndex = new Mock<ISourceVerificationIndexProvider>(MockBehavior.Loose);
            verificationIndex.Setup(index => index.GetAsync(CancellationToken.None))
                .ReturnsAsync((VerifiedSourceIndexManifest?)null);
            var sources = new SourceManagementService(Store, context, new SourceManifestReader(),
                remoteManifests.Object, TimeProvider.System, operations, new SourceVerificationService(verificationIndex.Object, []),
                references, lifecycle);
            return (sources, new SourceBindingManagementService(sources, Store, references, inspectors, operations, lifecycle));
        }

        public void Dispose() => systemScope.Dispose();
    }

    private sealed class FakeInspector : IExtensionInspector
    {
        public bool IncludeContribution { get; set; } = true;
        public IReadOnlyList<ExtensionOptionSet> OptionSets { get; init; } = [];
        public bool CanHandle(string providerType) => true;
        public bool CanInspectEndpoint(Uri endpoint) => true;
        public ValueTask<ExtensionInspection> InspectAsync(ModelProviderConfiguration provider, CancellationToken cancellationToken = default) =>
            InspectAsync(provider.Name, provider.Endpoint, cancellationToken);
        public ValueTask<ExtensionInspection> InspectAsync(string registrationName, Uri endpoint, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ExtensionInspection(
                registrationName,
                endpoint,
                "available",
                new("source-extension", "Source extension", "1.0.0", null),
                IncludeContribution ? [new("source-provider", "git")] : [],
                OptionSets));
    }

    private sealed class TestScopeResolver : IResourceScopeResolver
    {
        private static readonly ResourceScope Instance = new(1, ResourceScopeRef.Instance, ResourceScopeKind.Instance, "instance", null);
        private static readonly ResourceScope Tenant = new(2, ResourceScopeRef.Tenant(Fixture.TenantId), ResourceScopeKind.Tenant, Fixture.TenantId.ToString("D"), 1);
        private static readonly ResourceScope Workspace = new(3, ResourceScopeRef.Workspace(Fixture.WorkspaceId), ResourceScopeKind.Workspace, Fixture.WorkspaceId.ToString("D"), 2);

        public Task<ResolvedResourceScope?> ResolveAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
            Task.FromResult<ResolvedResourceScope?>(scopeRef == ResourceScopeRef.Instance
                ? new(Instance, [])
                : scopeRef == Tenant.Ref
                    ? new(Tenant, [Instance])
                    : scopeRef == Workspace.Ref
                        ? new(Workspace, [Tenant, Instance])
                        : null);
    }

    private sealed class MemoryStore : IResourceStore
    {
        private readonly Dictionary<ScopedResourceAddress, (Resource Value, string ETag, DateTimeOffset At)> values = [];
        private long version;

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<StoredResource<T>?> GetAsync<T>(ResourceKey key, CancellationToken cancellationToken) where T : Resource =>
            GetExactAsync<T>(key.AtScope(ResourceScopeRef.Instance), cancellationToken);

        public Task<StoredResource<T>?> GetExactAsync<T>(ScopedResourceAddress address, CancellationToken cancellationToken) where T : Resource =>
            Task.FromResult(values.TryGetValue(address, out var entry) && entry.Value is T typed
                ? new StoredResource<T>(typed, entry.ETag, entry.At)
                : null);

        public Task<IReadOnlyList<StoredResource<T>>> ListAsync<T>(string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource =>
            Task.FromResult<IReadOnlyList<StoredResource<T>>>(values
                .Where(value => value.Key.Address.Kind == kind && value.Value.Value is T)
                .Select(value => new StoredResource<T>((T)value.Value.Value, value.Value.ETag, value.Value.At))
                .Skip(skip)
                .Take(take)
                .ToArray());

        public Task<IReadOnlyList<StoredResource<T>>> ListExactAsync<T>(ResourceScopeRef scopeRef, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource =>
            Task.FromResult<IReadOnlyList<StoredResource<T>>>(values
                .Where(value => value.Key.ScopeRef == scopeRef && value.Key.Address.Kind == kind && value.Value.Value is T)
                .Select(value => new StoredResource<T>((T)value.Value.Value, value.Value.ETag, value.Value.At))
                .Skip(skip)
                .Take(take)
                .ToArray());

        public Task<IReadOnlyList<StoredResource<T>>> ListVisibleAsync<T>(ResourceScopeRef targetScopeRef, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource =>
            ListExactAsync<T>(targetScopeRef, kind, skip, take, cancellationToken);

        public Task<StoredResource<T>> PutAsync<T>(T resource, string? ifMatch, bool ifNoneMatch, CancellationToken cancellationToken) where T : Resource =>
            PutExactAsync(resource.ScopeRef ?? ResourceScopeRef.Instance, resource, ifMatch, ifNoneMatch, cancellationToken);

        public Task<StoredResource<T>> PutExactAsync<T>(ResourceScopeRef scopeRef, T resource, string? ifMatch, bool ifNoneMatch, CancellationToken cancellationToken) where T : Resource
        {
            var key = ScopedResourceAddress.Create(scopeRef, resource.Namespace, resource.Kind, resource.Name);
            if (ifNoneMatch && values.ContainsKey(key)) throw new ResourceConcurrencyException("Already exists.");
            var etag = $"\"{Interlocked.Increment(ref version)}\"";
            var value = resource.WithSystemState(resource.Uid == Guid.Empty ? Guid.NewGuid() : resource.Uid, scopeRef, etag);
            values[key] = (value, etag, DateTimeOffset.UnixEpoch);
            return Task.FromResult(new StoredResource<T>((T)value, etag, DateTimeOffset.UnixEpoch));
        }

        public Task<StoredResource<T>> CreateImmutableAsync<T>(T resource, CancellationToken cancellationToken) where T : Resource =>
            PutAsync(resource, null, true, cancellationToken);

        public Task DeleteAsync(ResourceKey key, string? ifMatch, CancellationToken cancellationToken) =>
            DeleteExactAsync(key.AtScope(ResourceScopeRef.Instance), ifMatch, cancellationToken);

        public Task DeleteExactAsync(ScopedResourceAddress address, string? ifMatch, CancellationToken cancellationToken)
        {
            values.Remove(address);
            return Task.CompletedTask;
        }
    }
}
