using System.Text.Json.Serialization;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Packs.Contracts;

/// <summary>One verified Pack release. Archive SHA-256 uses the Pack artifact store's lowercase hexadecimal form.</summary>
public sealed record PackDeploymentRelease(string Version, string ArchiveSha256);

/// <summary>The full enabled profile set and exact release from one approved Bootstrap application.</summary>
public sealed record PackDeploymentAdmission(Guid ApplicationId, PackDeploymentRelease Release, IReadOnlyList<string> EnabledProfiles)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Variant { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackDeploymentVariantTransition? VariantTransition { get; init; }
}

public sealed record PackProfileDeployment(Guid Uid, string Profile);

public sealed record PackDeployedResource(ResourceIdentitySnapshot Native, string? MaterializationFingerprint = null);

[JsonConverter(typeof(JsonStringEnumConverter<PackDeploymentEffectKind>))]
public enum PackDeploymentEffectKind
{
    [JsonStringEnumMemberName("managed")] Managed,
    [JsonStringEnumMemberName("borrowed")] Borrowed
}

/// <summary>An exact native result from an approved action, or a reference it borrowed.</summary>
public sealed record PackDeploymentEffect(Guid EffectId, Guid ProfileDeploymentUid, PackDeploymentEffectKind Kind, PackDeployedResource Resource);

public sealed record PackDeploymentVariantTransition(Guid PreviousApplicationId, IReadOnlyList<PackDeploymentVariantEffect> Effects)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ResourceIdentitySnapshot>? SupersededModelDependencies { get; init; }
}

public sealed record PackDeploymentVariantEffect(Guid ProfileDeploymentUid, PackDeploymentEffectKind Kind, ScopedResourceAddress Target,
    ResourceIdentitySnapshot? Previous, ScopedResourceAddress? DeclaredModel = null, ResourceIdentitySnapshot? Borrowed = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScopedResourceAddress? ProducerProjection { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<PackDeploymentAttemptStatus>))]
public enum PackDeploymentAttemptStatus
{
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("succeeded")] Succeeded,
    [JsonStringEnumMemberName("failed")] Failed
}

public sealed record PackDeploymentAttempt(
    Guid ApplicationId, PackDeploymentRelease Release, IReadOnlyList<PackProfileDeployment> Profiles, DateTimeOffset StartedAt,
    PackDeploymentAttemptStatus Status, DateTimeOffset? CompletedAt, IReadOnlyList<PackDeploymentEffect> Effects)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Variant { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackDeploymentVariantTransition? VariantTransition { get; init; }
}

public sealed record PackProfileDeploymentInventory(
    PackProfileDeployment Deployment, IReadOnlyList<PackDeployedResource> ManagedInventory, IReadOnlyList<PackDeployedResource> BorrowedReferences);

public sealed record PackDeploymentActivation(
    Guid ApplicationId, PackDeploymentRelease Release, DateTimeOffset ActivatedAt, IReadOnlyList<PackProfileDeploymentInventory> Profiles)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Variant { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PackDeploymentVariantModelBinding>? VariantModels { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PackDeploymentVariantModelBinding>? HistoricalVariantModels { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PackDeployedResource>? HistoricalVariantModelDependencies { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DerivedEffectsApplicationId { get; init; }

    public bool RequiresVariantReconfiguration(string? requestedVariant) => Variant != requestedVariant;
}

public sealed record PackDeploymentVariantModelBinding(ScopedResourceAddress Declared, ResourceIdentitySnapshot Selected);

public sealed record PackDeploymentProperties(
    PackIdentity Identity, IReadOnlyList<PackProfileDeployment> ProfileDeployments, PackDeploymentActivation? Active, PackDeploymentAttempt LatestAttempt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PackDefinitionRemovalReceipt>? ToolCategoryRemovals { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PackDefinitionRemovalReceipt>? DefinitionRemovals { get; init; }

    public IEnumerable<PackDefinitionRemovalReceipt> GetRemovalReceipts() =>
        (ToolCategoryRemovals ?? []).Concat(DefinitionRemovals ?? []);

    public bool Borrows(ScopedResourceAddress address) =>
        Active?.Profiles.SelectMany(profile => profile.BorrowedReferences).Any(reference => At(reference.Native, address)) == true
        || Active?.HistoricalVariantModelDependencies?.Any(reference => At(reference.Native, address)) == true
        || LatestAttempt.Effects.Any(effect => effect.Kind == PackDeploymentEffectKind.Borrowed && At(effect.Resource.Native, address));

    private static bool At(ResourceIdentitySnapshot native, ScopedResourceAddress address) => native.ScopeRef == address.ScopeRef
        && native.Namespace == address.Namespace && native.Kind == address.Kind && native.Name == address.Name;
}

/// <summary>A Workspace-owned deployment record. Pack archive availability has a separate lifecycle.</summary>
public sealed record PackDeploymentResource : Resource
{
    public const string ResourceKind = "PackDeployment";
    public required PackDeploymentProperties Definition { get; init; }
}
