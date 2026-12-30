using Agentstration.Bootstrap.Contracts;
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
    internal async Task ApplyApprovedResourceAsync(BootstrapProfileSelection selection, BootstrapApplicationTarget? actualTarget,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action, ScopedResourceAddress address, Guid actor,
        Func<CancellationToken, Task> ensureFence, CancellationToken cancellationToken)
    {
        BootstrapResourceApplyResult result;
        LoadedBootstrapSelection? loaded = null;
        IDisposable? applicationScope = null;
        var writing = false;
        try
        {
            var composition = selection.Composition ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable");
            loaded = await (compositions ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable"))
                .LoadAsync(composition with { DependencyCandidates = composition.DependencyCandidates ?? [] }, actualTarget, cancellationToken, variant: selection.Variant);
            var evidence = loaded.Composition ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable");
            if (evidence.Dependencies is not { IsComplete: true } graph)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_dependencies_unavailable");
            var approved = execution.ApprovedPlan;
            if (approved.Variant != BootstrapVariantSelection.Active(loaded.Profiles)
                || !approved.Profiles.Select(profile => profile.CompositionDigest).SequenceEqual(evidence.Profiles.Select(profile => profile.CompositionDigest)))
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
                    || revision.Generation != observed.Generation || revision.ETag != observed.ETag)
                    throw new BootstrapApprovedPreflightException("bootstrap_plan_borrowed_revision_changed");
            }
            if (action.ExpectedPack is not null || action.ExpectedGovernance?.IsManaged == true)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_managed_authority_required");
            if (governance is null || !handlers.TryGetValue(address.Kind, out var handler))
                throw new BootstrapApprovedPreflightException("bootstrap_plan_native_resource_unresolved");

            var profiles = OrderPlanProfiles(loaded, loaded.CompositionScope!.Value, address.ScopeRef);
            var profile = profiles.Single(item => item.Resources.Single().Resource is { } resource
                && resource.Kind == address.Kind && resource.Metadata.Namespace == address.Namespace && resource.Metadata.Name == address.Name);
            var source = profile.Resources.Single();
            var fingerprints = new List<string>();
            var targetSelection = selection with { Target = actualTarget };
            var resolved = await ResolveBindingsAsync(loaded.Profiles, targetSelection, fingerprints, cancellationToken);
            var document = ResolveResource(source, profile, resolved);
            var operation = new BootstrapResourceOperationContext(profile.Summary.Name, profile.DirectoryPath, profile.Summary.Scope, actualTarget)
            { Inputs = selection.Inputs ?? [], ActorPrincipalId = actor };
            if (!handler.SupportsProfileScope(profile.Summary.Scope) || BootstrapExtensionReferencePreparation.ConsumerScope(operation) != address.ScopeRef)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_scope_or_budget_invalid");
            document = await extensionPreparation.ResolveDocumentAsync(document, handler.ExtensionReferencePaths,
                address.ScopeRef, fingerprints, cancellationToken);
            var planning = new BootstrapPlanningContext();
            if (resourcePreparation is not null)
            {
                var prepared = await resourcePreparation.PrepareAsync(document, operation, planning, applying: true, [], fingerprints, cancellationToken);
                if (prepared.Deferred) throw new BootstrapApprovedPreflightException("bootstrap_plan_dependency_unresolved", awaitingProvider: true);
                document = prepared.Document;
            }
            var native = await handler.PlanAsync(document, operation, planning, cancellationToken);
            await BootstrapVariantSelection.ValidateCapabilitiesAsync(loaded.Profiles, document, address.ScopeRef, modelProfiles, cancellationToken);
            if (action.Kind != BootstrapDeclarativeActionKind.Create || native.Disposition != BootstrapResourceDisposition.Create)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_native_revision_changed");
            var declaration = profile.UnitOnly ? null : profile.CompositionRevision;
            var record = new ResourceBootstrapApplication(declaration is null ? string.Empty : BootstrapVersionHistory.DeclarativeProfileId(declaration),
                declaration?.Profile ?? string.Empty, declaration?.Version ?? string.Empty, execution.ApplicationId, address.ScopeRef, source.Location);
            applicationScope = governance.PushBootstrap(record, (kind, ns, name, _) => kind == address.Kind && ns == address.Namespace && name == address.Name,
                (_, _, _, _, _) => { });
            await ensureFence(cancellationToken);
            writing = true;
            result = await handler.ApplyAsync(document, operation, cancellationToken);
        }
        catch (BootstrapApprovedPreflightException)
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
            if (loaded is not null) await loaded.DisposeAsync();
        }
        if (result != BootstrapResourceApplyResult.Created)
            throw new InvalidOperationException("The approved native create returned no committed effect.");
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
