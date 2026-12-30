using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Provisioning;

internal sealed record LocalResourceCatalogSelector(
    ResourceCatalogReference Reference,
    InstallationUid Installation,
    string IndexDigest,
    string ContentDigest,
    string CanonicalDigest);

internal sealed class LocalCatalogReader(
    IResourceManifestCatalog catalog,
    IInstallationIdentity installation,
    ICurrentRequestContext requestContext,
    IPlatformAuthorizationService platformAuthorization)
{
    public Task<CatalogResourceManifest> ReadAsync(LocalResourceCatalogSelector selector, string kind,
        CancellationToken cancellationToken) => ReadCoreAsync(selector, kind,
        requestContext.AccessMode == ControlPlaneAccessMode.Workspace, cancellationToken);

    internal Task<CatalogResourceManifest> ReadForWorkspacePlanAsync(LocalResourceCatalogSelector selector, string kind,
        ResourceScopeRef tenant, CancellationToken cancellationToken) => ReadCoreAsync(selector, kind,
        requestContext.AccessMode == ControlPlaneAccessMode.Tenant && ResourceScopeRef.Tenant(requestContext.Current.TenantId) == tenant,
        cancellationToken);

    private async Task<CatalogResourceManifest> ReadCoreAsync(LocalResourceCatalogSelector selector, string kind,
        bool hasExactContext, CancellationToken cancellationToken)
    {
        if (!hasExactContext || !await platformAuthorization.IsPlatformAdministratorAsync(requestContext.Current.PrincipalId, cancellationToken))
            throw new AuthorizationDeniedException("platform/admin");

        var logical = selector.Reference;
        if (logical.Catalog.Provider != "local" || logical.Manifest.Kind != kind || selector.Installation.Value == Guid.Empty)
            throw new ResourceValidationException([new("catalog_reference_invalid", "Choose an exact local installation and catalogue entry of the required kind.")]);

        if (await installation.ReadAsync(cancellationToken) != selector.Installation)
            throw new ResourceValidationException([new("catalog_origin_pin_mismatch", "The selected local installation does not match the current installation.")]);

        var pin = new ResourceManifestCatalogPin(logical.Catalog, selector.IndexDigest);
        var manifest = await catalog.GetAsync(logical, selector.IndexDigest, cancellationToken);
        if (manifest.Catalog != pin || manifest.Entry.Identity != logical.Manifest)
            throw new ResourceValidationException([new("catalog_origin_pin_mismatch", "The verified local catalogue does not match the selected entry or index pin.")]);
        if (manifest.Entry.ContentDigest != selector.ContentDigest || manifest.Entry.CanonicalDigest != selector.CanonicalDigest
            || manifest.CanonicalFormat != ResourceManifestCatalogContract.CanonicalFormat)
            throw new ResourceValidationException([new("catalog_content_pin_mismatch", "The verified manifest digests do not match the selected entry.")]);
        return manifest;
    }
}
