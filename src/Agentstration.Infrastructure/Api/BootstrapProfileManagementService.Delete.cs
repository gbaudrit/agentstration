using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    internal const string ToolCategoryDeleteImpactBasis = "tool-category-presentation-only";
    internal const string PackDeleteImpactBasis = "pack-deployment-reverse-impact";
    internal const string PackToolCategoryDeleteImpactBasis = "pack-tool-category-presentation-only";
    internal const string PackSchemaDraftDeleteImpactBasis = "pack-schema-draft-unpublished";

    private async Task<BootstrapCompositionPreview> PreviewDeleteAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        if (selection.Composition is not null || selection.Profiles.Count != 0 || selection.Source is not null || selection.Variant is not null
            || selection.Bindings is { Count: > 0 } || selection.Applications is { Count: > 0 } || selection.Inputs is { Count: > 0 }
            || selection.ExpectedProfiles is { Count: > 0 })
            throw new DeclarativeBootstrapException("bootstrap_delete_selection_invalid");
        var request = options.Delete!;
        var target = request.Target;
        var owner = DeleteOwner(selection.Target, target, request.PackDeployment is not null);
        try
        {
            using var actorScope = PushStagedActorScope(owner, actor, await ResolveTargetContextAsync(selection.Target, actor, cancellationToken));
            var (revision, governance, approval) = request.PackDeployment is { } pack
                ? await ReadPackDeleteAsync(target, pack, cancellationToken) : await ReadToolCategoryDeleteAsync(target, cancellationToken);
            var action = new BootstrapDeclarativePlanAction(Agentstration.ResourceGraph.ResourceGraph.Id(target.Address),
                BootstrapDeclarativeActionKind.Delete, target.Address.Address, owner, null, revision, governance, [], ["selected"])
            { Delete = approval };
            var issue = request.PackDeployment is null ? DeleteImpactIssue(approval.ObservedGraph) : PackDeleteIssue(approval);
            var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, new(BootstrapProfileScope.Workspace, owner, null), null,
                [], [action], issue is null ? [] : [new(issue, action.Id)], cancellationToken);
            return new([], BootstrapProfileScope.Workspace, selection.Target, [], plan.Fingerprint, []) { DeclarativePlan = plan };
        }
        catch (BootstrapApprovedPreflightException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
    }

    private static ResourceScopeRef DeleteOwner(BootstrapApplicationTarget? selection, ResourceLifecycleTarget target, bool pack = false)
    {
        if (selection is not { TenantId: { } tenant, WorkspaceId: { } workspace } || tenant == Guid.Empty || workspace == Guid.Empty
            || target is not { Version: null } || !pack && target.Address.Kind != ToolResourceKinds.ToolCategory || target.Uid == Guid.Empty
            || target.Address.ScopeRef != ResourceScopeRef.Workspace(workspace) || string.IsNullOrWhiteSpace(target.Address.Kind)
            || string.IsNullOrWhiteSpace(target.Address.Name))
            throw new DeclarativeBootstrapException("bootstrap_delete_selection_invalid");
        return target.Address.ScopeRef;
    }

    private async Task<BootstrapDeclarativeEffectReceipt> ExecuteDeleteAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action, string key, Guid actor,
        CancellationToken cancellationToken)
    {
        if (action.Delete is { PackDeployment: { } pack } packApproval && HasNativePackDeleteImpact(packApproval))
            return await ExecutePackDefinitionDeleteAsync(application, claim, action, key, actor, packApproval, pack, cancellationToken);
        if (action.Delete is not { ImpactBasis: ToolCategoryDeleteImpactBasis, PackDeployment: null } approval || planToolCategories is null)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_unavailable");
        var target = approval.Target;
        var address = target.Address;
        var selection = application.Definition.Selection?.Target;
        var owner = DeleteOwner(selection, target);
        using var actorScope = PushStagedActorScope(owner, actor, await ResolveTargetContextAsync(selection, actor, cancellationToken));
        var category = await ReadDeleteCategoryAsync(target, cancellationToken);
        var revision = DeleteRevision(category);
        if (revision != action.ExpectedRevision || category.Value.Governance != action.ExpectedGovernance)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_target_changed");
        var impact = await ReadDeleteImpactAsync(target, revision, cancellationToken);
        if (DeleteImpactIssue(impact) is not null || impact.Digest != approval.ObservedGraph.Digest)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_impact_changed");

        await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
        await planToolCategories.DeleteApprovedAsync(owner, address.Namespace, address.Name, category.Value.Uid,
            category.Value.Generation, category.ETag, cancellationToken);
        return new(key, address, revision);
    }

    private async Task<BootstrapDeclarativeEffectReceipt> ExecutePackDefinitionDeleteAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action, string key, Guid actor,
        BootstrapDeleteApproval approval, BootstrapPackDeleteEvidence pack, CancellationToken cancellationToken)
    {
        if (packApplication is null || BuildPackRemovalReceipt(application, action, key) is not { } native)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_unavailable");
        var selection = application.Definition.Selection?.Target;
        var owner = DeleteOwner(selection, approval.Target, pack: true);
        using var actorScope = PushStagedActorScope(owner, actor, await ResolveTargetContextAsync(selection, actor, cancellationToken));
        var (revision, governance, current) = await ReadPackDeleteAsync(approval.Target, pack.Selection, cancellationToken);
        if (revision != action.ExpectedRevision || governance != action.ExpectedGovernance || current.PackDeployment != pack)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_target_changed");
        if (current.ImpactBasis != approval.ImpactBasis || PackDeleteIssue(current) is not null || current.ObservedGraph.Digest != approval.ObservedGraph.Digest)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_impact_changed");
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
        await packApplication.RemoveDefinitionAsync(pack, native, governance, cancellationToken);
        return new(key, approval.Target.Address, revision);
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ObservePackDeleteAsync(BootstrapApplicationResource application,
        BootstrapDeclarativePlanAction action, string key, Guid actor, CancellationToken cancellationToken)
    {
        if (packApplication is null || packDeleteScopes is null
            || action.Delete is not { PackDeployment: { } pack } approval || !HasNativePackDeleteImpact(approval)
            || BuildPackRemovalReceipt(application, action, key) is not { } native)
            return null;
        var selection = application.Definition.Selection?.Target;
        var owner = DeleteOwner(selection, approval.Target, pack: true);
        using var actorScope = PushStagedActorScope(owner, actor, await ResolveTargetContextAsync(selection, actor, cancellationToken));
        if (!await packDeleteScopes.CanWriteAsync(owner, AuthorizationPermissions.ResourcesDelete, cancellationToken)) return null;
        return await packApplication.HasDefinitionRemovalAsync(pack, native, cancellationToken)
            ? new(key, approval.Target.Address, action.ExpectedRevision) : null;
    }

    private static PackDefinitionRemovalReceipt? BuildPackRemovalReceipt(BootstrapApplicationResource application,
        BootstrapDeclarativePlanAction action, string key) =>
        application.Definition.DeclarativeExecution is { } execution
        && action.Delete is { PackDeployment: { } pack } approval && HasNativePackDeleteImpact(approval)
        && action.ExpectedRevision is { Generation: >= 1 } revision && revision.Generation is { } generation && revision.ETag is { } etag
            ? new(execution.ApplicationId, key, pack.Selection.DeploymentUid, pack.Selection.ProfileDeploymentUid, pack.ActiveApplicationUid,
                pack.DeploymentETag, new(revision.Uid, approval.Target.Address.ScopeRef, approval.Target.Address.Namespace,
                    approval.Target.Address.Kind, approval.Target.Address.Name, generation, null, etag))
            : null;

    private async Task<(BootstrapCompositionDependencyRevision Revision, ResourceGovernance Governance, BootstrapDeleteApproval Approval)>
        ReadToolCategoryDeleteAsync(ResourceLifecycleTarget target, CancellationToken cancellationToken)
    {
        var category = await ReadDeleteCategoryAsync(target, cancellationToken);
        var revision = DeleteRevision(category);
        var impact = await ReadDeleteImpactAsync(target, revision, cancellationToken);
        return (revision, category.Value.Governance, new(target, ToolCategoryDeleteImpactBasis, impact));
    }

    private async Task<(BootstrapCompositionDependencyRevision Revision, ResourceGovernance Governance, BootstrapDeleteApproval Approval)>
        ReadPackDeleteAsync(ResourceLifecycleTarget target, BootstrapPackDeleteSelection selection, CancellationToken cancellationToken)
    {
        var address = target.Address;
        if (selection.DeploymentUid == Guid.Empty || selection.ProfileDeploymentUid == Guid.Empty
            || selection.Identity.Publisher is not { Length: > 0 and <= 60 } publisher
            || selection.Identity.Name is not { Length: > 0 and <= 60 } name
            || !string.Equals(address.Namespace.Value, $"{publisher}.{name}", StringComparison.Ordinal))
            throw new BootstrapApprovedPreflightException("bootstrap_delete_selection_invalid");
        if (packApplication is null || packDeleteScopes is null)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_unavailable");
        if (!await packDeleteScopes.CanWriteAsync(address.ScopeRef, AuthorizationPermissions.ResourcesDelete, cancellationToken))
            throw new BootstrapApprovedPreflightException("bootstrap_delete_authority_required");
        if (await ReadPlanResourceAsync(address, cancellationToken) is not { Revision: { Generation: >= 1, Version: null } revision } current
            || revision.Uid != target.Uid || string.IsNullOrWhiteSpace(revision.ETag))
            throw new BootstrapApprovedPreflightException("bootstrap_delete_target_changed");
        var evidence = await packApplication.ReadPackDeleteEvidenceAsync(selection, target, revision, current.Governance, cancellationToken);
        var basis = PackDeleteImpactBasis;
        if (packApplication.SupportsDefinitionRemoval && address.Kind == ToolResourceKinds.ToolCategory)
            basis = PackToolCategoryDeleteImpactBasis;
        if (packApplication.SupportsDefinitionRemoval && address.Kind == SchemaResourceKinds.Schema && planSchemas is not null)
        {
            // Native Schema consumers bind to immutable versions. The write transaction checks
            // this same complete version set while excluding concurrent publication of the draft.
            if (await planSchemas.HasPublicationsAsync(new(target.Uid, address.ScopeRef, address.Namespace,
                    address.Kind, address.Name, revision.Generation!.Value, null, revision.ETag!), cancellationToken))
                throw new BootstrapApprovedPreflightException("bootstrap_delete_in_use");
            basis = PackSchemaDraftDeleteImpactBasis;
        }
        var impact = await ReadDeleteImpactAsync(target, revision, cancellationToken);
        return (revision, current.Governance, new(target, basis, impact) { PackDeployment = evidence });
    }

    private async Task<StoredResource<ToolCategoryResource>> ReadDeleteCategoryAsync(ResourceLifecycleTarget target, CancellationToken cancellationToken)
    {
        if (planToolCategories is null)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_unavailable");
        var address = target.Address;
        if (!await planToolCategories.CanDeleteAsync(address.ScopeRef, cancellationToken))
            throw new BootstrapApprovedPreflightException("bootstrap_delete_authority_required");
        var stored = await planToolCategories.GetExactAsync(address.ScopeRef, address.Namespace, address.Name, cancellationToken);
        if (stored?.Value is not { } category || category.Uid != target.Uid || category.ScopeRef != address.ScopeRef || category.Address != address.Address
            || category.Generation < 1 || string.IsNullOrWhiteSpace(stored.ETag))
            throw new BootstrapApprovedPreflightException("bootstrap_delete_target_changed");
        if (category.Governance is not { Origin.Kind: ResourceOriginKind.User, IsManaged: false })
            throw new BootstrapApprovedPreflightException("bootstrap_delete_authority_required");
        return stored;
    }

    private async Task<BootstrapUnlistImpact> ReadDeleteImpactAsync(ResourceLifecycleTarget target,
        BootstrapCompositionDependencyRevision revision, CancellationToken cancellationToken)
    {
        if (lifecycleImpact is null) throw new BootstrapApprovedPreflightException("bootstrap_delete_impact_unavailable");
        var address = target.Address;
        var identity = new SystemGraphIdentity(target.Uid, address.ScopeRef, address.Namespace, address.Kind, address.Name);
        var root = SystemGraphIds.Definition(target.Uid);
        try
        {
            var observed = await lifecycleImpact.AnalyzeAsync(new(root), cancellationToken);
            if (!observed.Nodes.Any(node => node.Id == root && node.Identity == identity && node.State == "definition"
                && node.Evidence is { } evidence && evidence.Generation == revision.Generation && evidence.ETag == revision.ETag))
                throw new BootstrapApprovedPreflightException("bootstrap_delete_impact_unavailable");

            var digest = Digest(new { Root = root, observed.Nodes, observed.Paths, observed.Truncated, observed.HasCycles, observed.GloballyComplete, observed.Limitations });
            return new(root, digest, observed.Paths.Select(path => new BootstrapUnlistImpactPath(path.Nodes, path.Assessment)).ToArray(),
                observed.Truncated, observed.HasCycles, observed.GloballyComplete, observed.Limitations);
        }
        catch (SystemGraphException exception) { throw new BootstrapApprovedPreflightException("bootstrap_delete_impact_unavailable", exception); }
    }

    // ToolCategory only groups Tools for presentation. Runtime, publications and admitted runs never select a category.
    // The independently authorized graph checks the exact target and rejects contradictory evidence or an incomplete traversal.
    internal static string? DeleteImpactIssue(BootstrapUnlistImpact impact) => impact.Truncated || impact.HasCycles
        ? "bootstrap_delete_impact_unknown" : impact.Paths.Count > 0 ? "bootstrap_delete_in_use" : null;

    internal static bool HasNativePackDeleteImpact(BootstrapDeleteApproval approval) => approval switch
    {
        { ImpactBasis: PackToolCategoryDeleteImpactBasis, Target.Address.Kind: ToolResourceKinds.ToolCategory } => true,
        { ImpactBasis: PackSchemaDraftDeleteImpactBasis, Target.Address.Kind: SchemaResourceKinds.Schema } => true,
        _ => false
    };

    internal static string? PackDeleteIssue(BootstrapDeleteApproval approval) => DeleteImpactIssue(approval.ObservedGraph)
        ?? (HasNativePackDeleteImpact(approval)
            ? null : !approval.ObservedGraph.GloballyComplete ? "bootstrap_delete_impact_unknown" : "bootstrap_delete_unavailable");

    private static BootstrapCompositionDependencyRevision DeleteRevision(StoredResource<ToolCategoryResource> category) =>
        new(category.Value.Uid, category.Value.Generation, category.ETag, null);
}
