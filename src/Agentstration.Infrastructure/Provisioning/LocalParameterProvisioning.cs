using System.Text.Json;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Provisioning;

internal sealed class LocalParameterProvisioning(LocalCatalogReader catalog, EditableParameterMaterializer materializer)
{
    internal const string LocalOriginFormat = "agentstration-local-catalog-v1";

    public Task<CatalogParameterMaterialization> MaterializeAsync(
        LocalResourceCatalogSelector selector, ResourceScopeRef target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return materializer.MaterializeAsync(target, selector.ContentDigest, selector.CanonicalDigest, async token =>
        {
            var manifest = await catalog.ReadAsync(selector, ParameterResourceKinds.Parameter, token);
            return (manifest, new(LocalOriginFormat, ResourceScopeRef.Instance,
                JsonSerializer.SerializeToElement(new { installationUid = selector.Installation.Value })), null);
        }, cancellationToken);
    }

    public Task<ResourceIdentitySnapshot> VerifyNativeReferenceAsync(
        string fingerprint, ResourceScopeRef target, CancellationToken cancellationToken) =>
        materializer.VerifyNativeReferenceAsync(fingerprint, target, LocalOriginFormat, cancellationToken);
}
