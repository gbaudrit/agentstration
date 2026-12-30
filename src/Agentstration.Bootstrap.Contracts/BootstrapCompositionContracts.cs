using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Bootstrap.Contracts;

public static class BootstrapCompositionContract
{
    public const string Format = "agentstration-bootstrap-composition-v1";
}

public sealed record BootstrapPinnedProfile(string Version, string Digest,
    string? LocalProfile = null, BootstrapSourceProfileSelection? Source = null);

public sealed record BootstrapSourceUnitPin(SourceCatalogContentSelection Selection, Guid SourceUid, string SnapshotDigest);

public sealed record BootstrapCatalogUnitPin(ResourceCatalogReference Reference, string IndexDigest, string ContentDigest,
    string CanonicalDigest, Guid? LocalInstallationUid = null, BootstrapSourceUnitPin? Source = null);

public sealed record BootstrapProfileUnitRoot(BootstrapCatalogUnitPin Pin, IReadOnlyList<ResourceManifestBindingSelection>? Bindings = null);

public sealed record BootstrapUnitBindingSelections(BootstrapCatalogUnitPin Pin, IReadOnlyList<ResourceManifestBindingSelection> Bindings);

/// <summary>Ordered immutable profile revisions and unit roots for one concrete Bootstrap target.</summary>
public sealed record BootstrapVersionedComposition(
    string Format, BootstrapProfileScope Scope, IReadOnlyList<BootstrapPinnedProfile> Profiles,
    IReadOnlyList<BootstrapCatalogUnitPin> UnitRoots, IReadOnlyList<BootstrapUnitBindingSelections>? Selections = null);

public sealed record BootstrapProfileRevisionEvidence(string Profile, string Version, string ContentDigest,
    string CompositionDigest, BootstrapSourceProvenance? Source, IReadOnlyList<BootstrapProfileUnitRoot> UnitRoots);

public sealed record BootstrapCompositionRootEvidence(ScopedResourceAddress Target, string ContentDigest,
    BootstrapCatalogUnitPin? Catalog = null, SourceCatalogProvenance? Source = null, string? ManifestPath = null,
    ResourceManifestManagementIntent? ManagementIntent = null, string? BindingDigest = null);

public sealed record BootstrapCompositionEvidence(string Format, string Digest,
    IReadOnlyList<BootstrapProfileRevisionEvidence> Profiles, IReadOnlyList<BootstrapCompositionRootEvidence> Roots);
