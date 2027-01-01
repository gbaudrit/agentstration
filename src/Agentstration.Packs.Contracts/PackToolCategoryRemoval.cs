using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Packs.Contracts;

public sealed record PackToolCategoryRemovalReceipt(Guid ApplicationUid, string ActionKey, Guid DeploymentUid,
    Guid ProfileUid, Guid ActiveApplicationUid, string DeploymentETag, ResourceIdentitySnapshot Native)
{
    public PackDeploymentResource RemoveFrom(StoredResource<PackDeploymentResource> deployment, PackIdentity identity)
    {
        var current = deployment.Value;
        var definition = current.Definition;
        if (ApplicationUid == Guid.Empty || string.IsNullOrWhiteSpace(ActionKey)
            || current.Uid != DeploymentUid || current.ScopeRef != Native.ScopeRef || definition.Identity != identity
            || deployment.ETag != DeploymentETag || definition.Active is not { } active || active.ApplicationId != ActiveApplicationUid
            || definition.LatestAttempt.Status == PackDeploymentAttemptStatus.Running
            || active.Profiles.SingleOrDefault(profile => profile.Deployment.Uid == ProfileUid) is not { } supplier
            || supplier.ManagedInventory.SingleOrDefault(resource => resource.Native == Native) is not { } managed)
            throw new ResourceConcurrencyException("The approved Pack inventory revision has changed.");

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
                ToolCategoryRemovals = [.. definition.ToolCategoryRemovals ?? [], this]
            }
        };
    }
}

public interface IPackToolCategoryRemovalStore
{
    Task CommitToolCategoryRemovalAsync(PackIdentity identity, PackToolCategoryRemovalReceipt receipt,
        ResourceGovernance expectedGovernance, Func<IDisposable> enterDeploymentAuthority, CancellationToken cancellationToken);
}

public sealed class PackToolCategoryInUseException()
    : Exception("A profile deployment still records this Tool Category as a dependency.");
