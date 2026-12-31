using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    internal const string ToolCategoryDeleteImpactBasis = "tool-category-presentation-only";

    private async Task<BootstrapCompositionPreview> PreviewDeleteAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        if (selection.Composition is not null || selection.Profiles.Count != 0 || selection.Source is not null || selection.Variant is not null
            || selection.Bindings is { Count: > 0 } || selection.Applications is { Count: > 0 } || selection.Inputs is { Count: > 0 }
            || selection.ExpectedProfiles is { Count: > 0 })
            throw new DeclarativeBootstrapException("bootstrap_delete_selection_invalid");
        var target = options.Delete!.Target;
        var owner = DeleteOwner(selection.Target, target);
        try
        {
            using var actorScope = PushStagedActorScope(owner, actor, await ResolveTargetContextAsync(selection.Target, actor, cancellationToken));
            var category = await ReadDeleteCategoryAsync(target, cancellationToken);
            var revision = DeleteRevision(category);
            var impact = await ReadCategoryDeleteImpactAsync(target, revision, cancellationToken);
            var action = new BootstrapDeclarativePlanAction(Agentstration.ResourceGraph.ResourceGraph.Id(target.Address),
                BootstrapDeclarativeActionKind.Delete, target.Address.Address, owner, null, revision, category.Value.Governance,
                [], ["selected"])
            { Delete = new(target, ToolCategoryDeleteImpactBasis, impact) };
            var issue = DeleteImpactIssue(impact);
            var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, new(BootstrapProfileScope.Workspace, owner, null), null,
                [], [action], issue is null ? [] : [new(issue, action.Id)], cancellationToken);
            return new([], BootstrapProfileScope.Workspace, selection.Target, [], plan.Fingerprint, []) { DeclarativePlan = plan };
        }
        catch (BootstrapApprovedPreflightException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
    }

    private static ResourceScopeRef DeleteOwner(BootstrapApplicationTarget? selection, ResourceLifecycleTarget target)
    {
        if (selection is not { TenantId: { } tenant, WorkspaceId: { } workspace } || tenant == Guid.Empty || workspace == Guid.Empty
            || target is not { Address.Kind: ToolResourceKinds.ToolCategory, Version: null } || target.Uid == Guid.Empty
            || target.Address.ScopeRef != ResourceScopeRef.Workspace(workspace) || string.IsNullOrWhiteSpace(target.Address.Name))
            throw new DeclarativeBootstrapException("bootstrap_delete_selection_invalid");
        return target.Address.ScopeRef;
    }

    private async Task<BootstrapDeclarativeEffectReceipt> ExecuteDeleteAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action, string key, Guid actor,
        CancellationToken cancellationToken)
    {
        if (action.Delete is not { ImpactBasis: ToolCategoryDeleteImpactBasis } approval || planToolCategories is null)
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
        var impact = await ReadCategoryDeleteImpactAsync(target, revision, cancellationToken);
        if (DeleteImpactIssue(impact) is not null || impact.Digest != approval.ObservedGraph.Digest)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_impact_changed");

        await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
        await planToolCategories.DeleteApprovedAsync(owner, address.Namespace, address.Name, category.Value.Uid,
            category.Value.Generation, category.ETag, cancellationToken);
        return new(key, address, revision);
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

    private async Task<BootstrapUnlistImpact> ReadCategoryDeleteImpactAsync(ResourceLifecycleTarget target,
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

    private static BootstrapCompositionDependencyRevision DeleteRevision(StoredResource<ToolCategoryResource> category) =>
        new(category.Value.Uid, category.Value.Generation, category.ETag, null);
}
