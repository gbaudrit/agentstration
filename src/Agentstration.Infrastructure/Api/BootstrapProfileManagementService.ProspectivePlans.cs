using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.Resources;
using NativeGraph = Agentstration.ResourceGraph.ResourceGraph;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private const string CreateWorkspaceAction = "workspace:create";

    private async Task<BootstrapCompositionPreview> PreviewProspectiveWorkspacePlanAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        if (selection.Target is not null || selection.Composition is not { Scope: BootstrapProfileScope.Workspace } composition
            || options.PlannedWorkspace is not { } requested || workspaceDestinations is null)
            throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid");
        var validated = await workspaceDestinations.PreviewAsync(new(requested.TenantId, requested.Name,
            requested.DisplayName ?? requested.Name), cancellationToken);
        var workspace = new BootstrapProspectiveWorkspace(validated.TenantId, validated.Target.WorkspaceName!, validated.DisplayName);
        var tenant = ResourceScopeRef.Tenant(workspace.TenantId);
        using var tenantContext = scopes.PushTenant(actor, workspace.TenantId);
        await using var loaded = await bootstrap.InspectProspectiveWorkspaceAsync(composition, tenant, selection.Variant, cancellationToken);
        var activeVariant = BootstrapVariantSelection.Active(loaded.Profiles);
        var revisions = loaded.Profiles.Select(profile => profile.CompositionRevision!).ToArray();
        var actions = new Dictionary<string, BootstrapDeclarativePlanAction>(StringComparer.Ordinal)
        {
            [CreateWorkspaceAction] = new(CreateWorkspaceAction, BootstrapDeclarativeActionKind.CreateWorkspace,
                null, tenant, null, null, ResourceGovernance.User, [], ["target"])
        };
        var issues = new List<BootstrapDeclarativePlanIssue>();
        var roots = loaded.ProspectiveRoots.GroupBy(root => new ResourceAddress(root.Document.Metadata.Namespace,
            root.Document.Kind, root.Document.Metadata.Name)).ToDictionary(group => group.Key, group => group.ToArray());
        var pending = new Queue<ResourceAddress>(roots.Keys.OrderBy(SymbolicId, StringComparer.Ordinal));
        while (pending.TryDequeue(out var address))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var choices = roots[address];
            var id = SymbolicId(address);
            var root = choices[0];
            if (choices.Any(choice => choice.Publication != root.Publication))
            {
                issues.Add(new("bootstrap_plan_action_conflict", id));
                continue;
            }
            if (root.Publication.ManagementIntent == Agentstration.ResourceManagement.Contracts.ResourceManifestManagementIntent.ExtensionManaged)
                issues.Add(new("bootstrap_plan_managed_authority_required", id));
            var prepared = await BootstrapCompositionDependencyPlanner.PrepareAsync(root.Document, tenant, planExtensionReferences, cancellationToken);
            var description = BootstrapCompositionDependencyPlanner.Describe(prepared);
            if (description is null)
            {
                issues.Add(new("bootstrap_plan_native_resource_unresolved", id));
                continue;
            }
            var prerequisites = new List<string> { CreateWorkspaceAction };
            foreach (var requirement in description.Requirements)
            {
                if (requirement.ExternalSelector is not null || requirement.References.Count < requirement.Minimum
                    || requirement.References.Count > requirement.Maximum)
                {
                    issues.Add(new("bootstrap_plan_dependency_unresolved", id));
                    continue;
                }
                foreach (var reference in requirement.References.Distinct())
                {
                    var match = reference.Resource.Resolve(address.Namespace, reference.ProducerKind ?? requirement.TargetKind);
                    if (reference.Resource.ScopeRef is null && roots.TryGetValue(match, out var planned))
                    {
                        if (reference.Uid is not null || reference.Generation is not null || !Declares(planned[0].Document, reference, requirement.TargetKind))
                            issues.Add(new("bootstrap_plan_dependency_incompatible", id));
                        else if (requirement.OrdersApplication)
                            prerequisites.Add(SymbolicId(match));
                        continue;
                    }
                    var borrowed = await ReadProspectiveDependencyAsync(tenant, address, reference, match.Kind, cancellationToken);
                    if (borrowed is null)
                    {
                        if (reference.Resource.ScopeRef is null && reference.Uid is null && reference.Generation is null
                            && !roots.ContainsKey(match) && loaded.ReadProspectiveCandidates is { } read)
                        {
                            var candidates = await read(match, cancellationToken);
                            if (candidates.Count == 1 && Declares(candidates[0].Document, reference, requirement.TargetKind))
                            {
                                roots.Add(match, [candidates[0]]);
                                pending.Enqueue(match);
                                if (requirement.OrdersApplication) prerequisites.Add(SymbolicId(match));
                                continue;
                            }
                            if (candidates.Count > 1)
                            {
                                issues.Add(new("catalog-reference-ambiguous", id));
                                continue;
                            }
                        }
                        issues.Add(new("bootstrap_plan_dependency_unresolved", id));
                        continue;
                    }
                    var borrowedId = NativeGraph.Id(borrowed.Address);
                    var revision = new BootstrapCompositionDependencyRevision(borrowed.Evidence.Uid, borrowed.Evidence.Generation,
                        borrowed.Evidence.ETag, borrowed.Evidence.Version);
                    var reason = id + "/" + requirement.Name;
                    if (actions.TryGetValue(borrowedId, out var prior))
                    {
                        if (prior.ExpectedRevision != revision) issues.Add(new("bootstrap_plan_borrowed_revision_changed", borrowedId));
                        else actions[borrowedId] = prior with { Reasons = [.. prior.Reasons, reason] };
                    }
                    else
                        actions.Add(borrowedId, new(borrowedId, BootstrapDeclarativeActionKind.Retain, borrowed.Address.Address,
                            borrowed.Address.ScopeRef, null, revision, null, [], [reason], Deferred: true));
                    if (requirement.OrdersApplication) prerequisites.Add(borrowedId);
                }
            }
            var direct = composition.UnitRoots.Contains(root.Publication.Pin) || choices.Any(choice => choice.Profile is not null)
                || revisions.Any(profile => profile.UnitRoots.Any(unit => unit.Pin == root.Publication.Pin));
            var reasons = direct ? choices.Select(choice => choice.Profile is null ? "selected" : "profile:" + choice.Profile).ToArray()
                : ["dependency"];
            actions.Add(id, new(id, BootstrapDeclarativeActionKind.Create, address, null, null, null, ResourceGovernance.User,
                prerequisites, reasons, Deferred: true)
            { UnboundPublication = root.Publication });
        }
        var plan = BootstrapDeclarativePlanBuilder.Build(actor, options with { PlannedWorkspace = workspace },
            new(BootstrapProfileScope.Workspace, null, workspace), activeVariant, revisions, actions.Values.ToArray(), issues, cancellationToken);
        return new(loaded.Profiles.Select(profile => profile.Summary).ToArray(), BootstrapProfileScope.Workspace, null, [], plan.Fingerprint, [])
        { DeclarativePlan = plan, ActiveVariant = activeVariant };
    }

    private async Task<ResourceGraphExternalTarget?> ReadProspectiveDependencyAsync(ResourceScopeRef tenant, ResourceAddress consumer,
        ResourceGraphReference reference, string targetKind, CancellationToken cancellationToken)
    {
        if (planDependencyReader is null || reference.Output is not null
            || reference.Resource.ScopeRef is { } exact && exact != tenant && exact != ResourceScopeRef.Instance)
            return null;
        ResourceGraphExternalTarget? target;
        try
        {
            target = await planDependencyReader.ResolveAsync(new(new(tenant, consumer.Namespace, consumer.Kind, consumer.Name),
                targetKind, reference, [tenant, ResourceScopeRef.Instance]), cancellationToken);
        }
        catch (ResourceGraphExternalAmbiguousException)
        {
            return null;
        }
        if (target is null || reference.Uid is { } uid && target.Evidence.Uid != uid
            || reference.Generation is { } generation && target.Evidence.Generation != generation
            || reference.Version is { } version && target.Evidence.Version != version && !target.Publications.Contains(version, StringComparer.Ordinal))
            return null;
        return target;
    }

    private static bool Declares(Agentstration.ResourceManagement.Contracts.BootstrapResourceDocument document,
        ResourceGraphReference reference, string requiredKind)
    {
        var definition = BootstrapCompositionDependencyPlanner.Describe(document);
        return definition is not null && (reference.Output is { } output
            ? definition.Outputs.Any(item => item.Name == output && item.Kind == requiredKind)
            : reference.Version is null || definition.Publications.Contains(reference.Version, StringComparer.Ordinal));
    }

    private static string SymbolicId(ResourceAddress address) => "workspace:resource:" + string.Join(':',
        new[] { address.Namespace.Value, address.Kind, address.Name }.Select(Uri.EscapeDataString));
}
