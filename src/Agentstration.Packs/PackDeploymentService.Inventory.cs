using Agentstration.Identity.Contracts;
using Agentstration.Resources;

namespace Agentstration.Packs;

public sealed partial class PackDeploymentService
{
    public Task<PackDeploymentInventoryPage> ListInventoryAsync(ResourceScopeRef target, int limit,
        PackDeploymentInventoryCursor? cursor, CancellationToken cancellationToken)
    {
        RequireWorkspace(target);
        const int maximumPageSize = 100;
        const int kindOffsetLimit = int.MaxValue - maximumPageSize;
        var (installationOffset, profileOffset) = cursor ?? new(0, 0);
        if (limit is < 1 or > maximumPageSize || installationOffset is < 0 or > kindOffsetLimit || profileOffset < 0)
            throw Invalid("pack_deployment_page_invalid", "Choose a valid deployment page and continuation.");

        return scopes.WriteAsync(PackDeploymentResource.ResourceKind, target, AuthorizationPermissions.ResourcesRead, async token =>
        {
            var groups = await store.ListExactAsync<PackDeploymentResource>(
                target, PackDeploymentResource.ResourceKind, installationOffset, limit + 1, token);
            var items = new List<PackDeploymentInventoryRow>(limit);
            for (var index = 0; index < Math.Min(limit, groups.Count); index++)
            {
                var resource = groups[index].Value;
                var definition = resource.Definition;
                RequireOwned(resource, Address(target, definition.Identity), definition.Identity);
                var profiles = definition.LatestAttempt.Profiles
                    .Concat(definition.Active?.Profiles.Select(profile => profile.Deployment) ?? [])
                    .DistinctBy(profile => profile.Uid).OrderBy(profile => profile.Profile, StringComparer.Ordinal).ToArray();
                for (var profileIndex = index == 0 ? profileOffset : 0; profileIndex < profiles.Length; profileIndex++)
                {
                    if (items.Count == limit)
                        return new PackDeploymentInventoryPage(items, new(installationOffset + index, profileIndex));
                    items.Add(ToInventoryRow(resource, profiles[profileIndex], target));
                }
            }
            return new PackDeploymentInventoryPage(items, groups.Count > limit ? new(installationOffset + limit, 0) : null);
        }, cancellationToken);
    }

    public async Task<PackDeploymentInventoryDetails?> GetInventoryAsync(ResourceScopeRef target, PackIdentity identity,
        Guid deploymentUid, CancellationToken cancellationToken)
    {
        var stored = await GetAsync(target, identity, cancellationToken);
        if (stored?.Value is not { } resource
            || resource.Definition.ProfileDeployments.SingleOrDefault(profile => profile.Uid == deploymentUid) is not { } deployment)
            return null;

        var definition = resource.Definition;
        var active = definition.Active?.Profiles.SingleOrDefault(profile => profile.Deployment.Uid == deploymentUid);
        var effects = definition.LatestAttempt.Status == PackDeploymentAttemptStatus.Succeeded
            ? []
            : definition.LatestAttempt.Effects.Where(effect => effect.ProfileDeploymentUid == deploymentUid)
                .Select(effect => new PackDeploymentPartialEffect(effect.Kind, ToNativeReference(effect.Resource))).ToArray();
        return new(ToInventoryRow(resource, deployment, target), active?.ManagedInventory.Select(ToNativeReference).ToArray() ?? [],
            active?.BorrowedReferences.Select(ToNativeReference).ToArray() ?? [], effects)
        {
            RemovalApplicationIds = definition.GetRemovalReceipts()
                .Where(receipt => receipt.DeploymentUid == resource.Uid && receipt.Native.ScopeRef == target
                    && receipt.ProfileUid == deploymentUid && receipt.ApplicationUid != Guid.Empty)
                .Select(receipt => receipt.ApplicationUid).Distinct().Order().ToArray()
        };
    }

    private static PackDeploymentInventoryRow ToInventoryRow(PackDeploymentResource resource, PackProfileDeployment deployment, ResourceScopeRef target)
    {
        var definition = resource.Definition;
        var active = definition.Active?.Profiles.Any(profile => profile.Deployment.Uid == deployment.Uid) == true
            ? definition.Active : null;
        var attempt = definition.LatestAttempt;
        return new(resource.Uid, definition.Identity, target, deployment, active?.Release,
            attempt.Profiles.Any(profile => profile.Uid == deployment.Uid)
                ? new(attempt.ApplicationId, attempt.Release, attempt.Status, attempt.StartedAt, attempt.CompletedAt) { Variant = attempt.Variant }
                : null)
        { ActiveVariant = active?.Variant, ActiveApplicationId = active?.ApplicationId };
    }

    private static PackDeploymentNativeReference ToNativeReference(PackDeployedResource resource) => new(
        resource.Native.ScopeRef, resource.Native.Namespace, resource.Native.Kind, resource.Native.Name,
        resource.Native.Uid, resource.Native.Generation, resource.Native.Version);
}
