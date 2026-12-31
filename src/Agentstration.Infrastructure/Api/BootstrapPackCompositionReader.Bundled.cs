using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

internal sealed partial class BootstrapPackCompositionReader
{
    internal async Task<LoadedBootstrapProfile> ExpandBundledPackAsync(BootstrapPinnedProfile parent,
        LoadedBootstrapProfile profile, BootstrapResourceSource declaration, long remainingBytes, CancellationToken cancellationToken)
    {
        if (parent.Pack is not null || parent.Aep is not null || (parent.LocalProfile is null) == (parent.Source is null)
            || profile.Summary.Scope != BootstrapProfileScope.Workspace)
            throw Invalid("A bundled Pack requires an exact local or Source Workspace profile.");

        var origin = new BootstrapBundledPackOrigin(profile.Summary.Name, parent.Version, parent.Digest, declaration.Location,
            parent.Source, profile.CompositionRevision?.Source?.SourceUid, profile.CompositionRevision?.Source?.SnapshotDigest);
        try
        {
            var (archive, definition) = await OpenBundleAsync(profile, declaration, cancellationToken);
            await using var bytes = new MemoryStream(archive.Content.ToArray(), writable: false);
            var view = await packs.BrowseAsync(bytes, cancellationToken);
            if (view.Index.Profiles is not [var fixedProfile])
                throw Invalid("A bundled PackInstallation requires exactly one verified profile. Select the desired Pack profiles explicitly.");

            var selection = new PackProfileSelection(new(view.Index.Identity, view.Index.Version, view.Index.ArchiveDigest),
                fixedProfile.Identity, fixedProfile.Descriptor.Path);
            bytes.Position = 0;
            var selected = await packs.GetAsync(bytes, selection, cancellationToken);
            selected = await BindBundleAsync(archive, definition, selected, cancellationToken);
            var loaded = LoadVerifiedProfile(selected, remainingBytes, cancellationToken);
            if (loaded.Summary.Scope != BootstrapProfileScope.Workspace)
                throw Invalid("A bundled PackInstallation requires a Workspace Pack profile.");

            var pack = new BootstrapPackProfilePin(selection) { Bundle = origin };
            var revision = new BootstrapProfileRevisionEvidence(loaded.Summary.Name, loaded.Summary.Version, loaded.Summary.Digest,
                ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(new { Parent = origin, Pack = selection })),
                profile.CompositionRevision?.Source, loaded.Summary.UnitRoots ?? [])
            {
                Pack = pack,
                PackIntent = BootstrapPackDistributionIntent.PackDeployment
            };
            return loaded with { CompositionRevision = revision };
        }
        catch (PackValidationException exception)
        {
            throw new DeclarativeBootstrapException($"A bundled Pack failed verification ({exception.Code}).", exception);
        }
    }

    private async Task<ResolvedPackProfile> ReopenBundledPackAsync(PackProfileSelection selection, BootstrapBundledPackOrigin origin,
        ResourceScopeRef target, long remainingBytes, CancellationToken cancellationToken)
    {
        if (target.Kind is not (ResourceScopeKind.Workspace or ResourceScopeKind.Tenant))
            throw Invalid("A bundled Pack requires an exact Workspace or its prospective Tenant.");

        if (origin.Source is { } source)
        {
            if (bundledSources is null || !await scopeAccess.IsSameOrDescendantAsync(source.ScopeRef, target, cancellationToken))
                throw Invalid("The bundled Source must belong to the Bootstrap target or one of its ancestors.");
            await using var retained = await bundledSources.LoadAsync(source, cancellationToken, remainingBytes);
            if (retained.SourceProvenance is not { } provenance || provenance.SourceUid != origin.SourceUid
                || provenance.SnapshotDigest != origin.SnapshotDigest)
                throw Invalid("The bundled Source no longer matches the approved snapshot.");
            return await SelectBundleAsync(retained.Profiles.Single());
        }

        if (bundledProfiles is null || origin.SourceUid is not null || origin.SnapshotDigest is not null)
            throw Invalid("The exact local Bootstrap Pack bundle is unavailable.");
        return await SelectBundleAsync(await bundledProfiles.LoadPinnedAsync(origin.Profile, remainingBytes, cancellationToken));

        async Task<ResolvedPackProfile> SelectBundleAsync(LoadedBootstrapProfile parent)
        {
            if (parent.Summary.Name != origin.Profile || parent.Summary.Version != origin.Version
                || parent.Summary.Digest != origin.Digest || parent.Summary.Scope != BootstrapProfileScope.Workspace)
                throw Invalid("The bundled Pack no longer matches the approved Bootstrap profile.");
            var declaration = parent.Resources.SingleOrDefault(resource => resource.Location == origin.Declaration
                && resource.Resource.Kind == PackBootstrapKinds.PackInstallation)
                ?? throw Invalid("The approved PackInstallation declaration is unavailable.");
            var (archive, definition) = await OpenBundleAsync(parent, declaration, cancellationToken);
            await using var bytes = new MemoryStream(archive.Content.ToArray(), writable: false);
            var selected = await packs.GetAsync(bytes, selection, cancellationToken);
            return await BindBundleAsync(archive, definition, selected, cancellationToken);
        }
    }

    private async Task<(PackArchive Archive, PackInstallationBootstrapDefinition Definition)> OpenBundleAsync(
        LoadedBootstrapProfile parent, BootstrapResourceSource declaration, CancellationToken cancellationToken)
    {
        if (bundledArchiveReader is null || string.IsNullOrEmpty(parent.DirectoryPath))
            throw Invalid("Reading the exact Bootstrap Pack archive is unavailable.");
        try
        {
            return await PackInstallationBootstrapResourceHandler.ReadArchiveAsync(bundledArchiveReader, declaration.Resource,
                new(parent.Summary.Name, parent.DirectoryPath, parent.Summary.Scope), cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException or IOException)
        {
            throw new DeclarativeBootstrapException("The selected Bootstrap Pack archive could not be read.", exception);
        }
    }

    private async Task<ResolvedPackProfile> BindBundleAsync(PackArchive archive, PackInstallationBootstrapDefinition definition,
        ResolvedPackProfile selected, CancellationToken cancellationToken)
    {
        if (archive.ProfileIndex is not null)
        {
            if (definition.Bindings.Count > 0)
                throw Invalid("Select exact Bootstrap bindings for a bundled indexed Pack profile.");
            return selected;
        }
        if (definition.Bindings.Count == 0 && archive.Manifest.Definition.Bindings.Count == 0)
            return selected;

        var resolved = await (legacyPackManagement ?? throw Invalid("Resolving bundled Pack bindings is unavailable."))
            .BindLegacyProfileAsync(archive, definition.Bindings, cancellationToken);
        return selected with
        {
            Content = selected.Content with { Resources = resolved },
            LegacyDefinition = selected.LegacyDefinition! with { Bindings = [] }
        };
    }
}
