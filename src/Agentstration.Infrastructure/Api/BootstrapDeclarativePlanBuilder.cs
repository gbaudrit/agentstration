using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DependencyGraph;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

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
        if (options.PackUpgrade is null && packDeployments?.Any(deployment => deployment.Upgrade is not null) == true
            || options.PackUpgrade is not null && issues.All(issue => !issue.BlocksApproval)
            && packDeployments is not [{ Upgrade: not null }])
            throw new DeclarativeBootstrapException("bootstrap_pack_upgrade_invalid");
        if (options.Replace is { } replacement)
        {
            if (actions is not [{ Kind: BootstrapDeclarativeActionKind.Create, Manifest: { } successor } creation,
                { Kind: BootstrapDeclarativeActionKind.Unlist, Unlist: { } withdrawal, DependsOn: [var prerequisite] }]
                || profiles.Count != 1 || withdrawal.Target != replacement.Predecessor || withdrawal.SuccessorActionId != creation.Id
                || prerequisite != creation.Id || target.ExistingScope != withdrawal.Target.Address.ScopeRef
                || successor.Target.ScopeRef != target.ExistingScope || successor.Target == withdrawal.Target.Address)
                throw new DeclarativeBootstrapException("bootstrap_replacement_selection_invalid");
        }
        else if (options.Unlist is { } unlist
            ? actions is not [{ Kind: BootstrapDeclarativeActionKind.Unlist, Unlist: { } approval }] || approval.Target != unlist.Target
                || approval.SuccessorActionId is not null || profiles.Count != 0 || target.ExistingScope != unlist.Target.Address.ScopeRef
            : actions.Any(action => action.Kind == BootstrapDeclarativeActionKind.Unlist || action.Unlist is not null))
            throw new DeclarativeBootstrapException("bootstrap_unlist_selection_invalid");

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

    internal static void ValidateOptions(BootstrapDeclarativePlanOptions options)
    {
        if (!Enum.IsDefined(options.Mode) || options.MaximumEffects is < 0 or > MaximumPermittedEffects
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
