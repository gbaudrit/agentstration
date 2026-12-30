using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using NativeGraph = Agentstration.ResourceGraph.ResourceGraph;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapCompositionPreview> PreviewDeclarativePlanAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        var composition = selection.Composition ?? throw new DeclarativeBootstrapException("Declaration planning requires a versioned composition.");
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        if (options.Mode == BootstrapDeclarativeSelectionMode.DependenciesOnly && composition.Profiles.Count != 0)
            throw new DeclarativeBootstrapException("bootstrap_dependency_only_profile_roots_invalid");
        if (options.PlannedWorkspace is not null)
            return await PreviewProspectiveWorkspacePlanAsync(selection, options, actor, cancellationToken);
        var target = composition.Scope switch
        {
            BootstrapProfileScope.Instance when selection.Target is null => ResourceScopeRef.Instance,
            BootstrapProfileScope.Tenant when selection.Target is { TenantId: { } tenant, WorkspaceId: null } => ResourceScopeRef.Tenant(tenant),
            BootstrapProfileScope.Workspace when selection.Target is { TenantId: not null, WorkspaceId: { } workspace } => ResourceScopeRef.Workspace(workspace),
            _ => throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid")
        };
        using var operationScope = PushTargetScope(await ResolveTargetContextAsync(selection.Target, actor, cancellationToken));
        var request = selection with { Composition = composition with { DependencyCandidates = composition.DependencyCandidates ?? [] } };
        var preview = await bootstrap.PreviewAsync(request, cancellationToken, actor);
        var proof = preview.Composition ?? throw new DeclarativeBootstrapException("bootstrap_plan_composition_unavailable");
        var dependency = proof.Dependencies ?? throw new DeclarativeBootstrapException("bootstrap_plan_dependencies_unavailable");
        var rootAddresses = proof.Roots.Select(root => root.Target).ToHashSet();
        var pins = proof.Roots.Concat(dependency.Discovered).ToDictionary(root => root.Target);
        var rows = preview.Resources.Where(resource => resource.ExactTarget is not null)
            .ToDictionary(resource => resource.ExactTarget!.Value);
        var issues = dependency.Issues.Select(issue => new BootstrapDeclarativePlanIssue(issue.Code, NativeGraph.Id(issue.Resource))).ToList();
        foreach (var cycle in dependency.Cycles)
            if (cycle.Count > 0) issues.Add(new("bootstrap_plan_dependency_cycle", cycle[0]));
        foreach (var input in preview.Inputs.Where(input => !input.Configured))
            issues.Add(new("bootstrap_plan_input_missing", input.Profile + "/" + input.Resource));
        var actions = new List<BootstrapDeclarativePlanAction>();
        foreach (var (address, pin) in pins)
        {
            var id = NativeGraph.Id(address);
            if (!rows.TryGetValue(address, out var row) || row.Disposition is not (BootstrapResourceDisposition.Create or BootstrapResourceDisposition.Skip))
            {
                issues.Add(new("bootstrap_plan_native_resource_unresolved", id));
                continue;
            }
            var current = await store.GetExactAsync<PlanResourceMetadata>(address, cancellationToken);
            if (row.Disposition == BootstrapResourceDisposition.Create && current is not null
                || row.Disposition == BootstrapResourceDisposition.Skip && current is null)
            {
                issues.Add(new("bootstrap_plan_native_revision_changed", id));
                continue;
            }
            if (pin.ManagementIntent == ResourceManifestManagementIntent.ExtensionManaged)
                issues.Add(new("bootstrap_plan_managed_authority_required", id));
            var incoming = dependency.Edges.Where(edge => edge.TargetAddress == address).ToArray();
            var reasons = incoming.Select(ReasonFor).ToList();
            if (rootAddresses.Contains(address)) reasons.Add("selected");
            reasons.AddRange(proof.Profiles.Where(profile => pin.Catalog is not null && profile.UnitRoots.Any(unit => unit.Pin == pin.Catalog))
                .Select(profile => "profile:" + profile.Profile));
            var prerequisites = dependency.Edges.Where(edge => edge.Consumer == address && edge.OrdersApplication && edge.TargetAddress is not null)
                .Select(edge => NativeGraph.Id(edge.TargetAddress!.Value)).ToArray();
            var revision = current is null ? null : new BootstrapCompositionDependencyRevision(current.Value.Uid, current.Value.Generation, current.ETag, null);
            var kind = row.Disposition == BootstrapResourceDisposition.Skip ? BootstrapDeclarativeActionKind.Retain : BootstrapDeclarativeActionKind.Create;
            actions.Add(new(id, kind, address.Address, address.ScopeRef, pin, revision,
                current?.Value.Governance ?? ResourceGovernance.User, prerequisites, reasons, row.ValidationDeferred));
        }

        foreach (var borrowed in dependency.Edges.Where(edge => edge.State == "Persisted" && edge.TargetAddress is { } address
            && !pins.ContainsKey(address)).GroupBy(edge => edge.TargetAddress!.Value))
        {
            var address = borrowed.Key;
            var id = NativeGraph.Id(address);
            var revisions = borrowed.Select(edge => edge.Revision).Distinct().ToArray();
            var current = await store.GetExactAsync<PlanResourceMetadata>(address, cancellationToken);
            if (current is null || revisions.Length != 1 || revisions[0] is not { } revision
                || revision.Uid != current.Value.Uid || revision.Generation != current.Value.Generation || revision.ETag != current.ETag)
            {
                issues.Add(new("bootstrap_plan_borrowed_revision_changed", id));
                continue;
            }
            actions.Add(new(id, BootstrapDeclarativeActionKind.Retain, address.Address, address.ScopeRef, null,
                revision, current.Value.Governance, [], borrowed.Select(ReasonFor).ToArray()));
        }
        var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, new(preview.Scope, target, null), preview.ActiveVariant,
            proof.Profiles, actions, issues, cancellationToken, preview.NativePlanEvidenceDigest);
        return preview with { Digest = plan.Fingerprint, DeclarativePlan = plan };
    }

    private static string ReasonFor(BootstrapCompositionDependencyEdge edge) =>
        NativeGraph.Id(edge.Consumer) + "/" + edge.Requirement;

    private sealed record PlanResourceMetadata : Resource;
}
