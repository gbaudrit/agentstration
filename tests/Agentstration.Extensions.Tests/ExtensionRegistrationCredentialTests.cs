using Agentstration.Aep.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Secrets;
using Moq;

namespace Agentstration.Extensions.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class ExtensionRegistrationCredentialTests
{
    private const string TenantIdentifier = "00000000-0000-0000-0000-000000000001";
    private static readonly Guid TenantId = new(TenantIdentifier);
    private static readonly Guid PrincipalId = new("00000000-0000-0000-0000-000000000002");
    private static ResourceScopeRef Tenant => ResourceScopeRef.Tenant(TenantId);

    [TestMethod]
    [DataRow(AepTransportAuthenticationMode.None, true, "An AEP credential requires the staticBearer authentication mode.")]
    [DataRow(AepTransportAuthenticationMode.StaticBearer, false, "The staticBearer authentication mode requires a Secret credential.")]
    [DataRow(AepTransportAuthenticationMode.StaticBearer, true,
        "Referenced secret 'default/Secret/extension-token' does not exist or is not visible from '/tenants/" + TenantIdentifier + "'.")]
    public async Task CredentialErrorsRejectRegistrationWithoutWriting(
        AepTransportAuthenticationMode mode, bool hasCredential, string expectedError)
    {
        var request = Registration(mode, hasCredential ? new ResourceReference("extension-token") : null);
        var context = new CurrentRequestContext();
        using var tenant = context.PushTenant(PrincipalId, TenantId);
        var store = new Mock<IResourceStore>(MockBehavior.Loose);
        if (hasCredential)
        {
            // The tenant has no visible Secret. Both a missing Secret and an invalid pair map to HTTP 422.
            store.Setup(s => s.GetExactAsync<SecretResource>(
                ScopedResourceAddress.Create(Tenant, ResourceNamespace.Default, SecretResourceKinds.Secret, "extension-token"),
                CancellationToken.None)).ReturnsAsync((StoredResource<SecretResource>?)null);
        }
        var service = CreateService(store.Object, context);

        var error = await Assert.ThrowsExactlyAsync<ExtensionRegistrationValidationException>(
            () => service.CreateAsync(request, CancellationToken.None));

        Assert.AreEqual(expectedError, error.Message);
        store.Verify(s => s.PutExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<ExtensionRegistrationResource>(),
            It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [TestMethod]
    [DataRow(AepTransportAuthenticationMode.None, false)]
    [DataRow(AepTransportAuthenticationMode.StaticBearer, true)]
    public async Task ValidCredentialPairIsRegisteredInTheSelectedTenant(AepTransportAuthenticationMode mode, bool hasCredential)
    {
        var credential = hasCredential ? new ResourceReference("extension-token", Tenant) : null;
        var request = Registration(mode, credential);
        var context = new CurrentRequestContext();
        using var tenant = context.PushTenant(PrincipalId, TenantId);
        var store = new Mock<IResourceStore>(MockBehavior.Loose);
        if (credential is not null)
        {
            var secret = new SecretResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SecretResourceKinds.Secret,
                Metadata = new() { Name = credential.Name },
                ScopeRef = Tenant,
                Definition = new() { DisplayName = "Extension token", Vault = new("fixture-vault"), Key = "token" }
            };
            store.Setup(s => s.GetExactAsync<SecretResource>(ScopedResourceAddress.Create(Tenant, secret.Namespace, secret.Kind, secret.Name), CancellationToken.None))
                .ReturnsAsync(new StoredResource<SecretResource>(secret, "secret-etag", DateTimeOffset.UnixEpoch));
        }
        store.Setup(s => s.ListVisibleAsync<ExtensionRegistrationResource>(Tenant, ExtensionKinds.ExtensionRegistration,
            0, It.IsAny<int>(), CancellationToken.None)).ReturnsAsync([]);
        store.Setup(s => s.GetExactAsync<ExtensionRegistrationResource>(ScopedResourceAddress.Create(Tenant, request.Namespace, request.Kind, request.Name), CancellationToken.None))
            .ReturnsAsync((StoredResource<ExtensionRegistrationResource>?)null);
        store.Setup(s => s.PutExactAsync(Tenant, It.Is<ExtensionRegistrationResource>(r => r.Name == request.Name),
                null, true, CancellationToken.None))
            .ReturnsAsync((ResourceScopeRef _, ExtensionRegistrationResource value, string? _, bool _, CancellationToken _) =>
                new StoredResource<ExtensionRegistrationResource>(value, "registration-etag", DateTimeOffset.UnixEpoch));
        var service = CreateService(store.Object, context);

        var registered = await service.CreateAsync(request, CancellationToken.None);

        Assert.AreEqual(Tenant, registered.Value.ScopeRef);
        Assert.AreEqual(mode, registered.Value.Definition.AuthenticationMode);
        Assert.AreEqual(credential, registered.Value.Definition.Credential);
        Assert.AreEqual("registration-etag", registered.ETag);
    }

    private static ExtensionRegistrationResource Registration(AepTransportAuthenticationMode mode, ResourceReference? credential) =>
        new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.ExtensionRegistration,
            Metadata = new() { Name = "registered-extension" },
            Definition = new()
            {
                DisplayName = "Extension",
                Endpoint = new("https://extension.example/aep"),
                AuthenticationMode = mode,
                Credential = credential
            }
        };

    private static ExtensionRegistrationManagementService CreateService(IResourceStore store, CurrentRequestContext context)
    {
        var scopes = new Mock<IResourceScopeResolver>(MockBehavior.Loose);
        scopes.Setup(s => s.ResolveAsync(Tenant, CancellationToken.None))
            .ReturnsAsync(new ResolvedResourceScope(new ResourceScope(1, Tenant, ResourceScopeKind.Tenant, TenantId.ToString("D"), null), []));
        var identities = new Mock<IIdentityStore>(MockBehavior.Loose).Object;
        var platform = new PlatformAuthorizationService(identities);
        var operations = new ResourceScopeOperationService(context, context, new PermissionAuthorizationService(identities, platform),
            platform, identities, scopes.Object);
        return new(store, new ResourceReferenceResolver(store, scopes.Object), operations, new AepTransportSecurityOptions());
    }
}
