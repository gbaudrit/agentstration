using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

internal sealed class BootstrapAepCompositionReader(AepDeclarativeCatalogueReader catalogues)
{
    internal async Task<BootstrapLoadedUnit> ReadUnitAsync(
        BootstrapCatalogUnitPin pin, ResourceScopeRef target, CancellationToken cancellationToken)
    {
        var catalogue = catalogues.OpenManifestCatalogue(Select(pin.Aep!, target));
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

    internal static IReadOnlyList<BootstrapProfileUnitRoot> ResolveProfileUnitRoots(
        IReadOnlyList<BootstrapProfileUnitRoot> declared, BootstrapAepCataloguePin release, string? indexDigest,
        IReadOnlyList<BootstrapCatalogUnitPin> explicitUnits)
    {
        var roots = new List<BootstrapProfileUnitRoot>(declared.Count);
        foreach (var root in declared)
        {
            if (root?.Pin is not { Reference.Catalog: { } catalogue } unit)
                throw new DeclarativeBootstrapException("An AEP profile unit root requires an exact catalogue reference.");
            var logical = WithoutOrigin(unit);
            if (unit == logical && indexDigest is not null && unit.IndexDigest == indexDigest
                && catalogue.Provider == $"aep.{release.Installation.ExtensionId}")
            {
                roots.Add(root with { Pin = unit with { Aep = release } });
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
        unit with { LocalInstallationUid = null, Source = null, Aep = null };

    internal static bool IsValid(BootstrapAepProfilePin pin) =>
        IsValid(pin.Catalogue) && Bounded(pin.Name, 128) && Bounded(pin.Version, 128) && Bounded(pin.Locale, 128)
        && IsDigest(pin.Digest);

    internal static bool IsValid(BootstrapAepCataloguePin? pin) =>
        pin?.Installation is { } installation && installation.InstanceId != Guid.Empty
        && Bounded(installation.ExtensionId, 256) && Bounded(installation.ExtensionVersion, 256)
        && IsValid(installation.Registration) && IsValid(installation.Enrollment)
        && Bounded(pin.Namespace, 128) && Bounded(pin.Version, 128) && IsDigest(pin.Digest);

    private static AepCatalogueSelection Select(BootstrapAepCataloguePin pin, ResourceScopeRef target)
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

    private static bool IsDigest(string? digest) =>
        digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal)
        && digest[7..].All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
