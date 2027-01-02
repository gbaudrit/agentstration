using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Security.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class NativeManifestBindingReferenceTests
{
    [TestMethod]
    public async Task ParameterBindingReusesTheExactNativeIdentityAndDescendantUseGrant()
    {
        var fixture = new Fixture();
        Assert.AreEqual(Snapshot(fixture.Parameter), await fixture.ResolveAsync(fixture.ParameterReference));

        fixture.Parameter = fixture.Parameter with
        {
            Value = fixture.Parameter.Value with { Definition = fixture.Parameter.Value.Definition with { UsePolicy = new() } }
        };
        Assert.IsNull(await fixture.ResolveAsync(fixture.ParameterReference));
        Assert.AreEqual(Snapshot(fixture.Parameter), await fixture.Resolver.ResolveAsync(
            fixture.Consumer with { ScopeRef = fixture.Tenant }, fixture.ParameterReference, default));
    }

    [TestMethod]
    public async Task ResolverDeclinesUnsupportedMissingNonExactAndDeniedReferences()
    {
        var fixture = new Fixture();
        Assert.IsNull(await fixture.ResolveAsync(fixture.ParameterReference with { Version = "2.0.0" }));
        Assert.IsNull(await fixture.ResolveAsync(fixture.ParameterReference with { Kind = "Flow" }));
        Assert.IsNull(await fixture.ResolveAsync(fixture.ParameterReference with { ScopeRef = default }));
        Assert.IsNull(await fixture.ResolveAsync(fixture.ParameterReference with { Name = "missing" }));
        Assert.IsNull(await fixture.ResolveAsync(fixture.SecretReference with { Name = "missing" }));
        Assert.IsNull(await fixture.ResolveAsync(fixture.SecretReference with { Kind = SecretResourceKinds.Vault }));
        Assert.IsNull(await fixture.ResolveAsync(fixture.ParameterReference with { Namespace = ResourceNamespace.Default }));
        Assert.IsNull(await fixture.ResolveAsync(fixture.ParameterReference with { ScopeRef = fixture.Workspace }));
        Assert.IsNull(await fixture.Resolver.ResolveAsync(fixture.Consumer with { ScopeRef = fixture.OtherWorkspace },
            fixture.ParameterReference, default));

        fixture.Store.Setup(store => store.GetExactAsync<ParameterResource>(fixture.ParameterReference.Address, default))
            .ThrowsAsync(new ResourceScopeAccessDeniedException(fixture.Tenant));
        Assert.IsNull(await fixture.ResolveAsync(fixture.ParameterReference));
        fixture.AssertNoProviderOrAuditWrites();
    }

    [TestMethod]
    [DataRow(true, true, true, true)]
    [DataRow(false, true, true, true)]
    [DataRow(true, false, true, true)]
    [DataRow(true, true, false, true)]
    [DataRow(true, true, true, false)]
    public async Task SecretBindingRequiresSecretUseAndExactVaultAvailabilityWithoutReadingIt(
        bool secretUse, bool vaultUse, bool vaultExists, bool providerRegistered)
    {
        var fixture = new Fixture(providerRegistered) { SecretUse = secretUse, VaultUse = vaultUse, VaultExists = vaultExists };
        var result = await fixture.ResolveAsync(fixture.SecretReference);

        Assert.AreEqual(secretUse && vaultUse && vaultExists && providerRegistered ? Snapshot(fixture.Secret) : null, result);
        fixture.AssertNoProviderOrAuditWrites();
    }

    [TestMethod]
    public async Task PreparerUsesNativeAuthorizationAndKeepsSecretEvidenceAndDefinitionReferenceOnly()
    {
        var fixture = new Fixture();
        var reader = new ResourceManifestCatalogReader([new ConnectedServiceManifestDefinitionValidator()]);
        var manifest = ReadManifest(reader, fixture.Consumer);
        var preparer = new ResourceManifestBindingPreparer(reader, fixture.Resolver);
        ResourceManifestBindingSelection[] selections =
        [
            new("endpoint", new(Reference: fixture.ParameterReference)),
            new("credentials", new(Reference: fixture.SecretReference))
        ];

        var prepared = await preparer.PrepareAsync(manifest, fixture.Workspace, null, selections, default);
        var native = ResourceManifestSerializer.FromJsonStrict<ConnectedServiceProperties>(prepared.Document.Definition.GetRawText());
        Assert.AreEqual(fixture.ParameterReference.Address.Address, native.Bindings[0].Parameter!.Address);
        Assert.AreEqual(fixture.SecretReference.Address.Address, native.Bindings[1].Secret!.Address);
        Assert.AreEqual(fixture.Tenant, native.Bindings[1].Secret!.ScopeRef);
        var secretEvidence = prepared.Bindings.Single(binding => binding.Kind == ResourceManifestBindingKind.SecretReference);
        Assert.AreEqual(Snapshot(fixture.Secret), secretEvidence.Native);
        Assert.IsNull(secretEvidence.Literal);
        Assert.IsFalse(JsonSerializer.Serialize(prepared).Contains(fixture.Secret.Value.Definition.Key, StringComparison.Ordinal));

        fixture.VaultUse = false;
        var denied = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() =>
            preparer.PrepareAsync(manifest, fixture.Workspace, null, selections, default));
        Assert.AreEqual("manifest_binding_reference_unavailable", denied.Issues.Single().Code);
        fixture.AssertNoProviderOrAuditWrites();
    }

    private static CatalogResourceManifest ReadManifest(ResourceManifestCatalogReader reader, ScopedResourceAddress target)
    {
        var value = new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = target.Kind,
            metadata = new { name = target.Name, @namespace = target.Namespace },
            bindings = new ResourceManifestBindingSlot[]
            {
                new() { Name = "endpoint", Kind = ResourceManifestBindingKind.Resource, TargetKind = ParameterResourceKinds.Parameter },
                new() { Name = "credentials", Kind = ResourceManifestBindingKind.SecretReference }
            },
            definition = new
            {
                displayName = "Fixture service",
                type = new ConnectedServiceTypeReference
                {
                    Type = new("web", target.ScopeRef, target.Namespace),
                    TypeUid = Guid.Parse("652f46eb-bf59-4952-807b-def5abc7d61c"),
                    Version = "1.0.0",
                    SchemaDigest = "declared-type-digest"
                },
                options = new { },
                bindings = new object[]
                {
                    new { inputId = "endpoint", kind = "parameter", parameter = new { binding = "endpoint" } },
                    new { inputId = "credentials", kind = "secret", secret = new { binding = "credentials" } }
                }
            }
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web);
        using var document = JsonDocument.Parse(bytes);
        return reader.ReadManifest(new(new("local", "fixture"), ResourceManifestCatalogReader.Digest("fixture index"u8)), new()
        {
            Identity = new(target.Kind, target.Namespace, target.Name, "1.0.0"),
            Path = "service.json",
            ContentDigest = ResourceManifestCatalogReader.Digest(bytes),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(document.RootElement)
        }, bytes);
    }

    private static ResourceIdentitySnapshot Snapshot<T>(StoredResource<T> stored) where T : Resource =>
        new(stored.Value.Uid, stored.Value.ScopeRef!.Value, stored.Value.Namespace, stored.Value.Kind,
            stored.Value.Name, stored.Value.Generation, null, stored.ETag);

    private sealed class Fixture
    {
        private readonly Mock<ISecretVaultProvider> provider = new(MockBehavior.Strict);
        private readonly Mock<ISecurityAuditWriter> audit = new(MockBehavior.Strict);
        private readonly ResourceNamespace resourceNamespace = new("fixture");
        internal ResourceScopeRef Tenant { get; } = ResourceScopeRef.Tenant(Guid.Parse("bfa327c7-a1ea-4c8c-82db-68dc4dc6ba8c"));
        internal ResourceScopeRef Workspace { get; } = ResourceScopeRef.Workspace(Guid.Parse("1e2b51e8-626f-41fd-9d47-aa8c5655515c"));
        internal ResourceScopeRef OtherWorkspace { get; } = ResourceScopeRef.Workspace(Guid.Parse("990055c5-fccd-4353-94c9-351f74d72d1e"));
        internal ScopedResourceAddress Consumer => new(Workspace, resourceNamespace, ConnectedServiceResourceKinds.ConnectedService, "service");
        internal ResourceManifestBindingReference ParameterReference => new(Tenant, resourceNamespace, ParameterResourceKinds.Parameter, "endpoint");
        internal ResourceManifestBindingReference SecretReference => new(Tenant, resourceNamespace, SecretResourceKinds.Secret, "credentials");
        internal Mock<IResourceStore> Store { get; } = new(MockBehavior.Strict);
        internal StoredResource<ParameterResource> Parameter { get; set; }
        internal StoredResource<SecretResource> Secret { get; }
        internal NativeManifestBindingReferenceResolver Resolver { get; }
        internal bool SecretUse { get; set; } = true;
        internal bool VaultUse { get; set; } = true;
        internal bool VaultExists { get; set; } = true;

        internal Fixture(bool providerRegistered = true)
        {
            var vault = new StoredResource<VaultResource>(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SecretResourceKinds.Vault,
                ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = "vault", Namespace = resourceNamespace },
                Uid = Guid.Parse("7721ab76-5080-4702-8ffe-304a399efeb3"),
                Generation = 3,
                Definition = new() { DisplayName = "Fixture Vault", ProviderType = "fixture-provider" }
            }, "vault-etag", DateTimeOffset.UnixEpoch);
            Parameter = new(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ParameterResourceKinds.Parameter,
                ScopeRef = Tenant,
                Metadata = new() { Name = ParameterReference.Name, Namespace = resourceNamespace },
                Uid = Guid.Parse("7aa922bd-5ac8-4f07-841d-b0fe7e85df46"),
                Generation = 5,
                Definition = new()
                {
                    DisplayName = "Fixture Parameter",
                    ValueType = ParameterValueType.Text,
                    Value = JsonSerializer.SerializeToElement("sample"),
                    UsePolicy = new() { Grants = [new(Workspace)] }
                }
            }, "parameter-etag", DateTimeOffset.UnixEpoch);
            Secret = new(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SecretResourceKinds.Secret,
                ScopeRef = Tenant,
                Metadata = new() { Name = SecretReference.Name, Namespace = resourceNamespace },
                Uid = Guid.Parse("de48a1e2-67d1-4fee-a293-b208a97f3357"),
                Generation = 7,
                Definition = new() { DisplayName = "Fixture Secret", Key = "fixture-provider-key", Vault = new("vault", ResourceScopeRef.Instance, resourceNamespace) }
            }, "secret-etag", DateTimeOffset.UnixEpoch);
            var vaultAddress = new ScopedResourceAddress(ResourceScopeRef.Instance, resourceNamespace, SecretResourceKinds.Vault, vault.Value.Name);
            Store.Setup(store => store.GetExactAsync<ParameterResource>(It.IsAny<ScopedResourceAddress>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ScopedResourceAddress address, CancellationToken _) => address == ParameterReference.Address ? Parameter : null);
            Store.Setup(store => store.GetExactAsync<SecretResource>(It.IsAny<ScopedResourceAddress>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ScopedResourceAddress address, CancellationToken _) => address == SecretReference.Address ? Secret : null);
            Store.Setup(store => store.GetExactAsync<VaultResource>(vaultAddress, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => VaultExists ? vault : null);

            var scopes = ScopeResolver();
            var identities = new Mock<IResourceIdentityCatalog>(MockBehavior.Strict);
            identities.Setup(catalog => catalog.GetIdentityByUidAsync(Secret.Value.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(Secret));
            identities.Setup(catalog => catalog.GetIdentityByUidAsync(vault.Value.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(vault));
            var policies = new Mock<IResourceAccessPolicyStore>(MockBehavior.Strict);
            policies.Setup(store => store.GetAsync(Secret.Value.Uid, Tenant, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Grant(Secret, Workspace, SecretUse));
            policies.Setup(store => store.GetAsync(vault.Value.Uid, ResourceScopeRef.Instance, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Grant(vault, Tenant, VaultUse));
            var operations = Mock.Of<IResourceScopeOperations>();
            var access = new ResourceAccessPolicyService(identities.Object, policies.Object, scopes, operations, audit.Object);
            var use = new DescendantResourceUseAuthorizer(scopes);
            provider.SetupGet(value => value.ProviderType).Returns("fixture-provider");
            Resolver = new(new(Store.Object, operations, use, []),
                new(Store.Object, Mock.Of<IResourceReferenceResolver>(), operations, Mock.Of<ICurrentRequestContext>(),
                    Mock.Of<IRequestContextScopeFactory>(), use, access, providerRegistered ? [provider.Object] : []));
        }

        internal Task<ResourceIdentitySnapshot?> ResolveAsync(ResourceManifestBindingReference reference) =>
            Resolver.ResolveAsync(Consumer, reference, default);

        internal void AssertNoProviderOrAuditWrites()
        {
            provider.VerifyGet(value => value.ProviderType, Times.AtMostOnce());
            provider.VerifyNoOtherCalls();
            audit.VerifyNoOtherCalls();
        }

        private IResourceScopeResolver ScopeResolver()
        {
            var instance = new ResourceScope(1, ResourceScopeRef.Instance, ResourceScopeKind.Instance, "instance", null);
            var tenant = new ResourceScope(2, Tenant, ResourceScopeKind.Tenant, Tenant.TargetKey, instance.Id);
            var workspace = new ResourceScope(3, Workspace, ResourceScopeKind.Workspace, Workspace.TargetKey, tenant.Id);
            var otherTenantRef = ResourceScopeRef.Tenant(Guid.Parse("7e4466ae-17c8-4ed1-95d2-dc38d548efe2"));
            var otherTenant = new ResourceScope(4, otherTenantRef, ResourceScopeKind.Tenant, otherTenantRef.TargetKey, instance.Id);
            var other = new ResourceScope(5, OtherWorkspace, ResourceScopeKind.Workspace, OtherWorkspace.TargetKey, otherTenant.Id);
            var scopes = new Mock<IResourceScopeResolver>(MockBehavior.Strict);
            scopes.Setup(value => value.ResolveAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ResourceScopeRef scope, CancellationToken _) => scope == Tenant ? new(tenant, [instance])
                    : scope == Workspace ? new(workspace, [tenant, instance])
                    : scope == otherTenantRef ? new(otherTenant, [instance])
                    : scope == OtherWorkspace ? new(other, [otherTenant, instance])
                    : scope == ResourceScopeRef.Instance ? new(instance, []) : null);
            return scopes.Object;
        }

        private static StoredResourceAccessPolicy Grant<T>(StoredResource<T> stored, ResourceScopeRef target, bool granted) where T : Resource =>
            new(new(new(stored.Value.Uid, stored.Value.ScopeRef!.Value, stored.Value.Namespace, stored.Value.Kind),
                [new(target, granted ? [ResourceAccessAction.Use] : [ResourceAccessAction.Discover])]), "grant-etag", DateTimeOffset.UnixEpoch);
    }
}
