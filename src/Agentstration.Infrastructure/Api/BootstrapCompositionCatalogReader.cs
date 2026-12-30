using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Web.Hosting;

internal sealed record BootstrapLoadedUnit(CatalogResourceManifest Manifest, SourceCatalogProvenance? Source = null);

internal sealed class BootstrapCompositionCatalogReader(
    LocalCatalogReader local, SourceResourceManifestCatalog sources, DescendantResourceUseAuthorizer scopeAccess,
    BootstrapAepCompositionReader? aep = null)
{
    public async Task<BootstrapLoadedUnit> ReadAsync(
        BootstrapCatalogUnitPin pin, ResourceScopeRef target, CancellationToken cancellationToken)
    {
        if (pin.Aep is not null)
            return await (aep ?? throw new DeclarativeBootstrapException("AEP unit selection is unavailable."))
                .ReadUnitAsync(pin, target, cancellationToken);
        if (pin.Source is null)
        {
            var manifest = await local.ReadAsync(new(pin.Reference, new(pin.LocalInstallationUid!.Value), pin.IndexDigest,
                pin.ContentDigest, pin.CanonicalDigest), pin.Reference.Manifest.Kind, cancellationToken);
            return new(manifest);
        }

        var source = pin.Source;
        var request = source.Selection;
        if (!await scopeAccess.IsSameOrDescendantAsync(request.ScopeRef, target, cancellationToken))
            throw new DeclarativeBootstrapException("The selected Source must belong to the Bootstrap target or one of its ancestors.");
        var unit = await sources.GetAsync(request, pin.Reference, pin.IndexDigest, cancellationToken);
        var origin = unit.Provenance;
        if (origin.SourceUid != source.SourceUid
            || origin.SourceVersionUid != request.SourceVersionUid || origin.SnapshotUid != request.SnapshotUid
            || origin.SnapshotDigest != source.SnapshotDigest || origin.Channel != request.Channel
            || origin.CatalogKind != request.CatalogKind || origin.CatalogName != request.CatalogName)
            throw new DeclarativeBootstrapException("The selected Source installation or snapshot differs from the verified unit origin.");
        return new(unit.Resource, origin);
    }
}
