using Agentstration.Resources;

namespace Agentstration.Packs.Contracts;

public sealed record PackDeploymentInventoryCursor(int InstallationOffset, int ProfileOffset);

public sealed record PackDeploymentInventoryPage(
    IReadOnlyList<PackDeploymentInventoryRow> Items, PackDeploymentInventoryCursor? Next);

/// <summary>One stable profile deployment within its Workspace Pack installation.</summary>
public sealed record PackDeploymentInventoryRow(
    Guid InstallationUid, PackIdentity Identity, ResourceScopeRef Target, PackProfileDeployment Deployment,
    PackDeploymentRelease? ActiveRelease, PackDeploymentAttemptSummary? LatestAttempt)
{
    public string? ActiveVariant { get; init; }
    public Guid? ActiveApplicationId { get; init; }
}

public sealed record PackDeploymentAttemptSummary(
    Guid ApplicationId, PackDeploymentRelease Release, PackDeploymentAttemptStatus Status,
    DateTimeOffset StartedAt, DateTimeOffset? CompletedAt)
{
    public string? Variant { get; init; }
}

public sealed record PackDeploymentInventoryDetails(
    PackDeploymentInventoryRow Deployment, IReadOnlyList<PackDeploymentNativeReference> ManagedInventory,
    IReadOnlyList<PackDeploymentNativeReference> BorrowedReferences, IReadOnlyList<PackDeploymentPartialEffect> PartialEffects)
{
    /// <summary>Scoped Bootstrap applications with a durable native removal receipt for this profile.</summary>
    public IReadOnlyList<Guid> RemovalApplicationIds { get; init; } = [];
}

public sealed record PackDeploymentNativeReference(
    ResourceScopeRef Owner, ResourceNamespace Namespace, string Kind, string Name, Guid Uid, long Generation, string? Version);

public sealed record PackDeploymentPartialEffect(PackDeploymentEffectKind Kind, PackDeploymentNativeReference Resource);
