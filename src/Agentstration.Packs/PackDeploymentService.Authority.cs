using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Packs;

public sealed partial class PackDeploymentService
{
    /// <summary>Reconciles one server-verified resource of the current approved Workspace Pack attempt.</summary>
    public Task<T> ReconcileVerifiedProfileResourceAsync<T>(PackArchivePin archive, ResourceBootstrapApplication application,
        ScopedResourceAddress resource, ResourceGovernance? currentGovernance, string? approvedVariant, Func<CancellationToken, Task<T>> reconcile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(reconcile);
        var identity = archive.Identity;
        var target = resource.ScopeRef;
        var address = Address(target, identity);
        if (application.TargetScope != target || application.ApplicationId == Guid.Empty || resource.Namespace != identity.Namespace
            || string.IsNullOrWhiteSpace(application.ProfileId) || string.IsNullOrWhiteSpace(application.Profile)
            || string.IsNullOrWhiteSpace(application.Version) || string.IsNullOrWhiteSpace(application.Location)
            || archive.ArchiveDigest is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal)
            || !IsSha256(digest[7..]))
            throw Invalid("pack_deployment_authority_mismatch", "Managed authority requires the verified Pack namespace and exact Workspace application.");
        ResourceScopePolicy.EnsureAllowed(resource.Kind, target.Kind);
        var release = new PackDeploymentRelease(archive.Version, digest[7..]);

        return scopes.WriteAsync(address.Kind, target, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var stored = await LoadAsync(address, identity, token);
            if (stored?.Value.Definition is not { } current || stored.Value.Uid == Guid.Empty
                || current.LatestAttempt.ApplicationId != application.ApplicationId || current.LatestAttempt.Release != release
                || current.LatestAttempt.Variant != approvedVariant)
                throw Invalid("pack_deployment_authority_mismatch", "The Workspace Pack deployment does not match the approved release and application.");
            RequireRunning(current.LatestAttempt);
            RequireAdmittedVariant(current.Active, current.LatestAttempt);
            var profile = current.LatestAttempt.Profiles.SingleOrDefault(value => value.Profile == application.Profile);
            if (profile is null || profile.Uid == Guid.Empty)
                throw Invalid("pack_deployment_authority_mismatch", "The approved profile is not enabled for this Workspace Pack deployment.");
            if (current.LatestAttempt.VariantTransition is { } transition && !transition.Effects.Any(effect =>
                    effect.Kind == PackDeploymentEffectKind.Managed && effect.ProfileDeploymentUid == profile.Uid && effect.Target == resource))
                throw Invalid("pack_deployment_authority_mismatch", "The approved Pack variant does not cover this native resource.");
            RequireSingleSupplier(current, profile.Uid, resource);

            var manager = $"{target.Value}/{PackDeploymentResource.ResourceKind}/{stored.Value.Uid:N}/{profile.Uid:N}";
            var authority = ResourceGovernance.Pack(manager, identity.ToString(), release.Version);
            if (currentGovernance is { } existing)
            {
                _ = ResourceGovernanceEnforcement.PrepareUpdate(existing, ResourceGovernance.User, authority);
                if (existing.Origin.Kind != authority.Origin.Kind || existing.Origin.Reference != authority.Origin.Reference)
                    throw Invalid("pack_deployment_authority_mismatch", "The stored resource belongs to another distribution origin.");
            }

            using var management = governance.PushExact(authority, resource);
            var previous = governance.GetBootstrapApplication(resource);
            if (previous is not null && previous != application)
                throw Invalid("pack_deployment_authority_mismatch", "The active application provenance does not match the approved Pack effect.");
            using var provenance = previous is null
                ? governance.PushBootstrap(application, (kind, resourceNamespace, name, active) =>
                    kind == resource.Kind && resourceNamespace == resource.Namespace && name == resource.Name
                    && active?.ManagedBy == authority.ManagedBy, static (_, _, _, _, _) => { })
                : null;
            return await reconcile(token);
        }, cancellationToken);
    }

    private static void RequireSingleSupplier(PackDeploymentProperties deployment, Guid profileUid, ScopedResourceAddress resource)
    {
        static bool At(ResourceIdentitySnapshot native, ScopedResourceAddress target) => native.ScopeRef == target.ScopeRef
            && native.Namespace == target.Namespace && native.Kind == target.Kind && native.Name == target.Name;

        if (deployment.LatestAttempt.Effects.Any(effect => effect.Kind == PackDeploymentEffectKind.Managed
                && effect.ProfileDeploymentUid != profileUid && At(effect.Resource.Native, resource))
            || deployment.Active?.Profiles.Any(profile => profile.Deployment.Uid != profileUid
                && profile.ManagedInventory.Any(managed => At(managed.Native, resource))) == true)
            throw Invalid("pack_deployment_supplier_conflict", "Another Pack profile already supplies this exact Workspace definition.");
    }
}
