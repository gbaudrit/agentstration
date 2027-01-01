using Agentstration.Bootstrap.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapPackApplication
{
    internal async Task<IReadOnlyDictionary<ScopedResourceAddress, ResourceIdentitySnapshot>?> ReadUpgradeVariantModelsAsync(
        BootstrapPackUpgradeRequest request, BootstrapApprovedPackDeployment approval, ResourceScopeRef owner,
        ICollection<BootstrapDeclarativePlanIssue> issues, CancellationToken cancellationToken)
    {
        if (owner.Kind != ResourceScopeKind.Workspace || request.DeploymentUid != approval.DeploymentUid
            || request.PreviousArchive is not { } previous || previous.Identity != approval.Archive.Identity)
            return null;

        var stored = await deployments.GetAsync(owner, previous.Identity, cancellationToken);
        if (stored?.Value.Definition.Active is not { } active || stored.Value.Uid != request.DeploymentUid || stored.ETag != approval.ETag
            || !MatchesArchive(active.Release, previous) || active.Variant != approval.Variant || active.VariantModels is null or [])
            return null;

        var models = new Dictionary<ScopedResourceAddress, ResourceIdentitySnapshot>();
        var nativeAddresses = new HashSet<ScopedResourceAddress>();
        foreach (var binding in active.VariantModels)
        {
            var declared = binding.Declared;
            var selected = binding.Selected;
            if (declared.ScopeRef != owner || declared.Kind != ModelResourceKinds.ModelProfile || declared.Namespace != previous.Identity.Namespace
                || selected.ScopeRef != owner || selected.Kind != declared.Kind || selected.Namespace != declared.Namespace
                || selected.Name == declared.Name || selected.Uid == Guid.Empty || selected.Generation <= 0 || selected.Version is not null
                || string.IsNullOrWhiteSpace(selected.ETag) || !models.TryAdd(declared, selected)
                || !nativeAddresses.Add(new(selected.ScopeRef, selected.Namespace, selected.Kind, selected.Name)))
            {
                issues.Add(new("bootstrap_pack_upgrade_impact_unknown"));
                return null;
            }
        }
        return models;
    }
}
