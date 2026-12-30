using System.Text.Json;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources;

using static Agentstration.Infrastructure.Provisioning.EditableParameterMaterializer;

namespace Agentstration.Infrastructure.Provisioning;

internal sealed record SourceParameterCatalogSelector(
    ResourceCatalogReference Reference,
    SourceCatalogContentSelection Selection,
    Guid SourceUid,
    string SnapshotDigest,
    string IndexDigest,
    string ContentDigest,
    string CanonicalDigest);

internal sealed class SourceParameterProvisioning(
    SourceResourceManifestCatalog sources,
    DescendantResourceUseAuthorizer scopeAccess,
    EditableParameterMaterializer materializer)
{
    internal const string SourceOriginFormat = "agentstration-source-snapshot-v1";

    public Task<CatalogParameterMaterialization> MaterializeAsync(
        SourceParameterCatalogSelector selector, ResourceScopeRef target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return materializer.MaterializeAsync(target, selector.ContentDigest, selector.CanonicalDigest,
            token => ResolveAsync(selector, target, token), cancellationToken);
    }

    public Task<ResourceIdentitySnapshot> VerifyNativeReferenceAsync(
        string fingerprint, ResourceScopeRef target, CancellationToken cancellationToken) =>
        materializer.VerifyNativeReferenceAsync(fingerprint, target, SourceOriginFormat, cancellationToken);

    private async Task<(CatalogResourceManifest Manifest, ResourceCatalogOriginEvidence Origin, string? ManifestPath)> ResolveAsync(
        SourceParameterCatalogSelector selector, ResourceScopeRef target, CancellationToken cancellationToken)
    {
        var request = selector.Selection;
        var logical = selector.Reference;
        if (logical.Manifest.Kind != ParameterResourceKinds.Parameter || request.CatalogKind != SourceCatalogKinds.ResourceManifest
            || logical.Catalog.Name != request.CatalogName || selector.SourceUid == Guid.Empty || request.ScopeRef == default
            || request.SourceVersionUid == Guid.Empty || request.SnapshotUid == Guid.Empty)
            throw Invalid("catalog_reference_invalid", "Choose an exact Source, version, Channel, snapshot and Parameter catalogue entry.");
        if (!await scopeAccess.IsSameOrDescendantAsync(request.ScopeRef, target, cancellationToken))
            throw Invalid("catalog_origin_outside_workspace", "The Source must belong to the target Workspace or one of its ancestors.");

        var manifest = await sources.GetAsync(request, logical, selector.IndexDigest, cancellationToken);
        var origin = manifest.Provenance;
        var resource = manifest.Resource;
        if (origin.SourceUid != selector.SourceUid || origin.SourceVersionUid != request.SourceVersionUid
            || origin.Channel != request.Channel || origin.SnapshotUid != request.SnapshotUid
            || origin.SnapshotDigest != selector.SnapshotDigest || origin.CatalogKind != request.CatalogKind
            || origin.CatalogName != request.CatalogName || resource.Catalog.Identity != logical.Catalog)
            throw Invalid("catalog_origin_pin_mismatch", "The selected Source installation, snapshot or catalogue does not match the verified origin.");
        return (resource, new(SourceOriginFormat, request.ScopeRef, JsonSerializer.SerializeToElement(origin, JsonSerializerOptions.Web)),
            resource.Entry.Path);
    }
}
