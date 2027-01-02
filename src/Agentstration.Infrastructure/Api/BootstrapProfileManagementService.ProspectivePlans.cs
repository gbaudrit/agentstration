using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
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
        var profiles = loaded.Profiles.ToDictionary(profile => profile.Summary.Name, profile => profile.Summary, StringComparer.Ordinal);
        var revisions = loaded.Profiles.Select(profile => profile.CompositionRevision!).ToArray();
        var actions = new Dictionary<string, BootstrapDeclarativePlanAction>(StringComparer.Ordinal)
        {
            [CreateWorkspaceAction] = new(CreateWorkspaceAction, BootstrapDeclarativeActionKind.CreateWorkspace,
                null, tenant, null, null, ResourceGovernance.User, [], ["target"])
        };
        var issues = new List<BootstrapDeclarativePlanIssue>();
        var inputs = new List<BootstrapConfigurationInput>();
        BootstrapInputSelectionValidation.Validate(selection.Inputs);
        var packDeployments = packApplication is null ? null
            : await packApplication.DescribeAsync(revisions, null, activeVariant, issues, cancellationToken);
        if (packApplication is null && revisions.Any(profile => profile.Pack is not null))
            issues.Add(new("bootstrap_plan_pack_deployment_unavailable"));
        var roots = loaded.ProspectiveRoots.GroupBy(root => new ResourceAddress(root.Document.Metadata.Namespace,
            root.Document.Kind, root.Document.Metadata.Name)).ToDictionary(group => group.Key, group => group.ToArray());
        var plannedConsumers = new Dictionary<ResourceAddress, List<BootstrapPackConsumer>>();
        var pending = new Queue<ResourceAddress>(roots.Keys.OrderBy(SymbolicId, StringComparer.Ordinal));
        while (pending.TryDequeue(out var address))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var choices = roots[address];
            var id = SymbolicId(address);
            var root = choices[0];
            var pack = root.Publication.Pack;
            var consumer = pack is null ? null : BootstrapPackApplication.Consumer(revisions.Single(profile => profile.Pack == pack));
            if (choices.Any(choice => choice.Publication != root.Publication))
            {
                issues.Add(new("bootstrap_plan_action_conflict", id));
                continue;
            }
            if (root.Publication.ManagementIntent == Agentstration.ResourceManagement.Contracts.ResourceManifestManagementIntent.ExtensionManaged)
                issues.Add(new("bootstrap_plan_managed_authority_required", id));
            string? configurationDigest = null;
            var prepared = root.Document;
            try
            {
                var bound = DeclarativeBootstrapService.ResolveModelProviderBinding(root.Document,
                    root.Profile is null ? null : profiles.GetValueOrDefault(root.Profile), selection.Bindings);
                prepared = await BootstrapCompositionDependencyPlanner.PrepareAsync(bound, tenant, planExtensionReferences,
                    cancellationToken, planDependencyReader);
                (prepared, configurationDigest) = await bootstrap.PreviewProspectiveModelAsync(prepared, root.Profile,
                    loaded.Profiles, selection.Inputs ?? [], tenant, inputs, cancellationToken);
            }
            catch (Exception exception) when (exception is DeclarativeBootstrapException or InvalidOperationException)
            {
                issues.Add(new("bootstrap_plan_native_resource_unresolved", id));
            }
            var description = BootstrapCompositionDependencyPlanner.Describe(prepared);
            if (description is null)
            {
                issues.Add(new("bootstrap_plan_native_resource_unresolved", id));
                continue;
            }
            if (BootstrapResourceDependencyFamilies.RequestsCombinedStoreProfilePublication(prepared.Kind, prepared.Definition))
            {
                issues.Add(new(BootstrapResourceDependencyFamilies.CombinedStoreProfilePublication, id));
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
                        else
                        {
                            if (requirement.OrdersApplication) prerequisites.Add(SymbolicId(match));
                            if (consumer is not null && planned[0].Profile != consumer.Profile
                                && !BootstrapPackResourceAuthority.RequiresFamilyReceipt(match.Kind))
                            {
                                if (!plannedConsumers.TryGetValue(match, out var consumers))
                                    plannedConsumers.Add(match, consumers = []);
                                consumers.Add(consumer);
                            }
                        }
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
                    var borrowedAddress = borrowed.PublicationAddress ?? borrowed.Address;
                    var borrowedId = NativeGraph.Id(borrowedAddress);
                    var revision = new BootstrapCompositionDependencyRevision(borrowed.Evidence.Uid, borrowed.Evidence.Generation,
                        borrowed.Evidence.ETag, borrowed.Evidence.Version);
                    var reason = id + "/" + requirement.Name;
                    if (actions.TryGetValue(borrowedId, out var prior))
                    {
                        if (prior.ExpectedRevision != revision) issues.Add(new("bootstrap_plan_borrowed_revision_changed", borrowedId));
                        else actions[borrowedId] = prior with
                        {
                            Reasons = [.. prior.Reasons, reason],
                            PackConsumers = consumer is null ? prior.PackConsumers
                                : BootstrapPackApplication.Consumers([.. prior.PackConsumers ?? [], consumer])
                        };
                    }
                    else
                        actions.Add(borrowedId, new(borrowedId, BootstrapDeclarativeActionKind.Retain, borrowedAddress.Address,
                            borrowedAddress.ScopeRef, null, revision, null, [CreateWorkspaceAction], [reason], Deferred: true)
                        { PackConsumers = consumer is null ? null : [consumer] });
                    if (requirement.OrdersApplication) prerequisites.Add(borrowedId);
                }
            }
            var direct = composition.UnitRoots.Contains(root.Publication.Pin) || choices.Any(choice => choice.Profile is not null)
                || revisions.Any(profile => profile.UnitRoots.Any(unit => unit.Pin == root.Publication.Pin));
            var reasons = direct ? choices.Select(choice => choice.Profile is null ? "selected" : "profile:" + choice.Profile).ToArray()
                : ["dependency"];
            actions.Add(id, new(id, BootstrapDeclarativeActionKind.Create, address, null, null, null, pack is null ? ResourceGovernance.User : null,
                prerequisites, reasons, Deferred: true)
            { UnboundPublication = root.Publication with { ConfigurationDigest = configurationDigest }, ExpectedPack = pack });
        }
        foreach (var (address, consumers) in plannedConsumers)
        {
            var id = SymbolicId(address);
            if (actions.TryGetValue(id, out var action))
                actions[id] = action with { PackConsumers = BootstrapPackApplication.Consumers(consumers) };
        }
        if (selection.Inputs?.Any(selected => !inputs.Any(input => input.Profile == selected.Profile
            && input.Configuration == selected.Configuration)) == true)
            throw new DeclarativeBootstrapException("bootstrap_input_selection_invalid");
        foreach (var input in inputs.Where(input => !input.Configured))
            issues.Add(new("bootstrap_plan_input_missing", input.Profile + "/" + input.Resource));
        var plan = BootstrapDeclarativePlanBuilder.Build(actor, options with { PlannedWorkspace = workspace },
            new(BootstrapProfileScope.Workspace, null, workspace), activeVariant, revisions, actions.Values.ToArray(), issues, cancellationToken,
            packDeployments: packDeployments);
        return new(loaded.Profiles.Select(profile => profile.Summary).ToArray(), BootstrapProfileScope.Workspace, null, [], plan.Fingerprint, [])
        { DeclarativePlan = plan, ActiveVariant = activeVariant, Inputs = inputs.Distinct().ToArray() };
    }

    private async Task VerifyProspectiveConfigurationAsync(BootstrapProfileSelection? selection, BootstrapDeclarativePlan plan,
        Guid tenantId, CancellationToken cancellationToken)
    {
        var tenant = ResourceScopeRef.Tenant(tenantId);
        foreach (var action in plan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Retain
            && action.Resource?.Kind == StoreProfileKinds.Version))
        {
            var publication = action.Resource!.Value;
            if (action.Owner is not { } owner || action.ExpectedRevision is not { Version: { } version } pinned)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_borrowed_revision_changed");
            var observed = await ReadProspectiveDependencyAsync(tenant, publication,
                new(new(publication.Name, owner, publication.Namespace), version), publication.Kind, cancellationToken);
            if (observed is null || observed.Address != new ScopedResourceAddress(owner, publication.Namespace, publication.Kind, publication.Name)
                || new BootstrapCompositionDependencyRevision(observed.Evidence.Uid, observed.Evidence.Generation,
                    observed.Evidence.ETag, observed.Evidence.Version) != pinned)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_borrowed_revision_changed");
        }
        var configured = plan.Actions.Where(action => action.UnboundPublication?.ConfigurationDigest is not null).ToArray();
        if (configured.Length == 0) return;
        var composition = selection?.Composition ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable");
        await using var loaded = await bootstrap.InspectProspectiveWorkspaceAsync(composition, tenant, selection!.Variant, cancellationToken);
        var profiles = loaded.Profiles.ToDictionary(profile => profile.Summary.Name, profile => profile.Summary, StringComparer.Ordinal);
        foreach (var action in configured)
        {
            var address = action.Resource!.Value;
            var root = loaded.ProspectiveRoots.SingleOrDefault(root => root.Document.Kind == address.Kind
                && root.Document.Metadata.Namespace == address.Namespace && root.Document.Metadata.Name == address.Name);
            if (root is null || root.Publication.ContentDigest != action.UnboundPublication!.ContentDigest
                || bootstrap.BindProspectiveModelInput(DeclarativeBootstrapService.ResolveModelProviderBinding(root.Document,
                    root.Profile is null ? null : profiles.GetValueOrDefault(root.Profile), selection.Bindings), root.Profile, selection.Inputs ?? [], tenant).Digest
                    != action.UnboundPublication.ConfigurationDigest)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale");
        }
    }

    private async Task<ResourceGraphExternalTarget?> ReadProspectiveDependencyAsync(ResourceScopeRef tenant, ResourceAddress consumer,
        ResourceGraphReference reference, string targetKind, CancellationToken cancellationToken)
    {
        if (planDependencyReader is null || reference.Output is not null
            || reference.Resource.ScopeRef is null && BootstrapExistingDependencyResolver.DefaultsToConsumer(consumer.Kind, targetKind)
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
