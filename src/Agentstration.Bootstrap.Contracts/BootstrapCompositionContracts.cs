using System.Text.Json.Serialization;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Bootstrap.Contracts;

public static class BootstrapCompositionContract
{
    public const string Format = "agentstration-bootstrap-composition-v1";
}

public sealed record BootstrapPinnedProfile(string Version, string Digest,
    string? LocalProfile = null, BootstrapSourceProfileSelection? Source = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackProfilePin? Pack { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Variant { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapAepProfilePin? Aep { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapProvisionalAepProfilePin? ProvisionalAep { get; init; }
}

public sealed record BootstrapPackBuildOrigin(ResourceScopeRef Owner, Guid ProjectUid, Guid BuildUid);

public sealed record BootstrapPackImportOrigin(Guid CatalogueUid);

public sealed record BootstrapPackProfilePin(PackProfileSelection Selection, BootstrapPackBuildOrigin? Build = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackImportOrigin? Imported { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapBundledPackOrigin? Bundle { get; init; }
}

public sealed record BootstrapBundledPackOrigin(string Profile, string Version, string Digest, string Declaration,
    BootstrapSourceProfileSelection? Source = null, Guid? SourceUid = null, string? SnapshotDigest = null);

[JsonConverter(typeof(JsonStringEnumConverter<BootstrapPackDistributionIntent>))]
public enum BootstrapPackDistributionIntent
{
    [JsonStringEnumMemberName("packDeployment")] PackDeployment
}

public sealed record BootstrapSourceUnitPin(SourceCatalogContentSelection Selection, Guid SourceUid, string SnapshotDigest);

public sealed record BootstrapCatalogUnitPin(ResourceCatalogReference Reference, string IndexDigest, string ContentDigest,
    string CanonicalDigest, Guid? LocalInstallationUid = null, BootstrapSourceUnitPin? Source = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapAepCataloguePin? Aep { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapProvisionalAepCataloguePin? ProvisionalAep { get; init; }
}

public sealed record BootstrapProfileUnitRoot(BootstrapCatalogUnitPin Pin, IReadOnlyList<ResourceManifestBindingSelection>? Bindings = null);

public sealed record BootstrapUnitBindingSelections(BootstrapCatalogUnitPin Pin, IReadOnlyList<ResourceManifestBindingSelection> Bindings);

/// <summary>Ordered immutable profile revisions and unit roots for one concrete Bootstrap target.</summary>
public sealed record BootstrapVersionedComposition(
    string Format, BootstrapProfileScope Scope, IReadOnlyList<BootstrapPinnedProfile> Profiles,
    IReadOnlyList<BootstrapCatalogUnitPin> UnitRoots, IReadOnlyList<BootstrapUnitBindingSelections>? Selections = null)
{
    /// <summary>Exact pins eligible to supply missing dependencies without becoming roots.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BootstrapCatalogUnitPin>? DependencyCandidates { get; init; }
}

public sealed record BootstrapProfileRevisionEvidence(string Profile, string Version, string ContentDigest,
    string CompositionDigest, BootstrapSourceProvenance? Source, IReadOnlyList<BootstrapProfileUnitRoot> UnitRoots)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackProfilePin? Pack { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapPackDistributionIntent? PackIntent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapAepProfileEvidence? Aep { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapProvisionalAepProfileEvidence? ProvisionalAep { get; init; }
}

public sealed record BootstrapCompositionRootEvidence(ScopedResourceAddress Target, string ContentDigest,
    BootstrapCatalogUnitPin? Catalog = null, SourceCatalogProvenance? Source = null, string? ManifestPath = null,
    ResourceManifestManagementIntent? ManagementIntent = null, string? BindingDigest = null);

public sealed record BootstrapCompositionEvidence(string Format, string Digest,
    IReadOnlyList<BootstrapProfileRevisionEvidence> Profiles, IReadOnlyList<BootstrapCompositionRootEvidence> Roots)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapCompositionDependencyEvidence? Dependencies { get; init; }
}

public sealed record BootstrapCompositionDependencyEvidence(bool IsComplete, IReadOnlyList<ScopedResourceAddress> Order,
    IReadOnlyList<BootstrapCompositionRootEvidence> Discovered, IReadOnlyList<BootstrapCompositionDependencyEdge> Edges,
    IReadOnlyList<BootstrapCompositionDependencyIssue> Issues, IReadOnlyList<IReadOnlyList<string>> Cycles);

public sealed record BootstrapCompositionDependencyEdge(ScopedResourceAddress Consumer, string Requirement,
    string TargetId, string State, bool OrdersApplication, BootstrapCompositionDependencyRevision? Revision = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScopedResourceAddress? TargetAddress { get; init; }
}

public sealed record BootstrapCompositionDependencyRevision(Guid Uid, long? Generation, string? ETag, string? Version);

public sealed record BootstrapCompositionDependencyIssue(ScopedResourceAddress Resource, string Requirement,
    string SourceField, string TargetKind, string Code);
