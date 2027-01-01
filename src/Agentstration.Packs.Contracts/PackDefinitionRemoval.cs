using System.Text.Json.Serialization;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Packs.Contracts;

public sealed record PackDefinitionRemovalReceipt(Guid ApplicationUid, string ActionKey, Guid DeploymentUid,
    Guid ProfileUid, Guid ActiveApplicationUid, string DeploymentETag, ResourceIdentitySnapshot Native)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousActionKey { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResultingDeploymentETag { get; init; }

    public bool MatchesApproval(PackDefinitionRemovalReceipt approved) =>
        (this with { ResultingDeploymentETag = null }) == approved;

    public bool MatchesDeploymentRevision(StoredResource<PackDeploymentResource> deployment)
    {
        if (PreviousActionKey is null) return deployment.ETag == DeploymentETag;
        return deployment.Value.Definition.GetRemovalReceipts().Any(receipt =>
            receipt.ApplicationUid == ApplicationUid && receipt.ActionKey == PreviousActionKey
            && receipt.DeploymentUid == DeploymentUid && receipt.ActiveApplicationUid == ActiveApplicationUid
            && receipt.DeploymentETag == DeploymentETag && receipt.ResultingDeploymentETag == deployment.ETag);
    }

    public PackDeploymentResource RemoveFrom(StoredResource<PackDeploymentResource> deployment, PackIdentity identity, string resultingETag)
    {
        var current = deployment.Value;
        var definition = current.Definition;
        if (ApplicationUid == Guid.Empty || string.IsNullOrWhiteSpace(ActionKey) || ResultingDeploymentETag is not null
            || current.Uid != DeploymentUid || current.ScopeRef != Native.ScopeRef || definition.Identity != identity
            || !MatchesDeploymentRevision(deployment) || definition.Active is not { } active || active.ApplicationId != ActiveApplicationUid
            || definition.LatestAttempt.Status == PackDeploymentAttemptStatus.Running
            || active.Profiles.SingleOrDefault(profile => profile.Deployment.Uid == ProfileUid) is not { } supplier
            || supplier.ManagedInventory.SingleOrDefault(resource => resource.Native == Native) is not { } managed)
            throw new ResourceConcurrencyException("The approved Pack inventory revision has changed.");

        var recorded = this with { ResultingDeploymentETag = resultingETag };
        return current with
        {
            Generation = checked(current.Generation + 1),
            Definition = definition with
            {
                Active = active with
                {
                    Profiles = active.Profiles.Select(profile => profile.Deployment.Uid != ProfileUid ? profile
                        : profile with { ManagedInventory = profile.ManagedInventory.Where(resource => resource != managed).ToArray() }).ToArray()
                },
                ToolCategoryRemovals = Native.Kind == "ToolCategory" ? [.. definition.ToolCategoryRemovals ?? [], recorded] : definition.ToolCategoryRemovals,
                DefinitionRemovals = Native.Kind == "ToolCategory" ? definition.DefinitionRemovals : [.. definition.DefinitionRemovals ?? [], recorded]
            }
        };
    }
}

public interface IPackDefinitionRemovalStore
{
    Task<StoredResource<PackDeploymentResource>> RecordBorrowedDefinitionAsync(PackDeploymentResource deployment,
        string expectedETag, ResourceIdentitySnapshot native, CancellationToken cancellationToken);

    Task CommitDefinitionRemovalAsync(PackIdentity identity, PackDefinitionRemovalReceipt receipt,
        ResourceGovernance expectedGovernance, Func<IDisposable> enterDeploymentAuthority, CancellationToken cancellationToken);
}

public sealed class PackDefinitionInUseException()
    : Exception("The Pack definition is still in use or has a retained publication.");
