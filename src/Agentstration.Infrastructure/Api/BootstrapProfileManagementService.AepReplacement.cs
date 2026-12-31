using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private const string AepReplacementInvalid = "bootstrap_aep_replacement_selection_invalid";
    private const string AepReplacementAuthorityRequired = "bootstrap_aep_replacement_authority_required";

    private async Task<BootstrapCompositionPreview> PreviewAepReplacementAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, BootstrapReplacementRequest replacement, Guid actor, CancellationToken cancellationToken)
    {
        var target = replacement.Predecessor;
        var owner = UnlistOwner(selection.Target, target);
        if (replacement is not { AepPredecessor: { } predecessor, SchemaMigration: null, SuccessorPublicationVersion: null }
            || selection.Composition is not { Profiles: [], UnitRoots: [var successor], Selections: null or [], DependencyCandidates: null or [] }
            || selection.Profiles is not [] || selection.Source is not null || selection.Variant is not null
            || selection.Bindings is { Count: > 0 } || selection.Applications is { Count: > 0 } || selection.Inputs is { Count: > 0 }
            || selection.ExpectedProfiles is { Count: > 0 } || successor.Reference?.Manifest is not { } identity
            || !IsAepReplacementPair(target, predecessor, new(owner, identity.Namespace, identity.Kind, identity.Name), successor))
            throw new DeclarativeBootstrapException(AepReplacementInvalid);

        var creationOptions = options with { Replace = null };
        var preview = await PreviewDeclarativePlanAsync(selection with { DeclarativePlanOptions = creationOptions }, creationOptions, actor, cancellationToken);
        var creationPlan = preview.DeclarativePlan!;
        if (creationPlan is not
            {
                Actions: [
                {
                    Kind: BootstrapDeclarativeActionKind.Create, Deferred: false, DependsOn: [], ExpectedPack: null,
                    Manifest: { Catalog: { } unit, ManagementIntent: ResourceManifestManagementIntent.ExtensionManaged } manifest
                } creation], Profiles: []
            }
            || unit != successor || !IsAepReplacementPair(target, predecessor, manifest.Target, unit)
            || creationPlan.Target.ExistingScope != owner || preview.Inputs.Count != 0 || !preview.CanApply)
            throw new DeclarativeBootstrapException(AepReplacementInvalid);

        try
        {
            using var actorScope = PushStagedActorScope(owner, actor, await ResolveTargetContextAsync(selection.Target, actor, cancellationToken));
            var withdrawal = await ReadUnlistPlanActionAsync(target, cancellationToken, predecessor);
            withdrawal = withdrawal with
            {
                DependsOn = [creation.Id],
                Reasons = ["replacement"],
                Unlist = withdrawal.Unlist! with { SuccessorActionId = creation.Id }
            };
            var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, creationPlan.Target, preview.ActiveVariant,
                creationPlan.Profiles, [creation, withdrawal], creationPlan.Issues, cancellationToken, creationPlan.NativeEvidenceDigest);
            return preview with { Digest = plan.Fingerprint, DeclarativePlan = plan };
        }
        catch (BootstrapApprovedPreflightException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
    }

    internal static bool IsAepReplacementPair(ResourceLifecycleTarget predecessor, BootstrapCatalogUnitPin oldUnit,
        ScopedResourceAddress successor, BootstrapCatalogUnitPin newUnit) =>
        predecessor.Version is null && predecessor.Uid != Guid.Empty && predecessor.Address.ScopeRef == successor.ScopeRef
        && predecessor.Address != successor && IsAepTypeUnit(predecessor.Address, oldUnit) && IsAepTypeUnit(successor, newUnit)
        && oldUnit.Aep!.Installation == newUnit.Aep!.Installation && oldUnit.Aep.Namespace == newUnit.Aep.Namespace
        && oldUnit.Reference.Catalog == newUnit.Reference.Catalog;

    private static bool IsAepTypeUnit(ScopedResourceAddress address, BootstrapCatalogUnitPin unit) =>
        address.Kind == ConnectedServiceResourceKinds.ConnectedServiceType
        && unit is
        {
            Aep.Installation: { } installation, LocalInstallationUid: null, Source: null, ProvisionalAep: null,
            Reference: { Catalog: { } catalogue, Manifest: { } manifest }
        }
        && installation.ExtensionId == address.Namespace.Value && catalogue.Provider == $"aep.{address.Namespace.Value}"
        && manifest.Kind == address.Kind && manifest.Namespace == address.Namespace && manifest.Name == address.Name;

    private Task<UnlistTarget> ReadReplacementUnlistTargetAsync(ResourceLifecycleTarget target, BootstrapCatalogUnitPin? predecessor,
        CancellationToken cancellationToken) => predecessor is null ? ReadUnlistTargetAsync(target, cancellationToken)
        : WithAepPredecessorAuthorityAsync(target, predecessor,
            (authority, ct) => ReadUnlistTargetAsync(target, ct, authority), cancellationToken);

    private async Task<T> WithAepPredecessorAuthorityAsync<T>(ResourceLifecycleTarget target, BootstrapCatalogUnitPin pin,
        Func<ResourceGovernance, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        if (managedTypes is null || planGovernance is null || target.Version is not null || !IsAepTypeUnit(target.Address, pin))
            throw new BootstrapApprovedPreflightException(AepReplacementAuthorityRequired);
        var publication = new BootstrapCompositionRootEvidence(target.Address, pin.ContentDigest, pin,
            ManagementIntent: ResourceManifestManagementIntent.ExtensionManaged);
        var (native, authority) = await managedTypes.VerifyReplacementTypeAsync(publication, cancellationToken);
        if (native.Value.Uid != target.Uid || native.Value.Governance.AppliedBy is not { } applied
            || applied.ApplicationId == Guid.Empty || applied.TargetScope != target.Address.ScopeRef)
            throw new BootstrapApprovedPreflightException(AepReplacementAuthorityRequired);

        var owner = target.Address.ScopeRef;
        var history = await store.GetExactAsync<BootstrapApplicationResource>(
            new(owner, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, applied.ApplicationId.ToString("N")), cancellationToken);
        if (history?.Value.Definition is not { Status: BootstrapApplicationStatus.Succeeded, DeclarativeExecution: { } creation }
            || creation.ApplicationId != applied.ApplicationId || creation.ApprovedPlan.Target.ExistingScope != owner
            || creation.ApprovedPlan.Actions.SingleOrDefault(action => action.Manifest?.Target == target.Address) is not
            { Kind: BootstrapDeclarativeActionKind.Create, Manifest: { Catalog: { } original, ManagementIntent: ResourceManifestManagementIntent.ExtensionManaged } } prior
            || original != pin || creation.Steps.SingleOrDefault(step => step.Id == prior.Id) is not
            { State: BootstrapDeclarativeStepState.Committed, Receipt: { } receipt } step
            || receipt.ActionKey != step.Key || receipt.Address != target.Address || receipt.Revision != TypeRevision(native))
            throw new BootstrapApprovedPreflightException(AepReplacementAuthorityRequired);

        using var management = planGovernance.PushExact(authority, target.Address);
        return await operation(authority, cancellationToken);
    }

    private async Task RequireAepReplacementSuccessorAsync(BootstrapDeclarativeExecution execution, BootstrapUnlistApproval approval,
        CancellationToken cancellationToken)
    {
        var successor = execution.ApprovedPlan.Actions.SingleOrDefault(action => action.Id == approval.SuccessorActionId);
        if (managedTypes is null || lifecycleState is null || successor is not
            {
                Kind: BootstrapDeclarativeActionKind.Create,
                Manifest: { Catalog: { } unit, ManagementIntent: ResourceManifestManagementIntent.ExtensionManaged } manifest
            }
            || !IsAepReplacementPair(approval.Target, approval.AepPredecessor!, manifest.Target, unit)
            || execution.Steps.SingleOrDefault(candidate => candidate.Id == successor.Id) is not
            { State: BootstrapDeclarativeStepState.Committed, Receipt: { } receipt } step
            || receipt.ActionKey != step.Key || receipt.Address != manifest.Target)
            throw new BootstrapApprovedPreflightException("bootstrap_replacement_successor_unconfirmed");

        var (native, _) = await managedTypes.VerifyReplacementTypeAsync(manifest, cancellationToken);
        var target = new ResourceLifecycleTarget(native.Value.Uid, manifest.Target);
        if (native.Value.Uid == approval.Target.Uid || receipt.Revision != TypeRevision(native)
            || native.Value.Governance.AppliedBy is not { } applied || applied.ApplicationId != execution.ApplicationId
            || applied.TargetScope != target.Address.ScopeRef || (await lifecycleState.GetAsync(target, cancellationToken))?.State.IsListed == false)
            throw new BootstrapApprovedPreflightException("bootstrap_replacement_successor_changed");
    }

    private static BootstrapCompositionDependencyRevision TypeRevision(StoredResource<ConnectedServiceTypeResource> stored) =>
        new(stored.Value.Uid, stored.Value.Generation, stored.ETag, null);
}
