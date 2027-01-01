using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapPackApplication(PackDeploymentService deployments, BootstrapPackResourceAuthority authority,
    IResourceStore? upgradeResources = null, IResourceGraphExternalResolver? upgradeDependencies = null, IFlowRepository? upgradeFlows = null)
{
    internal BootstrapPackResourceAuthority Authority => authority;

    internal async Task<IReadOnlyList<BootstrapApprovedPackDeployment>?> DescribeAsync(
        IReadOnlyList<BootstrapProfileRevisionEvidence> profiles, ResourceScopeRef? workspace, string? variant,
        ICollection<BootstrapDeclarativePlanIssue> issues, CancellationToken cancellationToken, bool includesArchiveUpgrade = false,
        IReadOnlyList<BootstrapProfileSummary>? profileSummaries = null)
    {
        var groups = profiles.Where(profile => profile.Pack is not null)
            .GroupBy(profile => profile.Pack!.Selection.Archive.Identity).OrderBy(group => group.Key.ToString(), StringComparer.Ordinal);
        var result = new List<BootstrapApprovedPackDeployment>();
        foreach (var group in groups)
        {
            var archives = group.Select(profile => profile.Pack!.Selection.Archive).Distinct().ToArray();
            if (archives.Length != 1)
            {
                issues.Add(new("bootstrap_plan_pack_release_conflict"));
                continue;
            }
            var native = workspace is { Kind: ResourceScopeKind.Workspace } target
                ? await deployments.GetAsync(target, group.Key, cancellationToken) : null;
            if (native?.Value.Definition.LatestAttempt.Status == PackDeploymentAttemptStatus.Running)
                issues.Add(new("pack_deployment_attempt_in_progress"));
            var active = native?.Value.Definition.Active;
            if (!includesArchiveUpgrade && active?.RequiresVariantReconfiguration(variant) == true)
                issues.Add(new(PackDeploymentService.VariantReconfigurationRequired));
            var profileNames = group.Select(profile => profile.Profile).Order(StringComparer.Ordinal).ToArray();
            result.Add(new(archives[0], variant, profileNames, native?.Value.Uid, native?.ETag)
            { VariantComparison = active is null ? null : CompareVariants(active, archives[0], profileNames, variant, profileSummaries) });
        }
        return result.Count == 0 ? null : result;
    }

    internal static BootstrapPackConsumer Consumer(BootstrapProfileRevisionEvidence profile) =>
        new(profile.Pack!.Selection.Archive.Identity, profile.Profile);

    internal static IReadOnlyList<BootstrapPackConsumer>? Consumers(IEnumerable<BootstrapPackConsumer> consumers)
    {
        var ordered = consumers.Distinct().OrderBy(item => item.Identity.ToString(), StringComparer.Ordinal)
            .ThenBy(item => item.Profile, StringComparer.Ordinal).ToArray();
        return ordered.Length == 0 ? null : ordered;
    }

    internal static bool MatchesOwner(BootstrapApprovedPackDeployment deployment, Guid profileUid, ResourceScopeRef workspace,
        ResourceGovernance governance) =>
        deployment.DeploymentUid is { } uid && MatchesOwner(deployment.Archive.Identity, deployment.Archive.Version, uid,
            profileUid, workspace, governance);

    private static bool MatchesOwner(PackIdentity identity, string version, Guid deploymentUid, Guid profileUid,
        ResourceScopeRef workspace, ResourceGovernance governance)
    {
        var expected = ResourceGovernance.Pack($"{workspace.Value}/{PackDeploymentResource.ResourceKind}/{deploymentUid:N}/{profileUid:N}",
            identity.ToString(), version);
        return governance.ManagedBy?.Kind == expected.ManagedBy?.Kind && governance.ManagedBy?.Reference == expected.ManagedBy?.Reference
            && governance.Origin.Kind == expected.Origin.Kind
            && governance.Origin.Reference == expected.Origin.Reference;
    }

    internal async Task<bool> IsRetainedOwnerAsync(BootstrapApprovedPackDeployment approval, string profile,
        BootstrapCompositionRootEvidence manifest, BootstrapCompositionDependencyRevision revision, ResourceGovernance governance,
        CancellationToken cancellationToken, ScopedResourceAddress? retainedNativeAddress = null)
    {
        var target = retainedNativeAddress ?? manifest.Target;
        var workspace = target.ScopeRef;
        var current = await deployments.GetAsync(workspace, approval.Archive.Identity, cancellationToken);
        if (current is null || current.Value.Uid != approval.DeploymentUid
            || current.Value.Definition.ProfileDeployments.SingleOrDefault(item => item.Profile == profile) is not { } registered
            || !MatchesOwner(approval, registered.Uid, workspace, governance))
            return false;
        var definition = current.Value.Definition;
        var fingerprint = Fingerprint(manifest.ContentDigest, manifest.BindingDigest);
        var active = definition.Active?.Profiles.SingleOrDefault(item => item.Deployment.Uid == registered.Uid)?.ManagedInventory ?? [];
        return active.Concat(definition.LatestAttempt.Effects.Where(effect => effect.ProfileDeploymentUid == registered.Uid
                && effect.Kind == PackDeploymentEffectKind.Managed).Select(effect => effect.Resource))
            .Any(receipt => receipt.MaterializationFingerprint == fingerprint && receipt.Native.Uid == revision.Uid
                && receipt.Native.ETag == revision.ETag && receipt.Native.ScopeRef == target.ScopeRef
                && receipt.Native.Namespace == target.Namespace && receipt.Native.Kind == target.Kind && receipt.Native.Name == target.Name);
    }

    internal async Task AdmitAsync(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action,
        ResourceScopeRef workspace, CancellationToken cancellationToken)
    {
        var identities = (action.PackConsumers ?? []).Select(item => item.Identity).ToHashSet();
        if (action.ExpectedPack is { } pack) identities.Add(pack.Selection.Archive.Identity);
        foreach (var identity in identities.OrderBy(item => item.ToString(), StringComparer.Ordinal))
            _ = await AdmitAsync(execution, Approval(execution, identity), workspace, cancellationToken);
    }

    internal async Task RecordAsync(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action,
        BootstrapDeclarativeEffectReceipt receipt, ResourceScopeRef workspace, ResourceGovernance? governance,
        CancellationToken cancellationToken)
    {
        if (action.PackVariant is not null)
        {
            await RecordVariantAsync(execution, action, receipt, workspace, cancellationToken);
            return;
        }
        if (action.ExpectedPack is { } pack)
        {
            var approval = Approval(execution, pack.Selection.Archive.Identity);
            var profile = execution.ApprovedPlan.Profiles.Single(item => item.Pack == pack).Profile;
            var stored = await CurrentAsync(execution, approval, workspace, cancellationToken);
            var nativeProfile = stored.Value.Definition.LatestAttempt.Profiles.Single(item => item.Profile == profile);
            if (BootstrapPackStoreProducerBinding.IsBinding(action))
            {
                var store = BootstrapPackStoreProducerBinding.StoreAction(execution.ApprovedPlan.Actions, action);
                if (store is null || receipt.Derived?.Outputs is not [var output] || governance is null
                    || !MatchesOwner(approval with { DeploymentUid = stored.Value.Uid }, nativeProfile.Uid, workspace, governance)
                    || (action.Kind == BootstrapDeclarativeActionKind.Retain ? governance != store.ExpectedGovernance
                        : governance.ManagedBy?.Version != approval.Archive.Version || governance.Origin.Version != approval.Archive.Version
                            || governance.AppliedBy?.ApplicationId != execution.ApplicationId))
                    throw new BootstrapApprovedPreflightException("bootstrap_plan_managed_authority_required");
                _ = await RecordOneAsync(stored, nativeProfile, PackDeploymentEffectKind.Managed, receipt.ActionKey,
                    output.Address, output.Revision, cancellationToken, ManifestFingerprint(store));
            }
            else if (receipt.Derived is { } derived)
            {
                foreach (var output in DeploymentOutputs(execution, action, derived))
                    stored = await RecordOneAsync(stored, nativeProfile, PackDeploymentEffectKind.Borrowed, receipt.ActionKey,
                        output.Address, output.Revision, cancellationToken);
            }
            else if (receipt.Address is { } address && receipt.Revision is { } revision && governance is not null
                && MatchesOwner(approval with { DeploymentUid = stored.Value.Uid }, nativeProfile.Uid, workspace, governance)
                && (action.Kind == BootstrapDeclarativeActionKind.Retain || governance.ManagedBy?.Version == approval.Archive.Version
                    && governance.Origin.Version == approval.Archive.Version && governance.AppliedBy?.ApplicationId == execution.ApplicationId))
            {
                _ = await RecordOneAsync(stored, nativeProfile, PackDeploymentEffectKind.Managed, receipt.ActionKey,
                    address, revision, cancellationToken, ManifestFingerprint(action));
            }
            else throw new BootstrapApprovedPreflightException("bootstrap_plan_managed_authority_required");
        }

        foreach (var consumer in action.PackConsumers ?? [])
        {
            if (receipt.Address is not { } address || receipt.Revision is not { } revision)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_borrowed_revision_changed");
            var stored = await CurrentAsync(execution, Approval(execution, consumer.Identity), workspace, cancellationToken);
            var nativeProfile = stored.Value.Definition.LatestAttempt.Profiles.Single(item => item.Profile == consumer.Profile);
            _ = await RecordOneAsync(stored, nativeProfile, PackDeploymentEffectKind.Borrowed, receipt.ActionKey,
                address, revision, cancellationToken);
        }
    }

    internal async Task FinishAsync(BootstrapDeclarativeExecution execution, ResourceScopeRef workspace, bool success,
        CancellationToken cancellationToken, Func<CancellationToken, Task>? requireFinalFence = null)
    {
        if (success && (execution.CancellationRequested || execution.Steps.Any(step => step.Receipt is null
            || step.State is not (BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained))))
            throw new BootstrapApprovedPreflightException("bootstrap_plan_pack_receipts_incomplete");
        var admitted = new List<StoredResource<PackDeploymentResource>>();
        foreach (var approval in execution.ApprovedPlan.PackDeployments ?? [])
        {
            var stored = success ? await AdmitAsync(execution, approval, workspace, cancellationToken)
                : await deployments.GetAsync(workspace, approval.Archive.Identity, cancellationToken);
            if (stored is null || stored.Value.Definition.LatestAttempt.ApplicationId != execution.ApplicationId) continue;
            admitted.Add(stored);
        }
        foreach (var stored in admitted)
        {
            var approval = Approval(execution, stored.Value.Definition.Identity);
            if (success && approval.Upgrade is not null && stored.Value.Definition.LatestAttempt.Status != PackDeploymentAttemptStatus.Succeeded)
            {
                await RequireUpgradeReceiptsAsync(execution, workspace, stored.Value.Definition, approval, cancellationToken);
                if (requireFinalFence is not null) await requireFinalFence(cancellationToken);
            }
            await deployments.FinishAsync(workspace, stored.Value.Definition.Identity, execution.ApplicationId,
                success ? PackDeploymentAttemptStatus.Succeeded : PackDeploymentAttemptStatus.Failed, stored.ETag, cancellationToken);
        }
    }

    private async Task<StoredResource<PackDeploymentResource>> AdmitAsync(BootstrapDeclarativeExecution execution,
        BootstrapApprovedPackDeployment approval, ResourceScopeRef workspace, CancellationToken cancellationToken)
    {
        var current = await deployments.GetAsync(workspace, approval.Archive.Identity, cancellationToken);
        if (current?.Value.Definition.LatestAttempt.ApplicationId != execution.ApplicationId
            && (current?.Value.Uid != approval.DeploymentUid || current?.ETag != approval.ETag))
            throw new BootstrapApprovedPreflightException("bootstrap_plan_pack_deployment_changed");
        if (approval.Upgrade is { } upgrade && current?.Value.Definition is { } definition
            && (definition.LatestAttempt.ApplicationId != execution.ApplicationId || definition.LatestAttempt.Status != PackDeploymentAttemptStatus.Succeeded)
            && !MatchesPreviousActivation(definition.Active, upgrade, approval.Variant))
            throw new BootstrapApprovedPreflightException("bootstrap_plan_pack_deployment_changed");
        try
        {
            return await deployments.BeginAsync(workspace, approval.Archive.Identity,
                new(execution.ApplicationId, Release(approval), approval.Profiles)
                { Variant = approval.Variant, VariantTransition = approval.VariantTransition }, approval.ETag, cancellationToken);
        }
        catch (PackValidationException exception) when (exception.Code == PackDeploymentService.VariantReconfigurationRequired)
        {
            throw new BootstrapApprovedPreflightException(exception.Code, exception);
        }
    }

    private async Task<StoredResource<PackDeploymentResource>> CurrentAsync(BootstrapDeclarativeExecution execution,
        BootstrapApprovedPackDeployment approval, ResourceScopeRef workspace, CancellationToken cancellationToken)
    {
        var stored = await deployments.GetAsync(workspace, approval.Archive.Identity, cancellationToken);
        if (stored?.Value.Definition.LatestAttempt is not { } attempt || attempt.ApplicationId != execution.ApplicationId
            || attempt.Release != Release(approval) || attempt.Variant != approval.Variant
            || !attempt.Profiles.Select(item => item.Profile).SequenceEqual(approval.Profiles))
            throw new BootstrapApprovedPreflightException("bootstrap_plan_pack_deployment_changed");
        return stored;
    }

    private Task<StoredResource<PackDeploymentResource>> RecordOneAsync(StoredResource<PackDeploymentResource> stored,
        PackProfileDeployment profile, PackDeploymentEffectKind kind, string key, ScopedResourceAddress address,
        BootstrapCompositionDependencyRevision revision, CancellationToken cancellationToken, string? fingerprint = null)
    {
        var native = new ResourceIdentitySnapshot(revision.Uid, address.ScopeRef, address.Namespace, address.Kind, address.Name,
            revision.Generation ?? 0, revision.Version, revision.ETag ?? throw new InvalidOperationException("The native revision has no ETag."));
        var id = DeploymentEffectId(profile.Uid, kind, key, address);
        return deployments.RecordEffectAsync(stored.Value.ScopeRef!.Value, stored.Value.Definition.Identity,
            stored.Value.Definition.LatestAttempt.ApplicationId, new(id, profile.Uid, kind, new(native, fingerprint)), stored.ETag, cancellationToken);
    }

    private async Task RecordVariantAsync(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action,
        BootstrapDeclarativeEffectReceipt receipt, ResourceScopeRef workspace, CancellationToken cancellationToken)
    {
        if (action.PackVariant!.Kind == BootstrapPackVariantEffectKind.QualifyWorkflow) return;
        if (execution.ApprovedPlan.PackDeployments is not [{ VariantTransition: { } transition } approval]
            || receipt.Address is not { } address || receipt.Revision is not { } revision)
            throw new BootstrapApprovedPreflightException("bootstrap_pack_variant_switch_evidence_changed");
        var kind = action.PackVariant.Kind == BootstrapPackVariantEffectKind.RetainProvider
            ? PackDeploymentEffectKind.Borrowed : PackDeploymentEffectKind.Managed;
        if (transition.Effects.SingleOrDefault(effect => effect.Kind == kind && effect.Target == address) is not { } expected)
            throw new BootstrapApprovedPreflightException("bootstrap_pack_variant_switch_evidence_changed");
        var stored = await CurrentAsync(execution, approval, workspace, cancellationToken);
        var profile = stored.Value.Definition.LatestAttempt.Profiles.Single(item => item.Uid == expected.ProfileDeploymentUid);
        stored = await RecordOneAsync(stored, profile, kind, receipt.ActionKey, address, revision, cancellationToken,
            kind == PackDeploymentEffectKind.Managed ? ManifestFingerprint(action) : null);
        if (action.PackVariant.StoreProducer is { } binding)
        {
            if (receipt.VariantStoreProducer is not { } native || native.Address != binding.Current.Address
                || !transition.Effects.Any(item => item.ProfileDeploymentUid == profile.Uid && item.Target == native.Address
                    && item.ProducerProjection == address))
                throw new BootstrapApprovedPreflightException("bootstrap_pack_variant_switch_evidence_changed");
            _ = await RecordOneAsync(stored, profile, PackDeploymentEffectKind.Managed, receipt.ActionKey, native.Address,
                native.Revision, cancellationToken, binding.ManifestFingerprint);
        }
    }

    private static Guid DeploymentEffectId(Guid supplier, PackDeploymentEffectKind kind, string key, ScopedResourceAddress address) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{key}|{supplier:N}|{kind}|{address}")).AsSpan(0, 16));

    private static BootstrapApprovedPackDeployment Approval(BootstrapDeclarativeExecution execution, PackIdentity identity) =>
        execution.ApprovedPlan.PackDeployments?.SingleOrDefault(item => item.Archive.Identity == identity)
            ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_pack_deployment_unavailable");

    private static PackDeploymentRelease Release(BootstrapApprovedPackDeployment approval) =>
        new(approval.Archive.Version, approval.Archive.ArchiveDigest[7..]);

    private static string ManifestFingerprint(BootstrapDeclarativePlanAction action) =>
        action.Manifest is { } concrete ? Fingerprint(concrete.ContentDigest, concrete.BindingDigest)
        : action.UnboundPublication is { } symbolic ? Fingerprint(symbolic.ContentDigest, symbolic.BindingDigest)
        : throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable");

    internal static string Fingerprint(string content, string? binding) =>
        ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(new { content, binding }, JsonSerializerOptions.Web));
}
