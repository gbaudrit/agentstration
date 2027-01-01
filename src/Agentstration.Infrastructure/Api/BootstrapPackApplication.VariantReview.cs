using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapPackApplication
{
    internal async Task<IReadOnlyDictionary<ScopedResourceAddress, ResourceIdentitySnapshot>> ReadActiveVariantInventoryAsync(
        BootstrapApprovedPackDeployment approval, ResourceScopeRef workspace, CancellationToken cancellationToken)
    {
        var stored = await deployments.GetAsync(workspace, approval.Archive.Identity, cancellationToken);
        if (stored?.Value.Definition.Active is not { } active || stored.Value.Uid != approval.DeploymentUid || stored.ETag != approval.ETag
            || active.ApplicationId != approval.VariantComparison?.ActiveApplicationUid || !MatchesArchive(active.Release, approval.Archive))
            throw new DeclarativeBootstrapException("bootstrap_pack_variant_evidence_unavailable");

        return active.Profiles.SelectMany(item => item.ManagedInventory)
            .Where(item => item.Native.ScopeRef == workspace)
            .ToDictionary(NativeAddress, item => item.Native);
    }
}
