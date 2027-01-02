using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Flows;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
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
        var context = await ResolveTargetContextAsync(selection.Target, actor, cancellationToken);
        using var operationScope = BootstrapProvisionalAepPlan.UsesStage(composition)
            ? PushStagedActorScope(target, actor, context) : PushTargetScope(context);
        var request = selection with { Composition = composition with { DependencyCandidates = composition.DependencyCandidates ?? [] } };
        var projectionFlows = options.PackUpgrade is { } projectionUpgrade && packApplication is not null
            ? await packApplication.ReadUpgradeProjectionFlowsAsync(projectionUpgrade, target, context?.TenantId, cancellationToken) : null;
        var preview = await bootstrap.PreviewUpgradeAsync(request, projectionFlows, actor, cancellationToken);
        var proof = preview.Composition ?? throw new DeclarativeBootstrapException("bootstrap_plan_composition_unavailable");
        var dependency = proof.Dependencies ?? throw new DeclarativeBootstrapException("bootstrap_plan_dependencies_unavailable");
        var rootAddresses = proof.Roots.Select(root => root.Target).ToHashSet();
        var pins = proof.Roots.Concat(dependency.Discovered).ToDictionary(root => root.Target);
        var rows = preview.Resources.Where(resource => resource.ExactTarget is not null)
            .ToDictionary(resource => resource.ExactTarget!.Value);
        var packProfiles = proof.Profiles.Where(profile => profile.Pack is not null).ToDictionary(profile => profile.Profile, StringComparer.Ordinal);
        var issues = dependency.Issues.Select(issue => new BootstrapDeclarativePlanIssue(issue.Code, NativeGraph.Id(issue.Resource))).ToList();
        foreach (var cycle in dependency.Cycles)
            if (cycle.Count > 0) issues.Add(new("bootstrap_plan_dependency_cycle", cycle[0]));
        foreach (var input in preview.Inputs.Where(input => !input.Configured))
            issues.Add(new("bootstrap_plan_input_missing", input.Profile + "/" + input.Resource));
        var packDeployments = packApplication is null ? null
            : await packApplication.DescribeAsync(proof.Profiles, target, preview.ActiveVariant, issues, cancellationToken,
                includesArchiveUpgrade: options.PackUpgrade is not null, profileSummaries: preview.Profiles);
        if (packApplication is null && proof.Profiles.Any(profile => profile.Pack is not null))
            issues.Add(new("bootstrap_plan_pack_deployment_unavailable"));
        var upgradeModels = options.PackUpgrade is { } upgradeRequest && packApplication is not null
            && packDeployments is [var upgradeDeployment]
            ? await packApplication.ReadUpgradeVariantModelsAsync(upgradeRequest, upgradeDeployment, target, issues, cancellationToken)
            : null;
        var actions = new List<BootstrapDeclarativePlanAction>();
        foreach (var (address, pin) in pins)
        {
            var id = NativeGraph.Id(address);
            if (!rows.TryGetValue(address, out var row) || row.Disposition is not (BootstrapResourceDisposition.Create or BootstrapResourceDisposition.Skip))
            {
                issues.Add(new("bootstrap_plan_native_resource_unresolved", id));
                continue;
            }
            var profile = pin.Catalog is null ? proof.Profiles.SingleOrDefault(item => item.Profile == row.Profile) : null;
            var pack = profile?.Pack;
            var derived = pack is not null && BootstrapPackResourceAuthority.RequiresFamilyReceipt(address.Kind);
            var selected = upgradeModels?.GetValueOrDefault(address);
            var native = selected is null ? address : new ScopedResourceAddress(selected.ScopeRef, selected.Namespace, selected.Kind, selected.Name);
            var current = derived ? null : await ReadPlanResourceAsync(native, cancellationToken);
            if (selected is not null && (pack is null || row.Disposition != BootstrapResourceDisposition.Skip
                || current is null || current.Revision.Uid != selected.Uid || current.Revision.Generation != selected.Generation
                || current.Revision.Version != selected.Version || current.Revision.ETag != selected.ETag))
            {
                issues.Add(new("bootstrap_pack_upgrade_native_revision_changed", id));
                continue;
            }
            if (!derived && (row.Disposition == BootstrapResourceDisposition.Create && current is not null
                || row.Disposition == BootstrapResourceDisposition.Skip && current is null))
            {
                issues.Add(new("bootstrap_plan_native_revision_changed", id));
                continue;
            }
            var extensionManaged = pin.ManagementIntent == ResourceManifestManagementIntent.ExtensionManaged;
            if (extensionManaged && (pack is not null || managedTypes is null
                || !await managedTypes.CanPlanAsync(pin, current?.Revision.ETag, cancellationToken)))
                issues.Add(new("bootstrap_plan_managed_authority_required", id));
            var incoming = dependency.Edges.Where(edge => edge.TargetAddress == address).ToArray();
            var reasons = incoming.Select(ReasonFor).ToList();
            if (rootAddresses.Contains(address)) reasons.Add("selected");
            if (profile is not null) reasons.Add("profile:" + profile.Profile);
            reasons.AddRange(proof.Profiles.Where(profile => pin.Catalog is not null && profile.UnitRoots.Any(unit => unit.Pin == pin.Catalog))
                .Select(profile => "profile:" + profile.Profile));
            var prerequisites = dependency.Edges.Where(edge => edge.Consumer == address && edge.OrdersApplication && edge.TargetAddress is not null)
                .Select(edge => NativeGraph.Id(edge.TargetAddress!.Value)).ToArray();
            var kind = row.Disposition == BootstrapResourceDisposition.Skip ? BootstrapDeclarativeActionKind.Retain : BootstrapDeclarativeActionKind.Create;
            if (pack is not null && preview.Scope != BootstrapProfileScope.Workspace)
                issues.Add(new("bootstrap_plan_pack_workspace_required", id));
            if (pack is not null && current is not null && (packApplication is null
                || packDeployments?.SingleOrDefault(item => item.Archive == pack.Selection.Archive) is not { } approval
                || !await packApplication.IsRetainedOwnerAsync(approval, profile!.Profile, pin, current.Revision, current.Governance,
                    cancellationToken, native)))
                issues.Add(new("bootstrap_plan_managed_authority_required", id));
            actions.Add(new(id, kind, address.Address, address.ScopeRef, pin, current?.Revision,
                current?.Governance ?? (pack is null && !extensionManaged ? ResourceGovernance.User : null), prerequisites, reasons, row.ValidationDeferred)
            {
                ExpectedPack = pack,
                PackConsumers = derived ? null : PreflightPackConsumers(incoming, pack is null ? null : profile?.Profile),
                RetainedPackVariantModel = selected is null ? null : native,
                RetainedProjectionFlow = pack?.Selection.Archive.Identity == options.PackUpgrade?.PreviousArchive.Identity
                    ? projectionFlows?.GetValueOrDefault(address) : null
            });
        }

        foreach (var borrowed in dependency.Edges.Where(edge => edge.State == "Persisted" && edge.TargetAddress is { } address
            && !pins.ContainsKey(address)).GroupBy(edge => edge.TargetAddress!.Value))
        {
            var address = borrowed.Key;
            var id = NativeGraph.Id(address);
            var revisions = borrowed.Select(edge => edge.Revision).Distinct().ToArray();
            if (revisions is not [{ } revision]
                || await ReadPlanResourceAsync(address, cancellationToken, revision.Version) is not { } current
                || revision.Uid != current.Revision.Uid || revision.Generation != current.Revision.Generation || revision.ETag != current.Revision.ETag)
            {
                issues.Add(new("bootstrap_plan_borrowed_revision_changed", id));
                continue;
            }
            actions.Add(new(id, BootstrapDeclarativeActionKind.Retain, address.Address, address.ScopeRef, null,
                revision, current.Governance, [], borrowed.Select(ReasonFor).ToArray())
            { PackConsumers = PreflightPackConsumers(borrowed, null) });
        }
        if (options.PackUpgrade is { } upgrade)
        {
            if (packApplication is null) issues.Add(new("bootstrap_plan_pack_deployment_unavailable"));
            else packDeployments = await packApplication.DescribeUpgradeAsync(upgrade, target, dependency.IsComplete, proof.Profiles,
                actions, packDeployments, issues, cancellationToken, context?.TenantId);
        }
        if (target.Kind == ResourceScopeKind.Workspace
            && packDeployments?.Any(deployment => deployment.VariantComparison?.ModelChanges is { Count: > 0 }) == true)
        {
            try
            {
                packDeployments = await ReviewPackVariantChangesAsync(request, target, actor, dependency,
                    packDeployments, cancellationToken);
            }
            catch (Exception exception) when (exception is DeclarativeBootstrapException or ResourceValidationException
                or ResourceScopeAccessDeniedException)
            {
                issues.Add(new("bootstrap_pack_variant_evidence_unavailable"));
            }
        }
        if (options.PackVariantSwitch is { } variantSwitch)
        {
            var variant = await PlanPackVariantSwitchAsync(variantSwitch, request, target, actor, proof, packDeployments, issues, cancellationToken);
            var approved = BootstrapDeclarativePlanBuilder.Build(actor, options, new(preview.Scope, target, null), preview.ActiveVariant,
                proof.Profiles, variant.Actions, variant.Issues, cancellationToken, preview.NativePlanEvidenceDigest, variant.Deployments);
            return preview with { Digest = approved.Fingerprint, DeclarativePlan = approved, Resources = [] };
        }
        var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, new(preview.Scope, target, null), preview.ActiveVariant,
            proof.Profiles, actions, issues, cancellationToken, preview.NativePlanEvidenceDigest, packDeployments);
        if (options.AepPolicy is { } policy && plan.CanApprove)
            plan = await AuthorizeExplicitAepPlanAsync(plan, policy, cancellationToken);
        return preview with { Digest = plan.Fingerprint, DeclarativePlan = plan };

        IReadOnlyList<BootstrapPackConsumer>? PreflightPackConsumers(IEnumerable<BootstrapCompositionDependencyEdge> edges, string? supplier) =>
            BootstrapPackApplication.Consumers(edges.Where(edge => pins.TryGetValue(edge.Consumer, out var publication) && publication.Catalog is null
                && rows.TryGetValue(edge.Consumer, out var row) && row.Profile != supplier && packProfiles.ContainsKey(row.Profile))
                .Select(edge => BootstrapPackApplication.Consumer(packProfiles[rows[edge.Consumer].Profile])));
    }

    private static string ReasonFor(BootstrapCompositionDependencyEdge edge) =>
        NativeGraph.Id(edge.Consumer) + "/" + edge.Requirement;

    private async Task<PlanResourceRevision?> ReadPlanResourceAsync(ScopedResourceAddress address, CancellationToken cancellationToken,
        string? borrowedFlowVersion = null)
    {
        if (address.Kind == FlowResourceKinds.Flow && planFlows is not null)
        {
            if (borrowedFlowVersion is not null)
            {
                var exact = await BootstrapExistingDependencyResolver.ReadExactFlowPublicationAsync(planFlows, address, borrowedFlowVersion, cancellationToken);
                return exact is { } publication
                    ? new(new(publication.Flow.Uid, null, publication.Publication.ETag, borrowedFlowVersion), publication.Publication.Value.Governance)
                    : null;
            }
            var flow = await planFlows.GetExactAsync(address.ScopeRef, new(address.Name, address.Namespace), cancellationToken);
            return flow is null ? null : new(new(flow.Value.Uid, null, flow.ETag, flow.Value.Version), flow.Value.Governance);
        }
        if (address.Kind == StoreProfileKinds.Version)
        {
            var publication = await store.GetExactAsync<StoreProfileVersionResource>(address, cancellationToken);
            return publication is null ? null : new(new(publication.Value.Uid, publication.Value.Generation,
                publication.ETag, publication.Value.Version), publication.Value.Governance);
        }
        if (address.Kind == ConnectedServiceResourceKinds.ConnectedServiceOperationType && borrowedFlowVersion is not null)
        {
            var type = await store.GetExactAsync<ConnectedServiceOperationTypeResource>(address, cancellationToken);
            return type is { Value.Definition.Enabled: true }
                && type.Value.Definition.Versions.Any(version => version.Version == borrowedFlowVersion)
                ? new(new(type.Value.Uid, type.Value.Generation, type.ETag, borrowedFlowVersion), type.Value.Governance)
                : null;
        }
        var native = await store.GetExactAsync<PlanResourceMetadata>(address, cancellationToken);
        return native is null ? null : new(new(native.Value.Uid, native.Value.Generation, native.ETag, null), native.Value.Governance);
    }

    private sealed record PlanResourceRevision(BootstrapCompositionDependencyRevision Revision, ResourceGovernance Governance);
    private sealed record PlanResourceMetadata : Resource;
}
