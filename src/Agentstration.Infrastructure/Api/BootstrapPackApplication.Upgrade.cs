using Agentstration.Bootstrap.Contracts;
using Agentstration.Flows;
using Agentstration.Models;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Stores;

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
        CancellationToken cancellationToken, Guid? tenantId = null)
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
        var partial = stored.Value.Definition.LatestAttempt is { Status: PackDeploymentAttemptStatus.Failed } failed
            && failed.ApplicationId != active.ApplicationId && failed.Release == Release(candidate) && failed.Variant == candidate.Variant
            && failed.Profiles.SequenceEqual(activeProfiles) ? failed : null;
        var evidence = new BootstrapPackUpgradeEvidence(previous, active.ApplicationId, activeProfiles)
        { RetainedPartialApplicationUid = partial?.ApplicationId };
        var derivedApplicationId = active.DerivedEffectsApplicationId ?? active.ApplicationId;
        var derived = await DescribeRetainedDerivedEffectsAsync(evidence, derivedApplicationId, owner, tenantId, candidate.Variant,
            profiles, actions, cancellationToken);
        if (derived is null) return Block("bootstrap_pack_upgrade_impact_unknown");
        if (derived.Count > 0) evidence = evidence with { RetainedDerivedEffects = derived };
        if (!TryDescribeUpgradeInventory(active, candidate with { Upgrade = evidence }, owner, profiles, actions,
                out var claims, out var changedAction, partial))
            return Block("bootstrap_pack_upgrade_impact_unknown", changedAction);

        if (!claims.Any(claim => claim.RetainedPartial)) evidence = evidence with { RetainedPartialApplicationUid = null };
        return [candidate with { Upgrade = evidence }];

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
            || !TryDescribeUpgradeInventory(definition.Active!, approval, workspace, execution.ApprovedPlan.Profiles,
                execution.ApprovedPlan.Actions, out var inventory, out _))
            throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);
        var steps = execution.Steps.ToDictionary(step => step.Id, StringComparer.Ordinal);
        var recorded = attempt.Effects.ToDictionary(effect => effect.EffectId);
        var matched = new HashSet<Guid>();
        foreach (var claim in inventory)
        {
            if (!steps.TryGetValue(claim.ActionId, out var step) || step.Receipt?.Revision is not { } revision
                || !MatchesEffect(claim.Key.ProfileUid, claim.Key.Kind, step.Key, claim.Key.Address, revision, claim.Fingerprint))
                throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);
        }
        foreach (var action in execution.ApprovedPlan.Actions)
        {
            var address = action.RetainedPackVariantModel ?? ActionAddress(action);
            var creating = action.Kind == BootstrapDeclarativeActionKind.Create;
            var expectedState = creating ? BootstrapDeclarativeStepState.Committed : BootstrapDeclarativeStepState.Retained;
            if (!steps.TryGetValue(action.Id, out var step) || step.State != expectedState
                || step.Receipt is not { } receipt || receipt.ActionKey != step.Key || receipt.Address != address)
                throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);
            if (IsDerivedUpgradeAction(action))
            {
                RequireUpgradeReceipt(execution, action, receipt);
                var profile = execution.ApprovedPlan.Profiles.Single(item => item.Pack == action.ExpectedPack);
                var supplier = upgrade.ActiveProfiles.Single(item => item.Profile == profile.Profile).Uid;
                var storeRoot = BootstrapPackStoreProducerBinding.StoreAction(execution.ApprovedPlan.Actions, action);
                var kind = storeRoot is null ? PackDeploymentEffectKind.Borrowed : PackDeploymentEffectKind.Managed;
                var fingerprint = storeRoot is null ? null : ManifestFingerprint(storeRoot);
                foreach (var output in DeploymentOutputs(execution, action, receipt.Derived!))
                {
                    if (!MatchesEffect(supplier, kind, step.Key, output.Address, output.Revision, fingerprint))
                        throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);
                    if (!await MatchesCurrentDerivedRevisionAsync(output, cancellationToken))
                        throw new BootstrapApprovedPreflightException(UpgradeNativeRevisionChanged);
                }
                continue;
            }
            if (receipt.Revision is not { } revision || !creating && revision != action.ExpectedRevision)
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

            ResourceGovernance governance;
            if (address.Kind == FlowResourceKinds.Flow)
            {
                var flowId = new FlowId(address.Name, address.Namespace);
                var flow = upgradeFlows is null ? null : await upgradeFlows.GetExactAsync(workspace, flowId, cancellationToken);
                if (flow is null || flow.Value.ScopeRef != workspace || flow.Value.Id != flowId
                    || new BootstrapCompositionDependencyRevision(flow.Value.Uid, null, flow.ETag, flow.Value.Version) != revision)
                    throw new BootstrapApprovedPreflightException(UpgradeNativeRevisionChanged);
                governance = flow.Value.Governance;
            }
            else
            {
                var binding = address.Kind == StoreResourceKinds.Store ? execution.ApprovedPlan.Actions.SingleOrDefault(candidate =>
                    BootstrapPackStoreProducerBinding.StoreAction(execution.ApprovedPlan.Actions, candidate)?.Id == action.Id) : null;
                if (binding is not null)
                {
                    var bindingReceipt = steps[binding.Id].Receipt ?? throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);
                    RequireUpgradeReceipt(execution, binding, bindingReceipt);
                    revision = bindingReceipt.Derived!.Outputs.Single().Revision;
                }
                var native = await resources.GetExactAsync<UpgradeDefinition>(address, cancellationToken);
                if (native is null || native.Value.ScopeRef != workspace || native.Value.Address != address.Address
                    || new BootstrapCompositionDependencyRevision(native.Value.Uid, native.Value.Generation, native.ETag, null) != revision)
                    throw new BootstrapApprovedPreflightException(UpgradeNativeRevisionChanged);
                governance = native.Value.Governance;
            }
            if (!creating && governance != action.ExpectedGovernance)
                throw new BootstrapApprovedPreflightException(UpgradeNativeRevisionChanged);
            if (creating)
            {
                var supplier = inventory.Single(item => item.ActionId == action.Id && item.Key.Kind == PackDeploymentEffectKind.Managed).Key.ProfileUid;
                if (!MatchesOwner(approval, supplier, workspace, governance) || governance.AppliedBy?.ApplicationId != execution.ApplicationId
                    || governance.ManagedBy?.Version != approval.Archive.Version || governance.Origin.Version != approval.Archive.Version)
                    throw new BootstrapApprovedPreflightException(UpgradeNativeRevisionChanged);
            }
        }
        if (matched.Count != recorded.Count)
            throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete);

        bool MatchesEffect(Guid supplier, PackDeploymentEffectKind kind, string key, ScopedResourceAddress address,
            BootstrapCompositionDependencyRevision revision, string? fingerprint)
        {
            var id = DeploymentEffectId(supplier, kind, key, address);
            return matched.Add(id) && recorded.TryGetValue(id, out var effect) && effect.ProfileDeploymentUid == supplier
                && effect.Kind == kind && NativeAddress(effect.Resource) == address && MatchesRevision(effect.Resource, revision, fingerprint);
        }
    }

    private static void RequireUpgradeReceipt(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, BootstrapDeclarativeEffectReceipt receipt)
    {
        try { BootstrapDeclarativeJournal.ValidateReceipt(execution, action, receipt); }
        catch (DeclarativeBootstrapException exception) { throw new BootstrapApprovedPreflightException(UpgradeReceiptsIncomplete, exception); }
    }

    private static bool TryDescribeUpgradeInventory(PackDeploymentActivation active, BootstrapApprovedPackDeployment approval,
        ResourceScopeRef owner, IReadOnlyList<BootstrapProfileRevisionEvidence> profiles, IReadOnlyList<BootstrapDeclarativePlanAction> actions,
        out List<UpgradeInventoryClaim> claims, out string? changedAction, PackDeploymentAttempt? partial = null)
    {
        claims = [];
        var described = claims;
        var suppliers = OrderedProfiles(active).ToDictionary(profile => profile.Profile, StringComparer.Ordinal);
        var profilePins = profiles.ToLookup(profile => profile.Pack);
        var inventory = Inventory(active).ToLookup(item => new UpgradeInventoryKey(item.ProfileUid, item.Kind, NativeAddress(item.Resource)));
        var compared = new HashSet<UpgradeInventoryKey>();
        var retained = new HashSet<UpgradeInventoryKey>();
        var retainedModels = new HashSet<ScopedResourceAddress>();
        var addresses = new HashSet<ScopedResourceAddress>();
        foreach (var action in actions)
        {
            changedAction = action.Id;
            var creating = action.Kind == BootstrapDeclarativeActionKind.Create;
            if (action is not
                {
                    Kind: BootstrapDeclarativeActionKind.Retain or BootstrapDeclarativeActionKind.Create,
                    Owner: not null, Resource: not null, Deferred: false, UnboundPublication: null
                })
                return false;
            var logical = ActionAddress(action);
            var address = action.RetainedPackVariantModel ?? logical;
            if (!addresses.Add(address)) return false;
            if (action.RetainedPackVariantModel is not null
                && (creating || action.ExpectedPack is null || logical.Kind != ModelResourceKinds.ModelProfile
                    || active.VariantModels?.SingleOrDefault(item => item.Declared == logical)?.Selected is not { } selected
                    || action.ExpectedRevision is not { } exact || selected.ScopeRef != owner || selected.Kind != logical.Kind
                    || selected.Namespace != logical.Namespace || selected.Name == logical.Name
                    || address != new ScopedResourceAddress(selected.ScopeRef, selected.Namespace, selected.Kind, selected.Name)
                    || selected.Uid != exact.Uid || selected.Generation != exact.Generation || selected.ETag != exact.ETag
                    || selected.Version != exact.Version || !retainedModels.Add(logical))) return false;
            if (IsDerivedUpgradeAction(action))
            {
                if (action is not { ExpectedPack: { } derivedPack, Manifest: { } derivedManifest, ExpectedRevision: null, ExpectedGovernance: null }
                    || derivedManifest.Target != address || address.ScopeRef != owner || address.Namespace != approval.Archive.Identity.Namespace
                    || derivedPack.Selection.Archive != approval.Archive || action.PackConsumers is { Count: > 0 }
                    || profilePins[derivedPack].ToArray() is not [var derivedProfile]
                    || !suppliers.TryGetValue(derivedProfile.Profile, out var derivedSupplier))
                    return false;
                if (creating)
                {
                    if (!CanCreateDerivedUpgradeEffect(actions, action)) return false;
                    continue;
                }
                if (approval.Upgrade?.RetainedDerivedEffects?.SingleOrDefault(item => item.ActionId == action.Id) is not { } evidence)
                    return false;
                var store = BootstrapPackStoreProducerBinding.StoreAction(actions, action);
                if (BootstrapPackStoreProducerBinding.IsBinding(action))
                {
                    if (store is null || evidence.Outputs is not [var output] || output.Address != ActionAddress(store)
                        || output.Revision != store.ExpectedRevision || evidence.DiscoveryHistory.Count != 0)
                        return false;
                }
                else foreach (var output in evidence.Outputs.Concat(evidence.DiscoveryHistory))
                {
                    var key = new UpgradeInventoryKey(derivedSupplier.Uid, PackDeploymentEffectKind.Borrowed, output.Address);
                    if (inventory[key].ToArray() is not [var existing] || !MatchesRevision(existing.Resource, output.Revision, null))
                        return false;
                    retained.Add(key);
                }
                continue;
            }
            if (creating ? action.ExpectedRevision is not null || action.ExpectedGovernance is not null
                : action.ExpectedRevision is not { } revision || revision.Uid == Guid.Empty || string.IsNullOrWhiteSpace(revision.ETag)
                    || action.ExpectedGovernance is null)
                return false;
            if (action.Manifest is { } manifest)
            {
                if (manifest.Target != logical || address.ScopeRef != owner || address.Namespace != approval.Archive.Identity.Namespace
                    || action.ExpectedPack is not { } pack || pack.Selection.Archive != approval.Archive
                    || profilePins[pack].ToArray() is not [var profile] || !suppliers.TryGetValue(profile.Profile, out var supplier)
                    || !creating && (!IsManagedRevision(address, action.ExpectedRevision!)
                        || !MatchesOwner(approval, supplier.Uid, owner, action.ExpectedGovernance!))
                    || !Matches(supplier.Uid, PackDeploymentEffectKind.Managed, Fingerprint(manifest.ContentDigest, manifest.BindingDigest)))
                    return false;
            }
            else if (creating || action.ExpectedPack is not null || action.PackConsumers is null or []) return false;

            foreach (var borrower in action.PackConsumers ?? [])
                if (borrower.Identity != approval.Archive.Identity || !suppliers.TryGetValue(borrower.Profile, out var profile)
                    || !Matches(profile.Uid, PackDeploymentEffectKind.Borrowed, null))
                    return false;

            bool Matches(Guid profileUid, PackDeploymentEffectKind kind, string? fingerprint)
            {
                var key = new UpgradeInventoryKey(profileUid, kind, address);
                if (!compared.Add(key)) return false;
                var existing = inventory[key].ToArray();
                var retainedPartial = false;
                if (existing is [var prior] && !creating && MatchesRevision(prior.Resource, action.ExpectedRevision!, fingerprint))
                    retained.Add(key);
                else if (existing.Length != 0) return false;
                else if (!creating && kind == PackDeploymentEffectKind.Managed)
                {
                    if (approval.Upgrade?.RetainedPartialApplicationUid is not { } source || source == Guid.Empty
                        || action.ExpectedGovernance is not { AppliedBy.ApplicationId: var applicationId } governance || applicationId != source
                        || governance.ManagedBy?.Version != approval.Archive.Version || governance.Origin.Version != approval.Archive.Version
                        || partial is not null && !partial.Effects.Any(effect => effect.ProfileDeploymentUid == profileUid
                            && effect.Kind == kind && NativeAddress(effect.Resource) == address
                            && MatchesRevision(effect.Resource, action.ExpectedRevision!, fingerprint)))
                        return false;
                    retainedPartial = true;
                }
                described.Add(new(action.Id, key, fingerprint, retainedPartial));
                return true;
            }
        }
        changedAction = null;
        return inventory.Sum(group => group.Count()) == retained.Count && retainedModels.Count == (active.VariantModels?.Count ?? 0);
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

    private static bool IsManagedRevision(ScopedResourceAddress address, BootstrapCompositionDependencyRevision revision) =>
        address.Kind == FlowResourceKinds.Flow
            ? revision is { Generation: null, Version.Length: > 0 }
            : revision is { Generation: >= 1, Version: null };

    private sealed record UpgradeDefinition : Resource;
    private readonly record struct UpgradeInventoryKey(Guid ProfileUid, PackDeploymentEffectKind Kind, ScopedResourceAddress Address);
    private sealed record UpgradeInventoryClaim(string ActionId, UpgradeInventoryKey Key, string? Fingerprint, bool RetainedPartial);
}
