using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Flows;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;
using CatalogueOperation = Agentstration.ResourceManagement.Contracts.ResourceLifecycleOperation;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapCompositionPreview> PreviewUnlistAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        var unlist = options.Unlist!;
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        if (options.Mode != BootstrapDeclarativeSelectionMode.Explicit || options.PlannedWorkspace is not null || options.AepPolicy is not null
            || selection.Composition is not null || selection.Profiles.Count != 0 || selection.Source is not null || selection.Variant is not null
            || selection.Bindings is { Count: > 0 } || selection.Applications is { Count: > 0 } || selection.Inputs is { Count: > 0 }
            || selection.ExpectedProfiles is { Count: > 0 })
            throw new DeclarativeBootstrapException("bootstrap_unlist_selection_invalid");
        var owner = UnlistOwner(selection.Target, unlist.Target);
        var scope = owner.Kind switch
        {
            ResourceScopeKind.Workspace => BootstrapProfileScope.Workspace,
            ResourceScopeKind.Tenant => BootstrapProfileScope.Tenant,
            _ => BootstrapProfileScope.Instance
        };
        try
        {
            using var actorScope = PushStagedActorScope(owner, actor, await ResolveTargetContextAsync(selection.Target, actor, cancellationToken));
            var action = await ReadUnlistPlanActionAsync(unlist.Target, cancellationToken);
            var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, new(scope, owner, null), null, [], [action], [], cancellationToken);
            return new([], scope, selection.Target, [], plan.Fingerprint, []) { DeclarativePlan = plan };
        }
        catch (BootstrapApprovedPreflightException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
    }

    private async Task<BootstrapDeclarativePlanAction> ReadUnlistPlanActionAsync(ResourceLifecycleTarget target, CancellationToken cancellationToken,
        BootstrapCatalogUnitPin? aepPredecessor = null)
    {
        var current = await ReadReplacementUnlistTargetAsync(target, aepPredecessor, cancellationToken);
        if (!current.State.IsListed) throw new BootstrapApprovedPreflightException("bootstrap_unlist_already_unlisted");
        var impact = await ReadUnlistImpactAsync(target, current, cancellationToken);
        var actionId = target.Version is null ? Agentstration.ResourceGraph.ResourceGraph.Id(target.Address) : impact.Root;
        return new(actionId, BootstrapDeclarativeActionKind.Unlist, target.Address.Address, target.Address.ScopeRef,
            null, current.Revision, current.Governance, [], ["selected"])
        {
            Unlist = new(target, current.ETag, LifecycleDigest(current.State with { IsListed = false }), impact) { AepPredecessor = aepPredecessor }
        };
    }

    private static ResourceScopeRef UnlistOwner(BootstrapApplicationTarget? selection, ResourceLifecycleTarget target)
    {
        var owner = selection switch
        {
            null => ResourceScopeRef.Instance,
            { TenantId: { } tenant, WorkspaceId: { } workspace } when tenant != Guid.Empty && workspace != Guid.Empty => ResourceScopeRef.Workspace(workspace),
            { TenantId: { } tenant, WorkspaceId: null } when tenant != Guid.Empty => ResourceScopeRef.Tenant(tenant),
            _ => throw new DeclarativeBootstrapException("bootstrap_unlist_selection_invalid")
        };
        if (target is not { Uid: var uid, Version: var version, Address: { } address } || uid == Guid.Empty || address.ScopeRef != owner
            || string.IsNullOrWhiteSpace(address.Kind) || string.IsNullOrWhiteSpace(address.Name)
            || (address.Kind is ResourceLifecycleKinds.FlowVersion or SchemaResourceKinds.SchemaVersion
                ? string.IsNullOrWhiteSpace(version) || version.Length > 128
                : version is not null))
            throw new DeclarativeBootstrapException("bootstrap_unlist_selection_invalid");
        return owner;
    }

    private async Task<BootstrapDeclarativeEffectReceipt> ExecuteUnlistAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecution execution,
        BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action, string key, Guid actor, CancellationToken cancellationToken)
    {
        var approval = action.Unlist ?? throw new BootstrapApprovedPreflightException("bootstrap_unlist_selection_invalid");
        using var actorScope = PushStagedActorScope(approval.Target.Address.ScopeRef, actor,
            await ResolveTargetContextAsync(application.Definition.Selection?.Target, actor, cancellationToken));
        var migration = ReplacementSchemaMigration(execution, approval);
        if (migration is null)
            await VerifyUnlistPreflightAsync(action, cancellationToken);
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
        await RequireReplacementSuccessorAsync(execution, approval, cancellationToken);
        await VerifyUnlistTargetAsync(action, cancellationToken);
        if (migration is not null) await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
        return approval.AepPredecessor is { } predecessor
            ? await WithAepPredecessorAuthorityAsync(approval.Target, predecessor, async (authority, token) =>
            {
                await RequireDeclarativeFenceAsync(application, claim, token);
                await VerifyUnlistTargetAsync(action, token, authority);
                return await ChangeAndConfirmAsync(token, authority);
            }, cancellationToken)
            : await ChangeAndConfirmAsync(cancellationToken);

        async Task<BootstrapDeclarativeEffectReceipt> ChangeAndConfirmAsync(CancellationToken token, ResourceGovernance? activeAuthority = null)
        {
            var changed = await resourceLifecycle!.ChangeAsync(new(approval.Target, CatalogueOperation.Unlist), approval.ExpectedLifecycleETag, token);
            BootstrapDeclarativeEffectReceipt? result;
            try { result = await ObserveUnlistAsync(action, key, observed: false, token, activeAuthority); }
            catch (BootstrapApprovedPreflightException) when (activeAuthority is not null)
            { throw new ResourceConcurrencyException("The approved unlist effect changed before its receipt could be confirmed."); }
            if (result?.Unlist?.LifecycleETag != changed.ETag || result is null)
                throw new ResourceConcurrencyException("The approved unlist effect changed before its receipt could be confirmed.");
            return result;
        }
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ObserveUnlistAsync(BootstrapDeclarativePlanAction action,
        string key, bool observed, CancellationToken cancellationToken, ResourceGovernance? activeAuthority = null)
    {
        if (action.Unlist is not { } approval) return null;
        var current = activeAuthority is null ? await ReadReplacementUnlistTargetAsync(approval.Target, approval.AepPredecessor, cancellationToken)
            : await ReadUnlistTargetAsync(approval.Target, cancellationToken, activeAuthority);
        if (current.Revision != action.ExpectedRevision || current.Governance != action.ExpectedGovernance
            || current.State.IsListed || LifecycleDigest(current.State) != approval.ExpectedUnlistedStateDigest
            || string.IsNullOrWhiteSpace(current.ETag) || current.ETag == approval.ExpectedLifecycleETag)
            return null;
        return new(key, approval.Target.Address, current.Revision) { Unlist = new(current.ETag, observed) };
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ReconcileUnlistAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, string key, Guid actor, CancellationToken cancellationToken)
    {
        if (action.Unlist is not { } approval) return null;
        try
        {
            using var actorScope = PushStagedActorScope(approval.Target.Address.ScopeRef, actor,
                await ResolveTargetContextAsync(application.Definition.Selection?.Target, actor, cancellationToken));
            await RequireReplacementSuccessorAsync(execution, approval, cancellationToken);
            return await ObserveUnlistAsync(action, key, observed: true, cancellationToken);
        }
        catch (Exception exception) when (exception is BootstrapApprovedPreflightException or DeclarativeBootstrapException or ResourceScopeAccessDeniedException)
        { return null; }
    }

    private async Task VerifyUnlistResumeAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecution execution,
        Guid actor, CancellationToken cancellationToken)
    {
        var action = execution.ApprovedPlan.Actions.SingleOrDefault(candidate => candidate.Kind == BootstrapDeclarativeActionKind.Unlist);
        if (action?.Unlist is not { } approval) return;
        var step = execution.Steps.Single(candidate => candidate.Id == action.Id);
        if (step.State is BootstrapDeclarativeStepState.Running or BootstrapDeclarativeStepState.Uncertain)
        {
            if (await ReconcileUnlistAsync(application, execution, action, step.Key, actor, cancellationToken) is null)
                throw new DeclarativeBootstrapException("bootstrap_execution_reconciliation_required");
        }
        else if (step.State is BootstrapDeclarativeStepState.Pending or BootstrapDeclarativeStepState.AwaitingProvider)
        {
            // A predecessor change must not prevent read-only recovery of a previously attempted creation.
            if (approval.SuccessorActionId is { } successor && execution.Steps.Single(candidate => candidate.Id == successor).State != BootstrapDeclarativeStepState.Committed)
                return;
            if (approval.SuccessorPublicationActionId is { } publication && execution.Steps.Single(candidate => candidate.Id == publication).State != BootstrapDeclarativeStepState.Committed)
                return;
            try
            {
                var migration = ReplacementSchemaMigration(execution, approval);
                if (migration is not null && execution.Steps.Single(candidate => candidate.Id == migration.Id).State != BootstrapDeclarativeStepState.Committed)
                    return;
                using var actorScope = PushStagedActorScope(approval.Target.Address.ScopeRef, actor,
                    await ResolveTargetContextAsync(application.Definition.Selection?.Target, actor, cancellationToken));
                if (migration is null) await VerifyUnlistPreflightAsync(action, cancellationToken);
                else await VerifyUnlistTargetAsync(action, cancellationToken);
                await RequireReplacementSuccessorAsync(execution, approval, cancellationToken);
            }
            catch (BootstrapApprovedPreflightException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
        }
    }

    private async Task VerifyUnlistPreflightAsync(BootstrapDeclarativePlanAction action, CancellationToken cancellationToken)
    {
        var current = await VerifyUnlistTargetAsync(action, cancellationToken);
        var approval = action.Unlist!;
        var impact = await ReadUnlistImpactAsync(approval.Target, current, cancellationToken);
        if (impact.Digest != approval.Impact.Digest)
            throw new BootstrapApprovedPreflightException("bootstrap_unlist_impact_changed");
    }

    private async Task<UnlistTarget> VerifyUnlistTargetAsync(BootstrapDeclarativePlanAction action, CancellationToken cancellationToken,
        ResourceGovernance? activeAuthority = null)
    {
        var approval = action.Unlist ?? throw new BootstrapApprovedPreflightException("bootstrap_unlist_selection_invalid");
        var current = activeAuthority is null ? await ReadReplacementUnlistTargetAsync(approval.Target, approval.AepPredecessor, cancellationToken)
            : await ReadUnlistTargetAsync(approval.Target, cancellationToken, activeAuthority);
        if (current.Revision != action.ExpectedRevision || current.Governance != action.ExpectedGovernance || !current.State.IsListed
            || current.ETag != approval.ExpectedLifecycleETag || LifecycleDigest(current.State with { IsListed = false }) != approval.ExpectedUnlistedStateDigest)
            throw new BootstrapApprovedPreflightException("bootstrap_unlist_target_changed");
        return current;
    }

    private async Task<UnlistTarget> ReadUnlistTargetAsync(ResourceLifecycleTarget target, CancellationToken cancellationToken,
        ResourceGovernance? expectedAuthority = null)
    {
        if (resourceLifecycle is null || lifecycleState is null || lifecycleIdentities is null)
            throw new BootstrapApprovedPreflightException("bootstrap_unlist_unavailable");
        try
        {
            var visible = await resourceLifecycle.GetAsync(target.Uid, target.Version, cancellationToken);
            var native = await lifecycleIdentities.GetLifecycleIdentityAsync(target.Uid, target.Version, cancellationToken);
            if (visible.State.Target != target || native is null || native.Identity.Uid != target.Uid
                || new ScopedResourceAddress(native.Identity.ScopeRef, native.Identity.Namespace, native.Identity.Kind, native.Identity.Name) != target.Address
                || native.Version != target.Version || (target.Version is not null && native.Identity.Version != target.Version)
                || string.IsNullOrWhiteSpace(native.Identity.ETag)
                || native.Identity.Generation < (target.Version is null ? 1 : 0))
                throw new BootstrapApprovedPreflightException("bootstrap_unlist_target_changed");
            if (!visible.CanManage || native.Governance.ManagedBy is not null
                && ((native.Governance with { AppliedBy = null }) != expectedAuthority
                    || planGovernance?.CurrentFor(target.Address) != expectedAuthority))
                throw new BootstrapApprovedPreflightException("bootstrap_unlist_authority_required");
            var state = await lifecycleState.GetAsync(target, cancellationToken);
            if (state?.ETag != visible.ETag || state is not null && state.State.Target != target)
                throw new BootstrapApprovedPreflightException("bootstrap_unlist_target_changed");
            var schema = target.Address.Kind == SchemaResourceKinds.SchemaVersion
                ? await ReadUnlistSchemaPublicationAsync(target, native.Identity, cancellationToken)
                : null;
            return new(new(native.Identity.Uid, native.Identity.Generation, native.Identity.ETag, native.Version),
                native.Governance, state?.State ?? new(target), state?.ETag, schema);
        }
        catch (ResourceLifecycleException exception) { throw new BootstrapApprovedPreflightException(exception.Code, exception); }
    }

    private async Task<UnlistSchemaPublication> ReadUnlistSchemaPublicationAsync(ResourceLifecycleTarget target,
        ResourceIdentitySnapshot identity, CancellationToken cancellationToken)
    {
        var publication = await store.GetExactAsync<SchemaVersionResource>(target.Address, cancellationToken);
        if (publication is null || publication.Value.Uid != target.Uid || publication.ETag != identity.ETag
            || publication.Value.Version != target.Version || publication.Value.SchemaNamespace != target.Address.Namespace
            || target.Address.Name != SchemaManagementService.VersionResourceName(publication.Value.SchemaName, publication.Value.Version))
            throw new BootstrapApprovedPreflightException("bootstrap_unlist_target_changed");

        var version = publication.Value;
        var owner = new ScopedResourceAddress(target.Address.ScopeRef, version.SchemaNamespace, SchemaResourceKinds.Schema, version.SchemaName);
        var schema = await store.GetExactAsync<SchemaResource>(owner, cancellationToken);
        if (schema is null || schema.Value.Uid != version.SchemaUid)
            throw new BootstrapApprovedPreflightException("bootstrap_unlist_target_changed");
        if (schema.Value.Governance.ManagedBy is not null)
            throw new BootstrapApprovedPreflightException("bootstrap_unlist_authority_required");

        return new(new(version.SchemaUid, owner.ScopeRef, owner.Namespace, owner.Kind, owner.Name), version.SchemaGeneration);
    }

    private async Task<BootstrapUnlistImpact> ReadUnlistImpactAsync(ResourceLifecycleTarget target,
        UnlistTarget current, CancellationToken cancellationToken)
    {
        if (lifecycleImpact is null) throw new BootstrapApprovedPreflightException("bootstrap_unlist_impact_unavailable");
        var version = target.Version;
        var graphIdentity = current.Schema?.Owner ?? new SystemGraphIdentity(target.Uid, target.Address.ScopeRef, target.Address.Namespace,
            version is null ? target.Address.Kind : FlowResourceKinds.Flow, target.Address.Name);
        var root = version is null ? SystemGraphIds.Definition(target.Uid) : SystemGraphIds.Publication(graphIdentity.ResourceUid, version);
        try
        {
            var impact = await lifecycleImpact.AnalyzeAsync(new(root), cancellationToken);
            var observed = impact.Nodes.SingleOrDefault(node => node.Id == root && node.Identity == graphIdentity);
            if (observed is null || version is not null && (observed.State != "publication" || observed.Evidence is not { } evidence
                || evidence.Publication != version || evidence.ETag != current.Revision.ETag
                || current.Schema is { } schema && (evidence.PublicationUid != target.Uid || evidence.Generation != schema.Generation)))
                throw new BootstrapApprovedPreflightException("bootstrap_unlist_impact_unavailable");
            // Only exact Schema publication approvals use the new native publication ETag in their impact digest.
            var nodes = current.Schema is not null ? impact.Nodes : impact.Nodes.Select(node =>
                node is { Identity.Kind: SchemaResourceKinds.Schema, State: "publication", Evidence: { } schemaEvidence }
                    ? node with { Evidence = schemaEvidence with { ETag = null } }
                    : node).ToArray();
            var digest = Digest(new { Root = root, Nodes = nodes, impact.Paths, impact.Truncated, impact.HasCycles, impact.GloballyComplete, impact.Limitations });
            return new(root, digest, impact.Paths.Select(path => new BootstrapUnlistImpactPath(path.Nodes, path.Assessment)).ToArray(),
                impact.Truncated, impact.HasCycles, impact.GloballyComplete, impact.Limitations);
        }
        catch (SystemGraphException exception) { throw new BootstrapApprovedPreflightException(exception.Code, exception); }
    }

    private static string LifecycleDigest(ResourceLifecycleState state) => Digest(state);

    private static string Digest<T>(T value) => ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));

    private sealed record UnlistTarget(BootstrapCompositionDependencyRevision Revision, ResourceGovernance Governance,
        ResourceLifecycleState State, string? ETag, UnlistSchemaPublication? Schema);

    private sealed record UnlistSchemaPublication(SystemGraphIdentity Owner, long Generation);
}
