using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

using static Agentstration.Infrastructure.Provisioning.EditableParameterMaterializer;

namespace Agentstration.Infrastructure.Provisioning;

internal sealed record LocalParameterCatalogSelector(
    ResourceCatalogReference Reference,
    InstallationUid Installation,
    string IndexDigest,
    string ContentDigest,
    string CanonicalDigest);

internal sealed class LocalParameterProvisioning(
    IResourceManifestCatalog catalog,
    IInstallationIdentity installation,
    ICurrentRequestContext requestContext,
    IPlatformAuthorizationService platformAuthorization,
    EditableParameterMaterializer materializer)
{
    internal const string LocalOriginFormat = "agentstration-local-catalog-v1";

    public Task<CatalogParameterMaterialization> MaterializeAsync(
        LocalParameterCatalogSelector selector, ResourceScopeRef target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return materializer.MaterializeAsync(target, selector.ContentDigest, selector.CanonicalDigest,
            token => ResolveAsync(selector, token), cancellationToken);
    }

    public Task<ResourceIdentitySnapshot> VerifyNativeReferenceAsync(
        string fingerprint, ResourceScopeRef target, CancellationToken cancellationToken) =>
        materializer.VerifyNativeReferenceAsync(fingerprint, target, LocalOriginFormat, cancellationToken);

    private async Task<(CatalogResourceManifest Manifest, ResourceCatalogOriginEvidence Origin, string? ManifestPath)> ResolveAsync(
        LocalParameterCatalogSelector selector, CancellationToken cancellationToken)
    {
        // A Workspace Bootstrap target carries its approved actor in the request context.
        if (requestContext.AccessMode != ControlPlaneAccessMode.Workspace
            || !await platformAuthorization.IsPlatformAdministratorAsync(requestContext.Current.PrincipalId, cancellationToken))
            throw new AuthorizationDeniedException("platform/admin");

        var logical = selector.Reference;
        if (logical.Catalog.Provider != "local" || logical.Manifest.Kind != ParameterResourceKinds.Parameter
            || selector.Installation.Value == Guid.Empty)
            throw Invalid("catalog_reference_invalid", "Choose an exact local installation and Parameter catalogue entry.");

        var installed = await installation.ReadAsync(cancellationToken);
        if (installed != selector.Installation)
            throw Invalid("catalog_origin_pin_mismatch", "The selected local installation does not match the current installation.");

        var pin = new ResourceManifestCatalogPin(logical.Catalog, selector.IndexDigest);
        var resource = await catalog.GetAsync(logical, selector.IndexDigest, cancellationToken);
        if (resource.Catalog != pin || resource.Entry.Identity != logical.Manifest)
            throw Invalid("catalog_origin_pin_mismatch", "The verified local catalogue does not match the selected entry or index pin.");

        return (resource, new(LocalOriginFormat, ResourceScopeRef.Instance,
            JsonSerializer.SerializeToElement(new { installationUid = installed.Value })), null);
    }
}
