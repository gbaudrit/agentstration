using Agentstration.Bootstrap.Contracts;
using Agentstration.DependencyGraph;
using Agentstration.Identity.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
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
    internal const string PackLocalStorageDeleteImpactBasis = "pack-local-storage-content-disabled";
    internal const string PackStoreProfileDraftDeleteImpactBasis = "pack-store-profile-draft-unpublished";

    private async Task<BootstrapCompositionPreview> PreviewDeleteAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        if (selection.Composition is not null || selection.Profiles.Count != 0 || selection.Source is not null || selection.Variant is not null
            || selection.Bindings is { Count: > 0 } || selection.Applications is { Count: > 0 } || selection.Inputs is { Count: > 0 }
            || selection.ExpectedProfiles is { Count: > 0 })
            throw new DeclarativeBootstrapException("bootstrap_delete_selection_invalid");
        var request = options.Delete!;
        var targets = DeleteTargets(request);
        var owner = DeleteOwner(selection.Target, request.Target, request.PackDeployment is not null);
        foreach (var target in targets.Keys) _ = DeleteOwner(selection.Target, target, request.PackDeployment is not null);
        try
        {
            using var actorScope = PushStagedActorScope(owner, actor, await ResolveTargetContextAsync(selection.Target, actor, cancellationToken));
            var actions = new List<BootstrapDeclarativePlanAction>(targets.Count);
            foreach (var (target, supplier) in targets)
            {
                var (revision, governance, approval) = supplier is { } pack
                    ? await ReadPackDeleteAsync(target, pack, cancellationToken) : await ReadToolCategoryDeleteAsync(target, cancellationToken);
                actions.Add(new(Agentstration.ResourceGraph.ResourceGraph.Id(target.Address), BootstrapDeclarativeActionKind.Delete,
                    target.Address.Address, owner, null, revision, governance, [], ["selected"])
                { Delete = approval });
            }
            var issues = new List<BootstrapDeclarativePlanIssue>();
            var byUid = actions.ToDictionary(action => action.Delete!.Target.Uid);
            var edges = new List<DependencyEdge<string>>();
            foreach (var action in actions)
            {
                var approval = action.Delete!;
                var selectedConsumers = (approval.NativeImpact?.Consumers ?? [])
                    .Where(native => byUid.TryGetValue(native.Uid, out var consumer) && MatchesRemovalConsumer(consumer, native)).ToArray();
                var issue = approval.PackDeployment is null ? DeleteImpactIssue(approval.ObservedGraph)
                    : PackDeleteIssue(approval, selectedConsumers, action.ExpectedRevision!.Generation);
                if (issue is not null) issues.Add(new(issue, action.Id));
                edges.AddRange(selectedConsumers.Select(native => new DependencyEdge<string>(action.Id, byUid[native.Uid].Id)));
            }
            if (actions.Count > 1)
            {
                if (actions.Select(action => (action.Delete!.PackDeployment?.ActiveApplicationUid, action.Delete!.PackDeployment?.DeploymentETag))
                    .Distinct().Skip(1).Any())
                    throw new BootstrapApprovedPreflightException("bootstrap_delete_target_changed");
                var byId = actions.ToDictionary(action => action.Id, StringComparer.Ordinal);
                var graph = new DependencyGraph<string>(byId.Keys, edges, StringComparer.Ordinal, cancellationToken).GetApplicationPlan(cancellationToken);
                if (!graph.IsComplete) throw new BootstrapApprovedPreflightException("bootstrap_delete_impact_unknown");
                actions = graph.Order.Select((id, index) => byId[id] with { DependsOn = index == 0 ? [] : [graph.Order[index - 1]] }).ToList();
            }
            var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, new(BootstrapProfileScope.Workspace, owner, null), null,
                [], actions, issues, cancellationToken);
            return new([], BootstrapProfileScope.Workspace, selection.Target, [], plan.Fingerprint, []) { DeclarativePlan = plan };
        }
        catch (BootstrapApprovedPreflightException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
    }

    internal static IReadOnlyDictionary<ResourceLifecycleTarget, BootstrapPackDeleteSelection?> DeleteTargets(BootstrapDeleteRequest request)
    {
        var additional = request.AdditionalPackTargets ?? [];
        if (additional.Count >= BootstrapDeclarativePlanBuilder.MaximumPermittedEffects
            || additional.Count > 0 && request.PackDeployment is null)
            throw new DeclarativeBootstrapException("bootstrap_delete_selection_invalid");
        var selected = new Dictionary<ResourceLifecycleTarget, BootstrapPackDeleteSelection?> { [request.Target] = request.PackDeployment };
        if (request.PackDeployment is { } pack)
            foreach (var item in additional)
                if (!selected.TryAdd(item.Target, pack with { ProfileDeploymentUid = item.ProfileDeploymentUid }))
                    throw new DeclarativeBootstrapException("bootstrap_delete_selection_invalid");
        if (selected.Keys.GroupBy(target => target.Uid).Any(group => group.Count() > 1)
            || selected.Keys.GroupBy(target => target.Address).Any(group => group.Count() > 1))
            throw new DeclarativeBootstrapException("bootstrap_delete_selection_invalid");
        return selected;
    }

    internal static bool MatchesRemovalConsumer(BootstrapDeclarativePlanAction action, ResourceIdentitySnapshot native) =>
        action.Delete is { Target: var target } && target.Uid == native.Uid
        && target.Address == new ScopedResourceAddress(native.ScopeRef, native.Namespace, native.Kind, native.Name)
        && action.ExpectedRevision == new BootstrapCompositionDependencyRevision(native.Uid, native.Generation, native.ETag, native.Version);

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
        var (revision, governance, current) = await ReadPackDeleteAsync(approval.Target, pack.Selection, cancellationToken, native);
        if (revision != action.ExpectedRevision || governance != action.ExpectedGovernance || current.PackDeployment != pack)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_target_changed");
        if (current.ImpactBasis != approval.ImpactBasis || PackDeleteIssue(current) is not null
            || current.ObservedGraph.Digest != approval.ObservedGraph.Digest
                && !(native.PreviousActionKey is not null && approval.NativeImpact is { Consumers.Count: > 0 }))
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
        BootstrapDeclarativePlanAction action, string key)
    {
        if (application.Definition.DeclarativeExecution is not { } execution
            || action.Delete is not { PackDeployment: { } pack } approval || !HasNativePackDeleteImpact(approval)
            || action.ExpectedRevision is not { Generation: >= 1, ETag: { } etag } revision)
            return null;
        string? previous = null;
        if (action.DependsOn.Count > 0)
        {
            if (action.DependsOn is not [var prior] || execution.Steps.SingleOrDefault(step => step.Id == prior)
                is not { State: BootstrapDeclarativeStepState.Committed, Receipt: not null } predecessor)
                return null;
            previous = predecessor.Key;
        }
        return new(execution.ApplicationId, key, pack.Selection.DeploymentUid, pack.Selection.ProfileDeploymentUid, pack.ActiveApplicationUid,
            pack.DeploymentETag, new(revision.Uid, approval.Target.Address.ScopeRef, approval.Target.Address.Namespace,
                approval.Target.Address.Kind, approval.Target.Address.Name, revision.Generation.Value, null, etag))
        { PreviousActionKey = previous };
    }

    private async Task<(BootstrapCompositionDependencyRevision Revision, ResourceGovernance Governance, BootstrapDeleteApproval Approval)>
        ReadToolCategoryDeleteAsync(ResourceLifecycleTarget target, CancellationToken cancellationToken)
    {
        var category = await ReadDeleteCategoryAsync(target, cancellationToken);
        var revision = DeleteRevision(category);
        var impact = await ReadDeleteImpactAsync(target, revision, cancellationToken);
        return (revision, category.Value.Governance, new(target, ToolCategoryDeleteImpactBasis, impact));
    }

    private async Task<(BootstrapCompositionDependencyRevision Revision, ResourceGovernance Governance, BootstrapDeleteApproval Approval)>
        ReadPackDeleteAsync(ResourceLifecycleTarget target, BootstrapPackDeleteSelection selection, CancellationToken cancellationToken,
            PackDefinitionRemovalReceipt? proposed = null)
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
        var evidence = await packApplication.ReadPackDeleteEvidenceAsync(selection, target, revision, current.Governance, cancellationToken, proposed);
        var basis = PackDeleteImpactBasis;
        PackDefinitionRemovalImpact? nativeImpact = null;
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
        if (packApplication.SupportsDefinitionRemoval && address.Kind is StorageResourceKinds.Storage or StoreProfileKinds.Definition)
        {
            basis = address.Kind == StorageResourceKinds.Storage ? PackLocalStorageDeleteImpactBasis : PackStoreProfileDraftDeleteImpactBasis;
            nativeImpact = await packApplication.ReadDefinitionRemovalImpactAsync(new(target.Uid, address.ScopeRef, address.Namespace,
                address.Kind, address.Name, revision.Generation!.Value, null, revision.ETag!), cancellationToken);
            nativeImpact = nativeImpact with { Consumers = nativeImpact.Consumers.OrderBy(consumer => consumer.Uid).ToArray() };
        }
        var impact = await ReadDeleteImpactAsync(target, revision, cancellationToken);
        return (revision, current.Governance, new(target, basis, impact) { PackDeployment = evidence, NativeImpact = nativeImpact });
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
        { ImpactBasis: PackLocalStorageDeleteImpactBasis, Target.Address.Kind: StorageResourceKinds.Storage } => true,
        { ImpactBasis: PackStoreProfileDraftDeleteImpactBasis, Target.Address.Kind: StoreProfileKinds.Definition } => true,
        _ => false
    };

    internal static string? PackDeleteIssue(BootstrapDeleteApproval approval, IReadOnlyList<ResourceIdentitySnapshot>? selectedConsumers = null,
        long? expectedGeneration = null)
    {
        var graph = approval.ObservedGraph;
        if (approval.ImpactBasis is not (PackLocalStorageDeleteImpactBasis or PackStoreProfileDraftDeleteImpactBasis))
            return DeleteImpactIssue(graph) ?? (HasNativePackDeleteImpact(approval)
                ? null : !graph.GloballyComplete ? "bootstrap_delete_impact_unknown" : "bootstrap_delete_unavailable");
        if (approval.NativeImpact is { InUse: true }) return "bootstrap_delete_in_use";
        if (graph.Truncated || graph.HasCycles || approval.NativeImpact is not { NativeProofComplete: true } native)
            return "bootstrap_delete_impact_unknown";
        selectedConsumers ??= [];
        if (native.Consumers.Any(consumer => !selectedConsumers.Contains(consumer))) return "bootstrap_delete_in_use";
        var consumerIds = selectedConsumers.Select(consumer => SystemGraphIds.Definition(consumer.Uid)).ToHashSet(StringComparer.Ordinal);
        var generationId = consumerIds.Count > 0 && expectedGeneration is { } generation
            ? SystemGraphIds.Generation(approval.Target.Uid, generation) : null;
        return graph.Paths.All(path => path.Assessment == "recorded-dependency-review" && (path.Nodes switch
        {
            [var root, var node] => root == graph.Root && (node == generationId || consumerIds.Contains(node)),
            [var root, var pin, var consumer] => root == graph.Root && pin == generationId && consumerIds.Contains(consumer),
            _ => false
        })) ? null : "bootstrap_delete_in_use";
    }

    private static BootstrapCompositionDependencyRevision DeleteRevision(StoredResource<ToolCategoryResource> category) =>
        new(category.Value.Uid, category.Value.Generation, category.ETag, null);
}
