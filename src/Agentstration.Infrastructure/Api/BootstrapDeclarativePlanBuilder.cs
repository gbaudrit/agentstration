using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.DependencyGraph;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;

namespace Agentstration.Web.Hosting;

internal static class BootstrapDeclarativePlanBuilder
{
    internal const string Format = "agentstration-bootstrap-application-plan-v1";
    private const int MaximumActions = 1024;
    internal const int MaximumPermittedEffects = 512;
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public static BootstrapDeclarativePlan Build(Guid actor, BootstrapDeclarativePlanOptions options, BootstrapDeclarativePlanTarget target,
        string? activeVariant, IReadOnlyList<BootstrapProfileRevisionEvidence> profiles, IReadOnlyList<BootstrapDeclarativePlanAction> actions,
        IReadOnlyList<BootstrapDeclarativePlanIssue> issues, CancellationToken cancellationToken, string? nativeEvidenceDigest = null,
        IReadOnlyList<BootstrapApprovedPackDeployment>? packDeployments = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(target);
        ValidateOptions(options);
        actions = BootstrapProvisionalAepPlan.AddEnrollment(actions, profiles);
        if (actor == Guid.Empty || !Enum.IsDefined(target.Scope) || actions.Count > MaximumActions
            || !ValidTarget(options, target))
            throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid");
        if (options.Mode == BootstrapDeclarativeSelectionMode.DependenciesOnly && profiles.Count != 0)
            throw new DeclarativeBootstrapException("bootstrap_dependency_only_profile_roots_invalid");
        if (options.Delete is { } deletion
            ? !MatchesDelete(deletion, target, profiles, actions, issues)
            : actions.Any(action => action.Kind == BootstrapDeclarativeActionKind.Delete || action.Delete is not null))
            throw new DeclarativeBootstrapException("bootstrap_delete_selection_invalid");
        if (options.PackUpgrade is null && packDeployments?.Any(deployment => deployment.Upgrade is not null) == true
            || options.PackUpgrade is not null && issues.All(issue => !issue.BlocksApproval)
            && packDeployments is not [{ Upgrade: not null }])
            throw new DeclarativeBootstrapException("bootstrap_pack_upgrade_invalid");
        if (actions.Any(action => action.RetainedProjectionFlow is { } flow && (options.PackUpgrade is null
                || action.Kind != BootstrapDeclarativeActionKind.Retain || action.ExpectedPack is null || action.Resource?.Kind != "Projection"
                || flow.Projection.Address.Address != action.Resource || flow.Projection.Address.ScopeRef != action.Owner
                || flow.Projection.Revision != action.ExpectedRevision || flow.Flow.Address.ScopeRef != action.Owner
                || flow.Flow.Address.Kind != "Flow" || flow.Flow.Revision.Version is null)))
            throw new DeclarativeBootstrapException("bootstrap_pack_upgrade_invalid");
        if (options.PackVariantSwitch is { } transition
            ? !issues.Any(issue => issue.BlocksApproval) && (target.ExistingScope is not { Kind: ResourceScopeKind.Workspace }
                || packDeployments is not [{ VariantTransition: { } switched } pack] || switched.PreviousApplicationId != transition.ActiveApplicationUid
                || pack.Archive != transition.Archive || pack.DeploymentUid != transition.DeploymentUid || pack.Variant != activeVariant
                || actions.Count == 0 || actions.Any(action => action.PackVariant is null))
            : packDeployments?.Any(deployment => deployment.VariantTransition is not null) == true || actions.Any(action => action.PackVariant is not null))
            throw new DeclarativeBootstrapException("bootstrap_pack_variant_switch_invalid");
        if (options.Replace is { } replacement)
        {
            if (profiles.Count != (replacement.AepPredecessor is null ? 1 : 0)
                || !MatchesReplacement(replacement, target, actions, issues.Any(issue => issue.BlocksApproval)))
                throw new DeclarativeBootstrapException("bootstrap_replacement_selection_invalid");
        }
        else if (options.Unlist is { } unlist
            ? actions is not [{ Kind: BootstrapDeclarativeActionKind.Unlist, Unlist: { } approval }] || approval.Target != unlist.Target
                || approval.SuccessorActionId is not null || approval.SuccessorPublicationActionId is not null || approval.SchemaMigration is not null
                || approval.AepPredecessor is not null
                || profiles.Count != 0 || target.ExistingScope != unlist.Target.Address.ScopeRef
            : actions.Any(action => action.Kind == BootstrapDeclarativeActionKind.Unlist || action.Unlist is not null))
            throw new DeclarativeBootstrapException("bootstrap_unlist_selection_invalid");
        if (options.Replace is null && actions.Any(action => action.SchemaPublication is not null || action.SchemaMigration is not null))
            throw new DeclarativeBootstrapException("bootstrap_replacement_selection_invalid");

        if (options.PublishStoreProfile is { } publish
            ? actions is not [{ Kind: BootstrapDeclarativeActionKind.Create, StoreProfilePublication: { } publication }]
                || profiles.Count != 0 || target.ExistingScope != ResourceScopeRef.Instance || publication.Definition != publish.Definition
                || publication.Draft.Uid != publish.DefinitionUid || publication.Version != publish.Version
            : actions.Any(action => action.StoreProfilePublication is not null))
            throw new DeclarativeBootstrapException("bootstrap_store_profile_publication_selection_invalid");

        if (options.ActivateStoreTool is { } activate
            ? actions is not [
                {
                    Kind: BootstrapDeclarativeActionKind.Update, StoreToolActivation: { } activation,
                    Resource.Kind: "Tool", Owner: { } owner, ExpectedRevision: { }, Manifest: null, DependsOn: []
                }]
                || profiles.Count != 0 || target.ExistingScope != ResourceScopeRef.Instance || owner != target.ExistingScope
                || activation.Request != activate
            : actions.Any(action => action.StoreToolActivation is not null))
            throw new DeclarativeBootstrapException("bootstrap_store_tool_activation_selection_invalid");

        if (options.MaterializeAepTool is { } materialize
            ? !BootstrapAepToolMaterialization.ValidPlan(materialize, target, profiles, actions)
            : actions.Any(action => action.AepToolMaterialization is not null))
            throw new DeclarativeBootstrapException("bootstrap_aep_tool_selection_invalid");

        var byId = new Dictionary<string, BootstrapDeclarativePlanAction>(StringComparer.Ordinal);
        foreach (var action in actions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (action.RetainedPackVariantModel is { } native
                && (options.PackUpgrade is null || action is not
                { Kind: BootstrapDeclarativeActionKind.Retain, ExpectedPack: not null, ExpectedRevision: not null, Manifest: { Target: var declared } }
                    || declared.ScopeRef != target.ExistingScope || declared.Kind != ModelResourceKinds.ModelProfile
                    || native.ScopeRef != declared.ScopeRef || native.Namespace != declared.Namespace || native.Kind != declared.Kind
                    || native.Name == declared.Name || action.Owner != declared.ScopeRef || action.Resource != declared.Address))
                throw new DeclarativeBootstrapException("bootstrap_pack_upgrade_invalid");
            if (string.IsNullOrWhiteSpace(action.Id) || !Enum.IsDefined(action.Kind) || !byId.TryAdd(action.Id, Normalize(action)))
                throw new DeclarativeBootstrapException("bootstrap_plan_action_conflict");
        }
        var findings = issues.ToList();
        findings.AddRange(BootstrapPackStoreProducerBinding.ValidatePlan(byId.Values));
        var requested = byId.Values.Count(action => action.Kind != BootstrapDeclarativeActionKind.Retain);
        if (requested > options.MaximumEffects)
            findings.Add(new("bootstrap_plan_effect_budget_exceeded"));
        var edges = byId.Values.SelectMany(action => action.DependsOn.Select(prerequisite => new DependencyEdge<string>(action.Id, prerequisite)));
        var graph = new DependencyGraph<string>(byId.Keys, edges, StringComparer.Ordinal, cancellationToken).GetApplicationPlan(cancellationToken);
        findings.AddRange(graph.Diagnostics.Select(diagnostic => new BootstrapDeclarativePlanIssue("bootstrap_plan_" + diagnostic.Code,
            diagnostic.Nodes.Count == 0 ? null : diagnostic.Nodes[0])));
        var ordered = graph.Order.Concat(byId.Keys.Except(graph.Order, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            .Select(id => byId[id]).ToArray();
        var profilePins = profiles.OrderBy(profile => profile.Profile, StringComparer.Ordinal)
            .ThenBy(profile => profile.Version, StringComparer.Ordinal).ThenBy(profile => profile.CompositionDigest, StringComparer.Ordinal).ToArray();
        var orderedIssues = findings.Distinct().OrderBy(issue => issue.ActionId, StringComparer.Ordinal)
            .ThenBy(issue => issue.Code, StringComparer.Ordinal).ThenBy(issue => issue.BlocksApproval).ToArray();
        var fingerprint = ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(new
        {
            Format,
            ActorPrincipalId = actor,
            options.Mode,
            Target = target,
            Variant = activeVariant,
            options.MaximumEffects,
            Profiles = profilePins,
            Actions = ordered,
            Issues = orderedIssues,
            NativeEvidenceDigest = nativeEvidenceDigest
        }, Json));
        if (packDeployments is { Count: > 0 })
            fingerprint = ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(new
            {
                Plan = fingerprint,
                PackDeployments = packDeployments
            }, Json));
        return new(Format, fingerprint, actor, options.Mode, target, activeVariant, options.MaximumEffects, profilePins, ordered, orderedIssues, nativeEvidenceDigest)
        { PackDeployments = packDeployments };
    }

    private static bool MatchesReplacement(BootstrapReplacementRequest replacement, BootstrapDeclarativePlanTarget target,
        IReadOnlyList<BootstrapDeclarativePlanAction> actions, bool blocked)
    {
        var migrate = replacement.SchemaMigration is { ApplyRebind: true };
        var requiresPublication = replacement.SuccessorPublicationVersion is not null;
        var hasExpectedCount = migrate && requiresPublication ? actions.Count == 4 || blocked && actions.Count == 3
            : actions.Count == (requiresPublication ? 3 : 2);
        if (!hasExpectedCount
            || actions[0] is not { Kind: BootstrapDeclarativeActionKind.Create, Manifest: { } successor, SchemaPublication: null, SchemaMigration: null } creation
            || actions[^1] is not
            {
                Kind: BootstrapDeclarativeActionKind.Unlist, Unlist: { } withdrawal,
                DependsOn: [var prerequisite], SchemaPublication: null, SchemaMigration: null
            }
            || withdrawal.Target != replacement.Predecessor || withdrawal.SuccessorActionId != creation.Id
            || withdrawal.AepPredecessor != replacement.AepPredecessor
            || withdrawal.SchemaMigration?.Selection != replacement.SchemaMigration
            || target.ExistingScope != withdrawal.Target.Address.ScopeRef
            || successor.Target.ScopeRef != target.ExistingScope || successor.Target == withdrawal.Target.Address)
            return false;

        if (replacement.AepPredecessor is { } aep)
            return !requiresPublication && replacement.SchemaMigration is null && withdrawal.SuccessorPublicationActionId is null
                && prerequisite == creation.Id && creation.ExpectedPack is null && creation.Resource == successor.Target.Address
                && creation.Owner == target.ExistingScope
                && successor is { Catalog: { } unit, ManagementIntent: ResourceManifestManagementIntent.ExtensionManaged }
                && BootstrapProfileManagementService.IsAepReplacementPair(withdrawal.Target, aep, successor.Target, unit);

        if (replacement.SuccessorPublicationVersion is not { } version)
            return !migrate && withdrawal.SuccessorPublicationActionId is null && prerequisite == creation.Id;

        if (actions[1] is not
            {
                Kind: BootstrapDeclarativeActionKind.Create, SchemaPublication: { } publication, SchemaMigration: null,
                Manifest: null, ExpectedRevision: null, ExpectedPack: null, Unlist: null, Deferred: false,
                Resource: { Kind: SchemaResourceKinds.SchemaVersion } resource, DependsOn: [var draft]
            } published
            || successor.Target.Kind != SchemaResourceKinds.Schema || draft != creation.Id || published.Owner != successor.Target.ScopeRef
            || publication.Draft != successor.Target || publication.DraftActionId != creation.Id || publication.Version != version
            || resource.Namespace != successor.Target.Namespace
            || resource.Name != SchemaManagementService.VersionResourceName(successor.Target.Name, version)
            || withdrawal.SuccessorPublicationActionId != published.Id)
            return false;

        if (actions.Count == 3)
            return prerequisite == published.Id && (!migrate || blocked);

        return actions[2] is
        {
            Kind: BootstrapDeclarativeActionKind.Update, SchemaMigration: { } migration, SchemaPublication: null,
            Manifest: null, ExpectedRevision: { Version: null, Generation: >= 1 and < long.MaxValue } consumerRevision,
            ExpectedGovernance: { Origin.Kind: ResourceOriginKind.User, IsManaged: false }, ExpectedPack: null, Unlist: null,
            Resource.Kind: DataSourceResourceKinds.DataSource, DependsOn: [var dependency], Deferred: false,
            AepToolMaterialization: null, StoreProfilePublication: null, StoreToolActivation: null, ProvisionalCatalogues: null,
            PackConsumers: null, UnboundPublication: null
        } update
            && withdrawal.SchemaMigration is { Status: BootstrapSchemaMigrationStatus.Compatible } verified
            && migration.Selection == replacement.SchemaMigration && migration.Selection == verified.Selection
            && migration.PreviousPublication == verified.PreviousRevision && migration.PreviousPublication.Uid == migration.Selection.PreviousPublication.Uid
            && migration.Selection.PreviousPublication.Address.Kind == SchemaResourceKinds.SchemaVersion
            && migration.PreviousPublication.Version == migration.Selection.PreviousPublication.Version && migration.PreviousSchemaGeneration >= 1
            && verified.SuccessorPublication == new ScopedResourceAddress(target.ExistingScope!.Value, resource.Namespace, resource.Kind, resource.Name)
            && verified.SuccessorVersion == version
            && migration.DefinitionHash == verified.PreviousDefinitionHash && migration.DefinitionHash == verified.SuccessorDefinitionHash
            && !string.IsNullOrWhiteSpace(migration.BeforeImpactDigest) && !string.IsNullOrWhiteSpace(migration.ExpectedAfterImpactDigest)
            && !string.IsNullOrWhiteSpace(migration.BindingDigest) && !string.IsNullOrWhiteSpace(consumerRevision.ETag)
            && consumerRevision == verified.ConsumerRevision && consumerRevision.Uid == migration.Selection.Consumer.Uid
            && update.Resource == migration.Selection.Consumer.Address.Address && update.Owner == target.ExistingScope
            && update.Owner == migration.Selection.Consumer.Address.ScopeRef && update.Owner == migration.Selection.PreviousPublication.Address.ScopeRef
            && dependency == published.Id && prerequisite == update.Id;
    }

    private static bool MatchesDelete(BootstrapDeleteRequest deletion, BootstrapDeclarativePlanTarget target,
        IReadOnlyList<BootstrapProfileRevisionEvidence> profiles, IReadOnlyList<BootstrapDeclarativePlanAction> actions,
        IReadOnlyList<BootstrapDeclarativePlanIssue> issues)
    {
        if (profiles.Count != 0 || target is not { Scope: BootstrapProfileScope.Workspace, ExistingScope: { } owner }) return false;
        var selected = BootstrapProfileManagementService.DeleteTargets(deletion);
        if (actions.Count != selected.Count) return false;
        var preceding = new List<BootstrapDeclarativePlanAction>();
        var seen = new HashSet<ResourceLifecycleTarget>();
        foreach (var action in actions)
        {
            if (action is not
                {
                    Kind: BootstrapDeclarativeActionKind.Delete, Delete: { Target: { Version: null } requested } approval,
                    Manifest: null, Deferred: false, ExpectedRevision: { Version: null, Generation: >= 1 } revision,
                    ExpectedGovernance: { } governance, ExpectedPack: null, UnboundPublication: null,
                    ProvisionalCatalogues: null, PackConsumers: null
                }
                || !selected.TryGetValue(requested, out var selection) || !seen.Add(requested)
                || requested.Uid == Guid.Empty || string.IsNullOrWhiteSpace(requested.Address.Name) || requested.Address.ScopeRef != owner
                || action.Owner != owner || action.Resource != requested.Address.Address || revision.Uid != requested.Uid
                || string.IsNullOrWhiteSpace(revision.ETag) || approval.ObservedGraph.Root != SystemGraphIds.Definition(requested.Uid)
                || string.IsNullOrWhiteSpace(approval.ObservedGraph.Digest)
                || !action.DependsOn.SequenceEqual(preceding.Count == 0 ? [] : [preceding[^1].Id])) return false;

            string? issue;
            if (selection is not null)
            {
                if (governance is not { Origin.Kind: ResourceOriginKind.Pack, IsManaged: true }
                    || approval.ImpactBasis != BootstrapProfileManagementService.PackDeleteImpactBasis
                        && !BootstrapProfileManagementService.HasNativePackDeleteImpact(approval)
                    || approval.PackDeployment is not { } evidence || evidence.Selection != selection || evidence.ActiveApplicationUid == Guid.Empty
                    || string.IsNullOrWhiteSpace(evidence.DeploymentETag)) return false;
                if (preceding.FirstOrDefault()?.Delete?.PackDeployment is { } first
                    && (first.ActiveApplicationUid != evidence.ActiveApplicationUid || first.DeploymentETag != evidence.DeploymentETag)) return false;
                var consumers = (approval.NativeImpact?.Consumers ?? [])
                    .Where(native => preceding.Any(prior => BootstrapProfileManagementService.MatchesRemovalConsumer(prior, native))).ToArray();
                issue = BootstrapProfileManagementService.PackDeleteIssue(approval, consumers, revision.Generation);
            }
            else
            {
                if (requested.Address.Kind != ToolResourceKinds.ToolCategory || governance is not { Origin.Kind: ResourceOriginKind.User, IsManaged: false }
                    || approval.PackDeployment is not null || approval.NativeImpact is not null
                    || approval.ImpactBasis != BootstrapProfileManagementService.ToolCategoryDeleteImpactBasis) return false;
                issue = BootstrapProfileManagementService.DeleteImpactIssue(approval.ObservedGraph);
            }
            if (issue is not null && !HasBlockingIssue(issues, action.Id, issue)) return false;
            preceding.Add(action);
        }
        return true;
    }

    private static bool HasBlockingIssue(IReadOnlyList<BootstrapDeclarativePlanIssue> issues, string actionId, string code) =>
        issues.Any(issue => issue.BlocksApproval && issue.ActionId == actionId && issue.Code == code);

    internal static void ValidateOptions(BootstrapDeclarativePlanOptions options)
    {
        if (!Enum.IsDefined(options.Mode) || options.MaximumEffects is < 0 or > MaximumPermittedEffects
            || options.PackVariantSwitch is not null && (options.Mode != BootstrapDeclarativeSelectionMode.Explicit
                || options.PlannedWorkspace is not null || options.PackUpgrade is not null || options.AepPolicy is not null
                || options.Delete is not null || options.Unlist is not null || options.Replace is not null || options.PublishStoreProfile is not null
                || options.ActivateStoreTool is not null || options.MaterializeAepTool is not null)
            || options.Delete is not null && (options.Mode != BootstrapDeclarativeSelectionMode.Explicit
                || options.PlannedWorkspace is not null || options.AepPolicy is not null || options.Unlist is not null || options.Replace is not null
                || options.PublishStoreProfile is not null || options.ActivateStoreTool is not null || options.MaterializeAepTool is not null || options.PackUpgrade is not null)
            || options.PublishStoreProfile is not null && (options.Unlist is not null || options.Replace is not null
                || options.Mode != BootstrapDeclarativeSelectionMode.Explicit || options.PlannedWorkspace is not null || options.AepPolicy is not null)
            || options.ActivateStoreTool is not null && (options.Unlist is not null || options.Replace is not null
                || options.PublishStoreProfile is not null || options.Mode != BootstrapDeclarativeSelectionMode.Explicit
                || options.PlannedWorkspace is not null || options.AepPolicy is not null)
            || options.MaterializeAepTool is not null && (options.Unlist is not null || options.Replace is not null
                || options.PublishStoreProfile is not null || options.ActivateStoreTool is not null || options.PackUpgrade is not null
                || options.Mode != BootstrapDeclarativeSelectionMode.Explicit || options.PlannedWorkspace is not null || options.AepPolicy is not null)
            || options.PackUpgrade is not null && (options.Mode != BootstrapDeclarativeSelectionMode.Explicit
                || options.PlannedWorkspace is not null || options.Unlist is not null || options.Replace is not null
                || options.PublishStoreProfile is not null || options.ActivateStoreTool is not null || options.AepPolicy is not null)
            || options.Replace is not null && (options.Unlist is not null || options.Mode != BootstrapDeclarativeSelectionMode.Explicit
                || options.PlannedWorkspace is not null || options.AepPolicy is not null)
            || options.AepPolicy is { } policy && (string.IsNullOrWhiteSpace(policy) || policy.Length > 256
                || options.Mode != BootstrapDeclarativeSelectionMode.Explicit || options.PlannedWorkspace is not null))
            throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid");
    }

    public static void RequireApplicable(BootstrapDeclarativePlan plan, string expectedFingerprint, Guid actor)
    {
        if (actor == Guid.Empty || plan.ActorPrincipalId != actor)
            throw new AuthorizationDeniedException("platform/admin");
        if (!string.Equals(expectedFingerprint, plan.Fingerprint, StringComparison.Ordinal))
            throw new DeclarativeBootstrapException("bootstrap_plan_approval_stale");
        if (!plan.CanApprove)
            throw new DeclarativeBootstrapException("bootstrap_plan_blocked");
    }

    private static BootstrapDeclarativePlanAction Normalize(BootstrapDeclarativePlanAction action) => action with
    {
        DependsOn = action.DependsOn.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
        Reasons = action.Reasons.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
    };

    private static bool ValidTarget(BootstrapDeclarativePlanOptions options, BootstrapDeclarativePlanTarget target)
    {
        if (target.PlannedWorkspace is { } planned)
            return options.PlannedWorkspace == planned && target.ExistingScope is null && target.Scope == BootstrapProfileScope.Workspace
                && planned.TenantId != Guid.Empty && planned.Name is { Length: > 0 and <= 128 }
                && !string.IsNullOrWhiteSpace(planned.Name)
                && !OperationalTopologyIdentities.IsReservedWorkspaceName(planned.Name);
        if (options.PlannedWorkspace is not null || target.ExistingScope is not { } exact || exact == default) return false;
        return target.Scope switch
        {
            BootstrapProfileScope.Instance => exact == ResourceScopeRef.Instance,
            BootstrapProfileScope.Tenant => exact.Kind == ResourceScopeKind.Tenant,
            BootstrapProfileScope.Workspace => exact.Kind == ResourceScopeKind.Workspace,
            _ => false
        };
    }
}
