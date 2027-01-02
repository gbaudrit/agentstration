using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Security.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using CatalogueOperation = Agentstration.ResourceManagement.Contracts.ResourceLifecycleOperation;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class AepOptionSetVersionRegistryTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;
    private const string ExtensionId = "options-fixture";

    [TestMethod]
    public async Task AttestationAndLifecycleRemainExactAcrossInstallationsAndRestart()
    {
        var directory = Directory.CreateTempSubdirectory("aep-option-lifecycle-");
        var connection = $"Data Source={Path.Combine(directory.FullName, "app.db")};Pooling=False";
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var feed = new OptionFeed();
        AepObservedOptionSetVersion first;
        AepObservedOptionSetVersion second;
        ScopedResourceAddress firstRegistration;
        try
        {
            await using (var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, false, TimeProvider.System))
            {
                using var scope = host.GetRequiredService<CurrentRequestContext>().PushInstance(new(actor, Guid.Empty, Guid.Empty));
                var store = host.GetRequiredService<IResourceStore>();
                await store.InitializeAsync(default);
                firstRegistration = await SeedAsync(store, firstId, "first");
                var secondRegistration = await SeedAsync(store, secondId, "second");
                var (registry, service) = Build(host, actor, feed);
                Assert.HasCount(0, await registry.ListAsync(firstRegistration, ExtensionId, firstId, default));
                Assert.AreEqual(0, feed.Requests);
                first = (await registry.ObserveAsync(firstRegistration, ExtensionId, firstId, default)).Single();
                second = (await registry.ObserveAsync(secondRegistration, ExtensionId, secondId, default)).Single();
                Assert.AreNotEqual(first.Uid, second.Uid);
                Assert.AreNotEqual(first.Address, second.Address);
                Assert.IsTrue(first.IsListed);
                Assert.IsTrue(second.IsListed);
                _ = await service.ChangeAsync(new(Target(first), CatalogueOperation.Unlist), null, default);
                feed.Deprecated = true;
                feed.ExtensionVersion = "2.0.0";
                var observedAgain = (await registry.ObserveAsync(firstRegistration, ExtensionId, firstId, default)).Single();
                Assert.AreEqual(first.Uid, observedAgain.Uid);
                Assert.AreEqual("2.0.0", observedAgain.Identity.ExtensionVersion);
                Assert.IsTrue(observedAgain.PublisherDeprecated);
                var snapshot = await service.GetAsync(first.Uid, first.Identity.Version, default);
                Assert.IsFalse(snapshot.State.IsListed);
                Assert.IsTrue(snapshot.PublisherDeprecated);
                var forbidden = await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() => service.ChangeAsync(
                    new(Target(first), CatalogueOperation.Undeprecate), snapshot.ETag, default));
                Assert.AreEqual("resource_lifecycle_publisher_deprecated", forbidden.Code);
                feed.ChangedSchema = true;
                var drift = await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() => registry.ObserveAsync(firstRegistration, ExtensionId, firstId, default));
                Assert.AreEqual("aep_option_set_attestation_changed", drift.Code);
            }
            var requests = feed.Requests;
            await using var reopened = BootstrapDeclarativeRecoveryTests.CreateHost(connection, false, TimeProvider.System);
            using var actorScope = reopened.GetRequiredService<CurrentRequestContext>().PushInstance(new(actor, Guid.Empty, Guid.Empty));
            var (readOnly, lifecycle) = Build(reopened, actor, feed);
            Assert.AreEqual(first.Uid, (await readOnly.ListAsync(firstRegistration, ExtensionId, firstId, default)).Single().Uid);
            var found = (await FindAsync(readOnly, first, "MODEL"))!;
            Assert.AreEqual(Target(first), found.State.Target);
            Assert.IsFalse(found.State.IsListed);
            Assert.IsTrue(found.PublisherDeprecated);
            Assert.IsTrue((await FindAsync(readOnly, second, "model"))!.State.IsListed);
            Assert.AreEqual(requests, feed.Requests);

            var resources = reopened.GetRequiredService<IResourceStore>();
            var registration = (await resources.GetByUidAsync<ExtensionRegistrationResource>(first.Identity.RegistrationUid, default))!;
            registration = await resources.PutExactAsync(Owner, registration.Value with
            {
                Generation = 2,
                Definition = registration.Value.Definition with { DisplayName = "Renamed installation" }
            }, registration.ETag, false, default);
            await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() => FindAsync(readOnly, first, "model"));
            feed.ChangedSchema = false;
            var renewed = (await readOnly.ObserveAsync(firstRegistration, ExtensionId, firstId, default)).Single();
            Assert.AreEqual(first.Uid, renewed.Uid);
            Assert.AreEqual(found.ETag, renewed.LifecycleETag);
            Assert.IsFalse(renewed.IsListed);
            requests = feed.Requests;
            _ = await resources.PutExactAsync(Owner, registration.Value with
            {
                Generation = 3,
                Definition = registration.Value.Definition with { Endpoint = new("https://different.fixture.invalid/") }
            }, registration.ETag, false, default);
            var stale = await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() => FindAsync(readOnly, first, "model"));
            Assert.AreEqual("aep_option_set_attestation_changed", stale.Code);
            var unavailable = await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() => lifecycle.GetAsync(first.Uid, first.Identity.Version, default));
            Assert.AreEqual("resource_lifecycle_target_not_found", unavailable.Code);
            Assert.IsTrue((await FindAsync(readOnly, second, "model"))!.State.IsListed);
            Assert.AreEqual(requests, feed.Requests);
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task TenantAndWorkspaceKeepSeparateProvenOwnersAndSourceOptions()
    {
        var directory = Directory.CreateTempSubdirectory("aep-option-scopes-");
        var connection = $"Data Source={Path.Combine(directory.FullName, "app.db")};Pooling=False";
        var actor = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var tenantScope = ResourceScopeRef.Tenant(tenant);
        var workspaceScope = ResourceScopeRef.Workspace(workspace);
        var tenantInstance = Guid.NewGuid();
        var workspaceInstance = Guid.NewGuid();
        var feed = new OptionFeed { Source = true };
        AepObservedOptionSetVersion tenantVersion;
        AepObservedOptionSetVersion workspaceVersion;
        ScopedResourceAddress tenantRegistration;
        ScopedResourceAddress workspaceRegistration;
        try
        {
            await using (var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, false, TimeProvider.System))
            {
                var store = host.GetRequiredService<IResourceStore>();
                var context = host.GetRequiredService<CurrentRequestContext>();
                using (context.PushSystem())
                {
                    await store.InitializeAsync(default);
                    var identities = host.GetRequiredService<IIdentityStore>();
                    await identities.AddTenantAsync(new(tenant, "options", "Options", TenantStatus.Active, DateTimeOffset.UtcNow), default);
                    await identities.AddWorkspaceAsync(new(workspace, tenant, "workspace", "Workspace", WorkspaceStatus.Active, DateTimeOffset.UtcNow), default);
                    tenantRegistration = await SeedAsync(store, tenantInstance, "tenant", tenantScope);
                    workspaceRegistration = await SeedAsync(store, workspaceInstance, "workspace", workspaceScope);
                }
                var (registry, service) = Build(host, actor, feed);
                using (context.PushTenant(actor, tenant))
                {
                    tenantVersion = (await registry.ObserveAsync(tenantRegistration, ExtensionId, tenantInstance, default)).Single();
                    Assert.AreEqual(tenantScope, tenantVersion.Address.ScopeRef);
                    await service.ChangeAsync(new(Target(tenantVersion), CatalogueOperation.Unlist), null, default);
                }
                using (context.Push(new(actor, tenant, workspace)))
                {
                    var requests = feed.Requests;
                    await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => registry.ObserveAsync(
                        tenantRegistration, ExtensionId, tenantInstance, default));
                    await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() => registry.ObserveAsync(
                        workspaceRegistration, ExtensionId, tenantInstance, default));
                    Assert.AreEqual(requests, feed.Requests);
                    workspaceVersion = (await registry.ObserveAsync(workspaceRegistration, ExtensionId, workspaceInstance, default)).Single();
                    Assert.AreEqual(workspaceScope, workspaceVersion.Address.ScopeRef);
                    Assert.AreNotEqual(tenantVersion.Uid, workspaceVersion.Uid);
                    Assert.IsTrue(workspaceVersion.IsListed);
                    await Assert.ThrowsExactlyAsync<ResourceLifecycleException>(() => service.ChangeAsync(
                        new(Target(tenantVersion), CatalogueOperation.List), null, default));
                }
            }
            var total = feed.Requests;
            await using var reopened = BootstrapDeclarativeRecoveryTests.CreateHost(connection, false, TimeProvider.System);
            var reopenedContext = reopened.GetRequiredService<CurrentRequestContext>();
            var (readOnly, _) = Build(reopened, actor, feed);
            using (reopenedContext.PushTenant(actor, tenant))
            {
                var version = (await readOnly.ListAsync(tenantRegistration, ExtensionId, tenantInstance, default)).Single();
                Assert.AreEqual(tenantVersion.Uid, version.Uid);
                Assert.IsFalse(version.IsListed);
            }
            using (reopenedContext.Push(new(actor, tenant, workspace)))
            {
                var version = (await readOnly.ListAsync(workspaceRegistration, ExtensionId, workspaceInstance, default)).Single();
                Assert.AreEqual(workspaceVersion.Uid, version.Uid);
                Assert.IsTrue(version.IsListed);
            }
            Assert.AreEqual(total, feed.Requests);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static ResourceLifecycleTarget Target(AepObservedOptionSetVersion version) => new(version.Uid, version.Address, version.Identity.Version);

    private static Task<ResourceLifecycleSnapshot?> FindAsync(AepOptionSetVersionRegistry registry, AepObservedOptionSetVersion version,
        string contribution) => registry.FindAsync(version.Identity.RegistrationUid, version.Identity.ContributionKind, contribution,
            version.Identity.OptionScope, version.Identity.OptionSet, version.Identity.Version, version.Identity.SchemaDigest, default);

    private static (AepOptionSetVersionRegistry Registry, ResourceLifecycleService Lifecycle) Build(IServiceProvider host, Guid actor, OptionFeed feed)
    {
        var store = host.GetRequiredService<IResourceStore>();
        var context = host.GetRequiredService<CurrentRequestContext>();
        var platform = new Mock<IPlatformAuthorizationService>();
        platform.Setup(value => value.IsPlatformAdministratorAsync(actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var scopes = new ResourceScopeOperationService(context, context, Mock.Of<IAuthorizationService>(), platform.Object,
            host.GetRequiredService<IIdentityStore>(), host.GetRequiredService<IResourceScopeResolver>());
        var secrets = new Mock<ISecretResolver>(MockBehavior.Strict);
        secrets.Setup(value => value.ResolveAsync(It.IsAny<SecretReference>(), It.IsAny<SecretResolutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SecretReference reference, SecretResolutionContext _, CancellationToken _) =>
                new ResolvedSecret(reference.Address, new(ResourceNamespace.Default, "Vault", "fixture"), new("fixture-transport"u8)));
        var lifecycle = host.GetRequiredService<IResourceLifecycleStore>();
        var registry = new AepOptionSetVersionRegistry(store, lifecycle, scopes, context, feed, secrets.Object, new());
        var identity = new AepOptionSetVersionRegistry.IdentityContributor(store, scopes, context);
        return (registry, new(new ResourceIdentityCatalog(store, [identity]), lifecycle, scopes, Mock.Of<IResourceAccessPolicyService>(MockBehavior.Strict),
            host.GetRequiredService<IResourceGovernanceContext>(), Mock.Of<ISecurityAuditWriter>()));
    }

    private static async Task<ScopedResourceAddress> SeedAsync(IResourceStore store, Guid instanceId, string name, ResourceScopeRef? scope = null)
    {
        var owner = scope ?? Owner;
        var endpoint = new Uri($"https://{name}.fixture.invalid/");
        _ = await store.PutExactAsync(owner, new ExtensionRegistrationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = owner,
            Kind = ExtensionKinds.ExtensionRegistration,
            Metadata = new() { Name = name },
            Generation = 1,
            Definition = new()
            {
                DisplayName = name,
                Endpoint = endpoint,
                ExpectedExtensionId = ExtensionId,
                AuthenticationMode = AepTransportAuthenticationMode.StaticBearer,
                EnrollmentMode = AepEnrollmentMode.SharedKeyFile,
                Source = ExtensionRegistrationSource.Configuration,
                Credential = new("fixture-reference", owner)
            }
        }, null, true, default);
        _ = await store.PutExactAsync(Owner, new AepEnrollmentRequestResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = Owner,
            Kind = ExtensionKinds.AepEnrollmentRequest,
            Metadata = new() { Name = instanceId.ToString("N") },
            Generation = 1,
            Definition = new()
            {
                InstanceId = instanceId,
                ExtensionId = ExtensionId,
                ExtensionName = ExtensionId,
                ExtensionVersion = "1.0.0",
                TargetScopeRef = owner,
                RegistrationName = name,
                Endpoint = endpoint,
                AnnouncedAt = DateTimeOffset.UtcNow,
                EnrollmentMode = AepEnrollmentMode.SharedKeyFile,
                State = AepEnrollmentState.Available
            }
        }, null, true, default);
        return new(owner, ResourceNamespace.Default, ExtensionKinds.ExtensionRegistration, name);
    }

    private sealed class OptionFeed : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests { get; private set; }
        public bool Deprecated { get; set; }
        public bool ChangedSchema { get; set; }
        public bool Source { get; init; }
        public string ExtensionVersion { get; set; } = "1.0.0";
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
            var body = request.RequestUri!.AbsolutePath switch
            {
                AepProtocol.DiscoveryPath => JsonContent.Create(new AepManifest(AepProtocol.Version, new(ExtensionId, ExtensionId, ExtensionVersion),
                    new Dictionary<string, AepCapabilityDescriptor> { [AepCapabilityNames.Configuration] = new("1.0", AepProtocol.ConfigurationPath) },
                    new([new("model", "Fixture Model", new())], SourceProviders: [new("source", "Fixture Source")])), options: AepProtocol.JsonOptions),
                AepProtocol.ConfigurationPath => JsonContent.Create(new AepConfigurationCatalog([new("options", Source ? AepContributionKinds.SourceProvider : AepContributionKinds.ModelProvider,
                    Source ? "source" : "model", Source ? AepOptionScopes.SourceChannel : AepOptionScopes.ModelProfile, "1.0.0", [AepOptionSetVersionDescriptor.Create("1.0.0",
                        JsonSerializer.SerializeToElement(new { type = ChangedSchema ? "string" : "object" }), Deprecated)])]), options: AepProtocol.JsonOptions),
                _ => throw new InvalidOperationException("Unexpected protocol fixture request.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
    }
}
