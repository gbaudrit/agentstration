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
    public Task<BootstrapLoadedUnit> ReadAsync(BootstrapCatalogUnitPin pin, ResourceScopeRef target, CancellationToken cancellationToken) =>
        ReadAsync(pin, target, prospectiveWorkspace: false, cancellationToken);

    public Task<BootstrapLoadedUnit> ReadForWorkspacePlanAsync(BootstrapCatalogUnitPin pin, ResourceScopeRef tenant,
        CancellationToken cancellationToken) => ReadAsync(pin, tenant, prospectiveWorkspace: true, cancellationToken);

    private async Task<BootstrapLoadedUnit> ReadAsync(BootstrapCatalogUnitPin pin, ResourceScopeRef target,
        bool prospectiveWorkspace, CancellationToken cancellationToken)
    {
        if (pin.Aep is not null)
            return await (aep ?? throw new DeclarativeBootstrapException("AEP unit selection is unavailable."))
                .ReadUnitAsync(pin, target, cancellationToken);
        if (pin.Source is null)
        {
            var selector = new LocalResourceCatalogSelector(pin.Reference, new(pin.LocalInstallationUid!.Value), pin.IndexDigest,
                pin.ContentDigest, pin.CanonicalDigest);
            var manifest = prospectiveWorkspace
                ? await local.ReadForWorkspacePlanAsync(selector, pin.Reference.Manifest.Kind, target, cancellationToken)
                : await local.ReadAsync(selector, pin.Reference.Manifest.Kind, cancellationToken);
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
