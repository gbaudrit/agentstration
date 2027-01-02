using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

internal sealed class BootstrapApprovedPreflightException(string code, Exception? inner = null, bool awaitingProvider = false) : Exception(code, inner)
{
    public string Code { get; } = code;
    public bool AwaitingProvider { get; } = awaitingProvider;
}

public sealed partial class DeclarativeBootstrapService
{
    internal async Task<BootstrapDerivedEffectReceipt?> ApplyApprovedResourceAsync(BootstrapProfileSelection selection, BootstrapApplicationTarget? actualTarget,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action, ScopedResourceAddress address, Guid actor,
        Func<CancellationToken, Task> ensureFence, CancellationToken cancellationToken, BootstrapPackResourceAuthority? authority = null,
        string? derivedActionKey = null, bool observeOnly = false, bool continueConfirmedPartial = false)
    {
        LoadedBootstrapSelection? loaded = null;
        IDisposable? applicationScope = null;
        IDisposable? extensionScope = null;
        var writing = false;
        try
        {
            var composition = selection.Composition ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable");
            loaded = await (compositions ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable"))
                .LoadAsync(composition with { DependencyCandidates = composition.DependencyCandidates ?? [] }, actualTarget, cancellationToken,
                    variant: selection.Variant, profileBindings: selection.Bindings);
            var evidence = loaded.Composition ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable");
            if (evidence.Dependencies is not { IsComplete: true } graph)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_dependencies_unavailable");
            var approved = execution.ApprovedPlan;
            var revisions = evidence.Profiles.OrderBy(profile => profile.Profile, StringComparer.Ordinal)
                .ThenBy(profile => profile.Version, StringComparer.Ordinal).ThenBy(profile => profile.CompositionDigest, StringComparer.Ordinal);
            if (approved.Variant != BootstrapVariantSelection.Active(loaded.Profiles)
                || !approved.Profiles.Select(profile => profile.CompositionDigest).SequenceEqual(revisions.Select(profile => profile.CompositionDigest)))
                throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale");
            var pinned = evidence.Roots.Concat(graph.Discovered).ToDictionary(root => root.Target);
            var allowed = approved.Actions.Where(item => item.Resource is not null)
                .ToDictionary(item => new ScopedResourceAddress(item.Owner ?? address.ScopeRef, item.Resource!.Value.Namespace,
                    item.Resource.Value.Kind, item.Resource.Value.Name));
            if (!pinned.ContainsKey(address) || pinned.Any(item => !allowed.TryGetValue(item.Key, out var prior) || !MatchesPublication(prior, item.Value)))
                throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale");
            foreach (var edge in graph.Edges.Where(edge => edge.State == "Persisted" && edge.TargetAddress is not null))
            {
                if (!allowed.TryGetValue(edge.TargetAddress!.Value, out var prior))
                    throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale");
                var step = execution.Steps.Single(item => item.Id == prior.Id);
                var revision = prior.ExpectedRevision ?? step.Receipt?.Revision;
                if (revision is null || edge.Revision is not { } observed || revision.Uid != observed.Uid
                    || revision.Generation != observed.Generation || revision.ETag != observed.ETag
                    || prior.Manifest is null && prior.Resource?.Kind == FlowResourceKinds.Flow && revision.Version != observed.Version)
                    throw new BootstrapApprovedPreflightException("bootstrap_plan_borrowed_revision_changed");
            }
            var extensionManaged = action.Manifest?.ManagementIntent == ResourceManifestManagementIntent.ExtensionManaged;
            if (extensionManaged && (action.ExpectedPack is not null || managedTypes is null)
                || action.ExpectedPack is null && !extensionManaged && action.ExpectedGovernance?.IsManaged == true
                || action.ExpectedPack is not null && authority is null)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_managed_authority_required");
            if (governance is null || !handlers.TryGetValue(address.Kind, out var handler))
                throw new BootstrapApprovedPreflightException("bootstrap_plan_native_resource_unresolved");

            var profiles = OrderPlanProfiles(loaded, loaded.CompositionScope!.Value, address.ScopeRef);
            var profile = profiles.Single(item => item.Resources.Single().Resource is { } resource
                && resource.Kind == address.Kind && resource.Metadata.Namespace == address.Namespace && resource.Metadata.Name == address.Name);
            var source = profile.Resources.Single();
            if (action.ExpectedPack != profile.CompositionRevision?.Pack)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale");
            var fingerprints = new List<string>();
            var targetSelection = selection with { Target = actualTarget };
            var resolved = await ResolveBindingsAsync(loaded.Profiles, targetSelection, fingerprints, cancellationToken);
            var document = ResolveResource(source, profile, resolved);
            if (action.UnboundPublication is { ConfigurationDigest: { } configurationDigest }
                && BindProspectiveModelInput(document, profile.Summary.Name, selection.Inputs ?? [], address.ScopeRef).Digest != configurationDigest)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale");
            var operation = new BootstrapResourceOperationContext(profile.Summary.Name, profile.DirectoryPath, profile.Summary.Scope, actualTarget)
            { Inputs = selection.Inputs ?? [], ActorPrincipalId = actor, ApprovedActionKey = derivedActionKey };
            if (!handler.SupportsProfileScope(profile.Summary.Scope) || BootstrapExtensionReferencePreparation.ConsumerScope(operation) != address.ScopeRef)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_scope_or_budget_invalid");
            document = await extensionPreparation.ResolveDocumentAsync(document, handler.ExtensionReferencePaths,
                address.ScopeRef, fingerprints, cancellationToken);
            var planning = new BootstrapPlanningContext();
            if (resourcePreparation is not null)
            {
                if (address.Kind == DataSourceResourceKinds.DataSource)
                    RegisterCommittedDiscoveryDependencies(execution, action, address.ScopeRef, profiles, resolved, planning);
                var prepared = await resourcePreparation.PrepareAsync(document, operation, planning, applying: true, [], fingerprints, cancellationToken);
                if (prepared.Deferred) throw new BootstrapApprovedPreflightException("bootstrap_plan_dependency_unresolved", awaitingProvider: true);
                document = prepared.Document;
            }
            await BootstrapVariantSelection.ValidateCapabilitiesAsync(loaded.Profiles, document, address.ScopeRef, modelProfiles, cancellationToken);
            var declaration = profile.UnitOnly ? null : profile.CompositionRevision;
            var record = new ResourceBootstrapApplication(declaration is null ? string.Empty : BootstrapVersionHistory.DeclarativeProfileId(declaration),
                declaration?.Profile ?? string.Empty, declaration?.Version ?? string.Empty, execution.ApplicationId, address.ScopeRef, source.Location);
            if (derivedActionKey is not null)
            {
                if (!BootstrapDeclarativeJournal.RequiresDerivedReceipt(action))
                    throw new BootstrapApprovedPreflightException("bootstrap_plan_native_resource_unresolved");
                if (action.ExpectedPack is { } exact)
                {
                    if (authority is null) throw new BootstrapApprovedPreflightException("bootstrap_plan_managed_authority_required");
                    _ = await authority.ReadVerifiedClaimAsync(exact, record, address, cancellationToken, approved.Variant);
                }
                if (handler is StoreProducerBootstrapResourceHandler producer)
                    return await ApplyStoreProducerBindingAsync(execution, action, address, document, operation, profiles, record, producer,
                        authority, derivedActionKey, observeOnly, ensureFence, () => writing = true, cancellationToken);
                if (handler is not IBootstrapDerivedEffect derived)
                    throw new BootstrapApprovedPreflightException("bootstrap_plan_native_resource_unresolved");
                var retained = action.Kind == BootstrapDeclarativeActionKind.Retain;
                await ensureFence(cancellationToken);
                if (observeOnly || retained)
                {
                    var observed = await derived.ObserveAsync(document, operation, derivedActionKey, retained, cancellationToken);
                    if (observed is not null || retained || !continueConfirmedPartial
                        || !await derived.CanContinueAsync(document, operation, derivedActionKey, cancellationToken))
                        return observed;
                    await ensureFence(cancellationToken);
                }
                writing = true;
                _ = await handler.ApplyAsync(document, operation, cancellationToken);
                return await derived.ObserveAsync(document, operation, derivedActionKey, retained: false, cancellationToken)
                    ?? throw new InvalidOperationException("The approved command returned no exact native effect.");
            }
            if (extensionManaged)
            {
                var prepared = await managedTypes!.PrepareAsync(action.Manifest!, document.Definition, cancellationToken);
                document = document with { Definition = prepared.Definition };
                extensionScope = governance.PushExact(prepared.Authority, address);
            }
            var native = action.RetainedProjectionFlow is { } retainedFlow && handler is ProjectionBootstrapResourceHandler projection
                ? await projection.PlanRetainedVariantAsync(document, operation, planning, retainedFlow, cancellationToken)
                : await handler.PlanAsync(document, operation, planning, cancellationToken);
            if (observeOnly && action.ExpectedPack is not null && action.Kind == BootstrapDeclarativeActionKind.Retain
                && native.Disposition == BootstrapResourceDisposition.Skip)
                return null;
            if (action.Kind != BootstrapDeclarativeActionKind.Create || native.Disposition != BootstrapResourceDisposition.Create)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_native_revision_changed");
            if (action.ExpectedPack is null)
                applicationScope = governance.PushBootstrap(record,
                    (kind, ns, name, _) => kind == address.Kind && ns == address.Namespace && name == address.Name,
                    (_, _, _, _, _) => { });
            await ensureFence(cancellationToken);
            writing = true;
            var result = action.ExpectedPack is { } pack && authority is not null
                ? await authority.ReconcileAsync(pack, record, address, null, approved.Variant,
                    (_, token) => handler.ApplyAsync(document, operation, token), cancellationToken)
                : await handler.ApplyAsync(document, operation, cancellationToken);
            if (result != BootstrapResourceApplyResult.Created)
                throw new InvalidOperationException("The approved native create returned no committed effect.");
            return null;
        }
        catch (BootstrapApprovedPreflightException)
        {
            throw;
        }
        catch (BootstrapDerivedEffectFailedException)
        {
            throw;
        }
        catch (Exception exception) when (!writing && exception is not (OperationCanceledException or ResourceConcurrencyException))
        {
            var diagnostic = BootstrapFailureDiagnostics.Describe(exception);
            throw new BootstrapApprovedPreflightException(diagnostic.Code, exception,
                awaitingProvider: diagnostic.Category is "provider" or "timeout");
        }
        finally
        {
            applicationScope?.Dispose();
            extensionScope?.Dispose();
            if (loaded is not null) await loaded.DisposeAsync();
        }
    }

    private static void RegisterCommittedDiscoveryDependencies(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, ResourceScopeRef owner, IReadOnlyList<LoadedBootstrapProfile> profiles,
        IReadOnlyList<BootstrapBindingSelection> bindings, BootstrapPlanningContext planning)
    {
        foreach (var prerequisite in execution.Steps.Where(step => action.DependsOn.Contains(step.Id, StringComparer.Ordinal)))
        {
            if (prerequisite.State is not (BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained)
                || prerequisite.Receipt is not
                {
                    Address: { Kind: ConnectedServiceResourceKinds.ConnectedServiceOperationDiscovery } dependency,
                    Derived: { Kind: ConnectedServiceResourceKinds.ConnectedServiceOperationDiscovery, Outputs.Count: > 0 }
                }
                || dependency.ScopeRef != owner)
                continue;
            var profile = profiles.SingleOrDefault(item => item.Resources.Single().Resource is { } resource
                && resource.Kind == dependency.Kind && resource.Metadata.Namespace == dependency.Namespace && resource.Metadata.Name == dependency.Name)
                ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale");
            var declared = ResolveResource(profile.Resources.Single(), profile, bindings);
            planning.Register(dependency.Kind, dependency.Name, dependency.Namespace.Value, declared);
        }
    }

    private static bool MatchesPublication(BootstrapDeclarativePlanAction action, BootstrapCompositionRootEvidence actual)
    {
        if (action.Manifest is { } concrete)
            return concrete.Target == actual.Target && concrete.ContentDigest == actual.ContentDigest && concrete.Catalog == actual.Catalog
                && concrete.Source == actual.Source && concrete.ManifestPath == actual.ManifestPath
                && (action.Deferred || concrete.BindingDigest == actual.BindingDigest) && concrete.ManagementIntent == actual.ManagementIntent;
        return action.UnboundPublication is { } symbolic && symbolic.ContentDigest == actual.ContentDigest && symbolic.Pin == actual.Catalog
            && symbolic.Source == actual.Source && symbolic.ManagementIntent == actual.ManagementIntent;
    }
}
