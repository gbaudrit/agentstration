using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

internal sealed class BootstrapAepCompositionReader(AepDeclarativeCatalogueReader catalogues,
    ICurrentRequestContext? current = null, DescendantResourceUseAuthorizer? targetAccess = null)
{
    internal async Task<BootstrapLoadedUnit> ReadUnitAsync(
        BootstrapCatalogUnitPin pin, ResourceScopeRef target, CancellationToken cancellationToken)
    {
        var catalogue = pin.ProvisionalAep is { } provisional
            ? catalogues.OpenProvisionalManifestCatalogue(await AuthorizedContextAsync(provisional, target, cancellationToken), Select(provisional))
            : catalogues.OpenManifestCatalogue(Select(pin.Aep!, target));
        return new(await catalogue.GetAsync(pin.Reference, pin.IndexDigest, cancellationToken));
    }

    internal async Task<(LoadedBootstrapProfile Native, BootstrapAepProfileEvidence Evidence, string? ManifestIndexDigest)> ReadProfileAsync(
        BootstrapAepProfilePin pin, ResourceScopeRef target, long remainingBytes, CancellationToken cancellationToken)
    {
        var (publication, native, indexDigest) = await catalogues.ReadProfileSnapshotAsync(Select(pin.Catalogue, target),
            new(pin.Name, pin.Version, pin.Locale, pin.Digest), remainingBytes, cancellationToken);
        var files = publication.Pin.Files.OrderBy(file => file.Path, StringComparer.Ordinal)
            .Select(file => new BootstrapAepFileEvidence(file.Path, file.Length, file.Digest)).ToArray();
        return (native, new(pin, files), indexDigest);
    }

    internal async Task<(LoadedBootstrapProfile Native, BootstrapProvisionalAepProfileEvidence Evidence, string? ManifestIndexDigest)> ReadProfileAsync(
        BootstrapProvisionalAepProfilePin pin, ResourceScopeRef target, long remainingBytes, CancellationToken cancellationToken)
    {
        var context = await AuthorizedContextAsync(pin.Catalogue, target, cancellationToken);
        var (_, native, files, indexDigest) = await catalogues.ReadProvisionalProfileSnapshotAsync(context, Select(pin.Catalogue),
            new(pin.Name, pin.Version, pin.Locale, pin.Digest), remainingBytes, cancellationToken);
        var proof = files.OrderBy(file => file.Pin.Path, StringComparer.Ordinal)
            .Select(file => new BootstrapAepFileEvidence(file.Pin.Path, file.Pin.Length, file.Pin.Digest)).ToArray();
        return (native, new(pin, proof), indexDigest);
    }

    private async Task<RequestContext> AuthorizedContextAsync(BootstrapProvisionalAepCataloguePin pin, ResourceScopeRef target,
        CancellationToken cancellationToken)
    {
        if (current is null || current.AccessMode is ControlPlaneAccessMode.System or ControlPlaneAccessMode.Unavailable || targetAccess is null
            || !await targetAccess.IsSameOrDescendantAsync(pin.Installation.TargetScope, target, cancellationToken))
            throw new DeclarativeBootstrapException("bootstrap_provisional_aep_scope_unavailable");
        return current.Current;
    }

    internal static AepProvisionalCatalogueSelection Select(BootstrapProvisionalAepCataloguePin pin) =>
        new(pin.Installation, pin.Namespace, pin.Version, pin.Digest);

    internal static IReadOnlyList<BootstrapProfileUnitRoot> ResolveProfileUnitRoots(
        IReadOnlyList<BootstrapProfileUnitRoot> declared, BootstrapAepCataloguePin release, string? indexDigest,
        IReadOnlyList<BootstrapCatalogUnitPin> explicitUnits) =>
        ResolveProfileUnitRoots(declared, release.Installation.ExtensionId, indexDigest, explicitUnits, unit => unit with { Aep = release });

    internal static IReadOnlyList<BootstrapProfileUnitRoot> ResolveProfileUnitRoots(
        IReadOnlyList<BootstrapProfileUnitRoot> declared, BootstrapProvisionalAepCataloguePin release, string? indexDigest,
        IReadOnlyList<BootstrapCatalogUnitPin> explicitUnits) =>
        ResolveProfileUnitRoots(declared, release.Installation.ExtensionId, indexDigest, explicitUnits, unit => unit with { ProvisionalAep = release });

    private static IReadOnlyList<BootstrapProfileUnitRoot> ResolveProfileUnitRoots(
        IReadOnlyList<BootstrapProfileUnitRoot> declared, string extensionId, string? indexDigest,
        IReadOnlyList<BootstrapCatalogUnitPin> explicitUnits, Func<BootstrapCatalogUnitPin, BootstrapCatalogUnitPin> useRelease)
    {
        var roots = new List<BootstrapProfileUnitRoot>(declared.Count);
        foreach (var root in declared)
        {
            if (root?.Pin is not { Reference.Catalog: { } catalogue } unit)
                throw new DeclarativeBootstrapException("An AEP profile unit root requires an exact catalogue reference.");
            var logical = WithoutOrigin(unit);
            if (unit == logical && indexDigest is not null && unit.IndexDigest == indexDigest
                && catalogue.Provider == $"aep.{extensionId}")
            {
                roots.Add(root with { Pin = useRelease(unit) });
                continue;
            }
            var supplied = explicitUnits.Where(candidate => candidate is not null
                    && (unit == logical ? WithoutOrigin(candidate) == logical : candidate == unit))
                .Distinct().Take(2).ToArray();
            if (supplied is not [var exact])
                throw new DeclarativeBootstrapException("An AEP profile unit outside its verified release requires one explicit matching composition unit.");
            roots.Add(root with { Pin = exact });
        }
        return roots.AsReadOnly();
    }

    private static BootstrapCatalogUnitPin WithoutOrigin(BootstrapCatalogUnitPin unit) =>
        unit with { LocalInstallationUid = null, Source = null, Aep = null, ProvisionalAep = null };

    internal static bool IsValid(BootstrapProvisionalAepProfilePin pin) =>
        IsValid(pin.Catalogue) && Bounded(pin.Name, 128) && Bounded(pin.Version, 128) && Bounded(pin.Locale, 128) && IsDigest(pin.Digest);

    internal static bool IsValid(BootstrapProvisionalAepCataloguePin? pin) =>
        pin?.Installation is { } installation && installation.StageId != Guid.Empty && installation.RequestId != Guid.Empty
        && installation.EnrollmentUid != Guid.Empty && installation.EnrollmentGeneration > 0 && Bounded(installation.EnrollmentETag, 128)
        && Bounded(installation.ExtensionId, 256) && Bounded(installation.ExtensionVersion, 256)
        && Bounded(pin.Namespace, 128) && Bounded(pin.Version, 128) && IsDigest(pin.Digest);

    internal static bool IsValid(BootstrapAepProfilePin pin) =>
        IsValid(pin.Catalogue) && Bounded(pin.Name, 128) && Bounded(pin.Version, 128) && Bounded(pin.Locale, 128)
        && IsDigest(pin.Digest);

    internal static bool IsValid(BootstrapAepCataloguePin? pin) =>
        pin?.Installation is { } installation && installation.InstanceId != Guid.Empty
        && Bounded(installation.ExtensionId, 256) && Bounded(installation.ExtensionVersion, 256)
        && IsValid(installation.Registration) && IsValid(installation.Enrollment)
        && Bounded(pin.Namespace, 128) && Bounded(pin.Version, 128) && IsDigest(pin.Digest);

    internal static AepCatalogueSelection Select(BootstrapAepCataloguePin pin, ResourceScopeRef target)
    {
        var installation = pin.Installation;
        return new(new(target, installation.ExtensionId, installation.ExtensionVersion, installation.InstanceId,
            installation.Registration.Uid, installation.Registration.Generation, installation.Registration.ETag,
            installation.Enrollment.Uid, installation.Enrollment.Generation, installation.Enrollment.ETag),
            pin.Namespace, pin.Version, pin.Digest);
    }

    private static bool IsValid(BootstrapAepResourceRevision? revision) =>
        revision is { Generation: > 0 } && revision.Uid != Guid.Empty && Bounded(revision.ETag, 128);

    private static bool Bounded(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && value == value.Trim() && !value.Any(char.IsControl);

    internal static bool IsDigest(string? digest) =>
        digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal)
        && digest[7..].All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
