using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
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
        if (!dependenciesComplete || actions.Count == 0 || active.Profiles.Any(profile => profile.BorrowedReferences.Count != 0))
            return Block("bootstrap_pack_upgrade_impact_unknown");

        var inventory = Inventory(active).ToLookup(item => (item.ProfileUid, Address: NativeAddress(item.Resource)));
        var compared = new HashSet<(Guid ProfileUid, ScopedResourceAddress Address)>();
        foreach (var action in actions)
        {
            if (action is not
                {
                    Kind: BootstrapDeclarativeActionKind.Retain, Owner: { } actionOwner,
                    Manifest: { } manifest, ExpectedRevision: { } revision, ExpectedGovernance: { } governance,
                    ExpectedPack: { } pack, DependsOn: [], PackConsumers: null or [], Deferred: false
                }
                || actionOwner != owner || manifest.Target.ScopeRef != owner || manifest.Target.Kind != SchemaResourceKinds.Schema
                || action.Resource != manifest.Target.Address || pack.Selection.Archive != candidate.Archive)
                return Block("bootstrap_pack_upgrade_impact_unknown", action.Id);
            var profile = profiles.SingleOrDefault(item => item.Pack == pack);
            var registered = activeProfiles.SingleOrDefault(item => item.Profile == profile?.Profile);
            if (registered is null || !MatchesOwner(candidate, registered.Uid, owner, governance)
                || !compared.Add((registered.Uid, manifest.Target))
                || inventory[(registered.Uid, manifest.Target)].ToArray() is not [var existing]
                || !MatchesRevision(existing.Resource, revision, Fingerprint(manifest.ContentDigest, manifest.BindingDigest)))
                return Block("bootstrap_pack_upgrade_impact_unknown", action.Id);
        }
        if (inventory.Sum(group => group.Count()) != compared.Count)
            return Block("bootstrap_pack_upgrade_impact_unknown");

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
            || attempt.Effects.Any(effect => effect.Kind != PackDeploymentEffectKind.Managed)
            || upgradeResources is not { } resources)
            throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);
        var inventory = Inventory(definition.Active!).ToArray();
        if (attempt.Effects.Count != inventory.Length
            || execution.ApprovedPlan.Actions.Count != inventory.Length
            || inventory.Select(item => NativeAddress(item.Resource)).Distinct().Count() != inventory.Length
            || !inventory.ToHashSet().SetEquals(attempt.Effects.Select(effect => (effect.ProfileDeploymentUid, effect.Resource))))
            throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);

        var actions = execution.ApprovedPlan.Actions.ToLookup(action => action.Manifest?.Target);
        var steps = execution.Steps.ToLookup(step => step.Id, StringComparer.Ordinal);
        var suppliers = upgrade.ActiveProfiles.ToDictionary(profile => profile.Uid, profile => profile.Profile);
        var profilePins = execution.ApprovedPlan.Profiles.ToLookup(profile => profile.Pack);
        foreach (var (profileUid, resource) in inventory)
        {
            var address = NativeAddress(resource);
            if (address.ScopeRef != workspace || address.Kind != SchemaResourceKinds.Schema
                || actions[address].ToArray() is not [
                {
                    Kind: BootstrapDeclarativeActionKind.Retain, ExpectedRevision: { } revision,
                    ExpectedGovernance: { } governance, ExpectedPack: { } pack, Manifest: { } manifest
                } action]
                || pack.Selection.Archive != approval.Archive || !MatchesOwner(approval, profileUid, workspace, governance)
                || profilePins[pack].ToArray() is not [var profile] || profile.Profile != suppliers.GetValueOrDefault(profileUid)
                || !MatchesRevision(resource, revision, Fingerprint(manifest.ContentDigest, manifest.BindingDigest))
                || steps[action.Id].ToArray() is not [{ State: BootstrapDeclarativeStepState.Retained, Receipt: { } receipt } step]
                || receipt.ActionKey != step.Key || receipt.Address != address || receipt.Revision != revision)
                throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);

            var native = await resources.GetExactAsync<SchemaResource>(address, cancellationToken);
            if (native is null || native.Value.ScopeRef != workspace || native.Value.Address != address.Address
                || native.Value.Uid != revision.Uid || native.Value.Generation != revision.Generation || native.ETag != revision.ETag
                || native.Value.Governance != governance)
                throw new BootstrapApprovedPreflightException(UpgradeNativeRevisionChanged);
        }
    }

    private static bool MatchesPreviousActivation(PackDeploymentActivation? active, BootstrapPackUpgradeEvidence upgrade, string? variant) =>
        active is not null && active.ApplicationId == upgrade.ActiveApplicationUid && active.Variant == variant
        && MatchesArchive(active.Release, upgrade.PreviousArchive) && OrderedProfiles(active).SequenceEqual(upgrade.ActiveProfiles);

    private static bool MatchesArchive(PackDeploymentRelease release, PackArchivePin archive) =>
        release.Version == archive.Version && "sha256:" + release.ArchiveSha256 == archive.ArchiveDigest;

    private static PackProfileDeployment[] OrderedProfiles(PackDeploymentActivation activation) =>
        activation.Profiles.Select(profile => profile.Deployment).OrderBy(profile => profile.Profile, StringComparer.Ordinal).ToArray();

    private static IEnumerable<(Guid ProfileUid, PackDeployedResource Resource)> Inventory(PackDeploymentActivation activation) =>
        activation.Profiles.SelectMany(profile => profile.ManagedInventory.Select(resource => (profile.Deployment.Uid, resource)));

    private static ScopedResourceAddress NativeAddress(PackDeployedResource resource) =>
        new(resource.Native.ScopeRef, resource.Native.Namespace, resource.Native.Kind, resource.Native.Name);

    private static bool MatchesRevision(PackDeployedResource existing, BootstrapCompositionDependencyRevision expected, string fingerprint) =>
        existing.Native.Uid == expected.Uid && existing.Native.Generation == expected.Generation && existing.Native.ETag == expected.ETag
        && existing.Native.Version == expected.Version && existing.MaterializationFingerprint == fingerprint;
}
