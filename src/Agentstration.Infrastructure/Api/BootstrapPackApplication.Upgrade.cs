using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapPackApplication
{
    private const string UpgradeReceiptsIncomplete = "bootstrap_pack_upgrade_receipts_incomplete";
    private const string UpgradeNativeRevisionChanged = "bootstrap_pack_upgrade_native_revision_changed";

    internal static bool RequiresNewUpgradeApproval(string? code) => code is UpgradeReceiptsIncomplete or UpgradeNativeRevisionChanged;

    internal async Task<IReadOnlyList<BootstrapApprovedPackDeployment>?> DescribeUpgradeAsync(
        BootstrapPackUpgradeRequest request, ResourceScopeRef owner, bool dependenciesComplete,
        IReadOnlyList<BootstrapProfileRevisionEvidence> profiles, IReadOnlyList<BootstrapDeclarativePlanAction> actions,
        IReadOnlyList<BootstrapApprovedPackDeployment>? deploymentsToApprove, ICollection<BootstrapDeclarativePlanIssue> issues,
        CancellationToken cancellationToken)
    {
        if (owner.Kind != ResourceScopeKind.Workspace || request.DeploymentUid == Guid.Empty
            || request.PreviousArchive is not { } previous || deploymentsToApprove is not [var candidate]
            || candidate.DeploymentUid != request.DeploymentUid || previous.Identity != candidate.Archive.Identity
            || profiles.Count == 0 || profiles.Any(profile => profile.Pack?.Selection.Archive != candidate.Archive)
            || !SourceSemanticVersion.TryParse(previous.Version, out var from)
            || !SourceSemanticVersion.TryParse(candidate.Archive.Version, out var to) || to.CompareTo(from) <= 0)
            return Block("bootstrap_pack_upgrade_target_invalid");

        var stored = await deployments.GetAsync(owner, previous.Identity, cancellationToken);
        if (stored?.Value.Definition.Active is not { } active || stored.Value.Uid != request.DeploymentUid || stored.ETag != candidate.ETag
            || !MatchesArchive(active.Release, previous) || active.ApplicationId == Guid.Empty)
            return Block("bootstrap_pack_upgrade_active_changed");

        var activeProfiles = OrderedProfiles(active);
        if (!activeProfiles.Select(profile => profile.Profile).SequenceEqual(candidate.Profiles)
            || activeProfiles.Select(profile => profile.Uid).Distinct().Count() != activeProfiles.Length
            || activeProfiles.Any(profile => profile.Uid == Guid.Empty || !stored.Value.Definition.ProfileDeployments.Contains(profile)))
            return Block("bootstrap_pack_upgrade_profiles_split");
        if (active.RequiresVariantReconfiguration(candidate.Variant))
            return Block("bootstrap_pack_upgrade_variant_unsupported");
        if (!dependenciesComplete || actions.Count == 0)
            return Block("bootstrap_pack_upgrade_impact_unknown");
        if (!MatchesRetainedInventory(active, candidate, owner, profiles, actions, out var changedAction))
            return Block("bootstrap_pack_upgrade_impact_unknown", changedAction);

        return [candidate with { Upgrade = new(previous, active.ApplicationId, activeProfiles) }];

        IReadOnlyList<BootstrapApprovedPackDeployment>? Block(string code, string? actionId = null)
        {
            issues.Add(new(code, actionId));
            return deploymentsToApprove;
        }
    }

    private async Task RequireUpgradeReceiptsAsync(BootstrapDeclarativeExecution execution, ResourceScopeRef workspace,
        PackDeploymentProperties definition, BootstrapApprovedPackDeployment approval, CancellationToken cancellationToken)
    {
        var upgrade = approval.Upgrade!;
        var attempt = definition.LatestAttempt;
        if (!MatchesPreviousActivation(definition.Active, upgrade, approval.Variant)
            || execution.ApprovedPlan.Target.ExistingScope != workspace
            || attempt.Status != PackDeploymentAttemptStatus.Running
            || !attempt.Profiles.SequenceEqual(upgrade.ActiveProfiles)
            || upgradeResources is not { } resources
            || !MatchesRetainedInventory(definition.Active!, approval, workspace, execution.ApprovedPlan.Profiles,
                execution.ApprovedPlan.Actions, out _))
            throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);
        var inventory = Inventory(definition.Active!).ToArray();
        if (attempt.Effects.Count != inventory.Length
            || !inventory.ToHashSet().SetEquals(attempt.Effects.Select(effect => (effect.ProfileDeploymentUid, effect.Kind, effect.Resource))))
            throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);

        var steps = execution.Steps.ToLookup(step => step.Id, StringComparer.Ordinal);
        foreach (var action in execution.ApprovedPlan.Actions)
        {
            var address = ActionAddress(action);
            var revision = action.ExpectedRevision!;
            if (steps[action.Id].ToArray() is not [{ State: BootstrapDeclarativeStepState.Retained, Receipt: { } receipt } step]
                || receipt.ActionKey != step.Key || receipt.Address != address || receipt.Revision != revision)
                throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);

            if (action.Manifest is null)
            {
                if (upgradeDependencies is null || await upgradeDependencies.ResolveAsync(
                        new(new(workspace, address.Namespace, address.Kind, address.Name), address.Kind,
                            new(new(address.Name, address.ScopeRef, address.Namespace), revision.Version), [address.ScopeRef]), cancellationToken)
                    is not { } evidence || evidence.Address != address || (evidence.PublicationAddress ?? evidence.Address) != address
                    || evidence.Evidence.Uid != revision.Uid || evidence.Evidence.Generation != revision.Generation
                    || evidence.Evidence.ETag != revision.ETag || evidence.Evidence.Version != revision.Version)
                    throw new BootstrapApprovedPreflightException(UpgradeNativeRevisionChanged);
                continue;
            }

            var native = await resources.GetExactAsync<UpgradeDefinition>(address, cancellationToken);
            if (native is null || native.Value.ScopeRef != workspace || native.Value.Address != address.Address
                || native.Value.Uid != revision.Uid || native.Value.Generation != revision.Generation || native.ETag != revision.ETag
                || native.Value.Governance != action.ExpectedGovernance)
                throw new BootstrapApprovedPreflightException(UpgradeNativeRevisionChanged);
        }
    }

    private static bool MatchesRetainedInventory(PackDeploymentActivation active, BootstrapApprovedPackDeployment approval,
        ResourceScopeRef owner, IReadOnlyList<BootstrapProfileRevisionEvidence> profiles, IReadOnlyList<BootstrapDeclarativePlanAction> actions,
        out string? changedAction)
    {
        var suppliers = OrderedProfiles(active).ToDictionary(profile => profile.Profile, StringComparer.Ordinal);
        var profilePins = profiles.ToLookup(profile => profile.Pack);
        var inventory = Inventory(active).ToLookup(item => (item.ProfileUid, item.Kind, NativeAddress(item.Resource)));
        var compared = new HashSet<(Guid ProfileUid, PackDeploymentEffectKind Kind, ScopedResourceAddress Address)>();
        var addresses = new HashSet<ScopedResourceAddress>();
        foreach (var action in actions)
        {
            changedAction = action.Id;
            if (action is not
                {
                    Kind: BootstrapDeclarativeActionKind.Retain, Owner: not null, Resource: not null,
                    ExpectedRevision: { } revision, ExpectedGovernance: { } governance, Deferred: false, UnboundPublication: null
                }
                || revision.Uid == Guid.Empty || string.IsNullOrWhiteSpace(revision.ETag))
                return false;
            var address = ActionAddress(action);
            if (!addresses.Add(address)) return false;
            if (action.Manifest is { } manifest)
            {
                if (manifest.Target != address || address.ScopeRef != owner || address.Namespace != approval.Archive.Identity.Namespace
                    || BootstrapPackResourceAuthority.RequiresFamilyReceipt(address.Kind) || revision is not { Generation: >= 1, Version: null }
                    || action.ExpectedPack is not { } pack || pack.Selection.Archive != approval.Archive
                    || profilePins[pack].ToArray() is not [var profile] || !suppliers.TryGetValue(profile.Profile, out var supplier)
                    || !MatchesOwner(approval, supplier.Uid, owner, governance)
                    || !Matches(supplier.Uid, PackDeploymentEffectKind.Managed, Fingerprint(manifest.ContentDigest, manifest.BindingDigest)))
                    return false;
            }
            else if (action.ExpectedPack is not null || action.PackConsumers is null or []) return false;

            foreach (var borrower in action.PackConsumers ?? [])
                if (borrower.Identity != approval.Archive.Identity || !suppliers.TryGetValue(borrower.Profile, out var profile)
                    || !Matches(profile.Uid, PackDeploymentEffectKind.Borrowed, null))
                    return false;

            bool Matches(Guid profileUid, PackDeploymentEffectKind kind, string? fingerprint) =>
                compared.Add((profileUid, kind, address)) && inventory[(profileUid, kind, address)].ToArray() is [var prior]
                && MatchesRevision(prior.Resource, revision, fingerprint);
        }
        changedAction = null;
        return inventory.Sum(group => group.Count()) == compared.Count;
    }

    private static bool MatchesPreviousActivation(PackDeploymentActivation? active, BootstrapPackUpgradeEvidence upgrade, string? variant) =>
        active is not null && active.ApplicationId == upgrade.ActiveApplicationUid && active.Variant == variant
        && MatchesArchive(active.Release, upgrade.PreviousArchive) && OrderedProfiles(active).SequenceEqual(upgrade.ActiveProfiles);

    private static bool MatchesArchive(PackDeploymentRelease release, PackArchivePin archive) =>
        release.Version == archive.Version && "sha256:" + release.ArchiveSha256 == archive.ArchiveDigest;

    private static PackProfileDeployment[] OrderedProfiles(PackDeploymentActivation activation) =>
        activation.Profiles.Select(profile => profile.Deployment).OrderBy(profile => profile.Profile, StringComparer.Ordinal).ToArray();

    private static IEnumerable<(Guid ProfileUid, PackDeploymentEffectKind Kind, PackDeployedResource Resource)> Inventory(PackDeploymentActivation activation) =>
        activation.Profiles.SelectMany(profile => profile.ManagedInventory.Select(resource => (profile.Deployment.Uid, PackDeploymentEffectKind.Managed, resource))
            .Concat(profile.BorrowedReferences.Select(resource => (profile.Deployment.Uid, PackDeploymentEffectKind.Borrowed, resource))));

    private static ScopedResourceAddress ActionAddress(BootstrapDeclarativePlanAction action) =>
        new(action.Owner!.Value, action.Resource!.Value.Namespace, action.Resource.Value.Kind, action.Resource.Value.Name);

    private static ScopedResourceAddress NativeAddress(PackDeployedResource resource) =>
        new(resource.Native.ScopeRef, resource.Native.Namespace, resource.Native.Kind, resource.Native.Name);

    private static bool MatchesRevision(PackDeployedResource existing, BootstrapCompositionDependencyRevision expected, string? fingerprint) =>
        existing.Native.Uid == expected.Uid && existing.Native.Generation == (expected.Generation ?? 0) && existing.Native.ETag == expected.ETag
        && existing.Native.Version == expected.Version && existing.MaterializationFingerprint == fingerprint;

    private sealed record UpgradeDefinition : Resource;
}
