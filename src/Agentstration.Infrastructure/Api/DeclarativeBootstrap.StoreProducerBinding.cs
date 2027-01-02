using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Web.Hosting;

public sealed partial class DeclarativeBootstrapService
{
    private static async Task<BootstrapDerivedEffectReceipt?> ApplyStoreProducerBindingAsync(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, ScopedResourceAddress declaration, BootstrapResourceDocument document,
        BootstrapResourceOperationContext operation, IReadOnlyList<LoadedBootstrapProfile> profiles, ResourceBootstrapApplication bindingApplication,
        StoreProducerBootstrapResourceHandler handler, BootstrapPackResourceAuthority? authority, string key, bool observeOnly,
        Func<CancellationToken, Task> ensureFence,
        Action beginWrite, CancellationToken cancellationToken)
    {
        var actions = execution.ApprovedPlan.Actions;
        var root = BootstrapStoreProducerBinding.StoreAction(actions, action);
        var store = handler.StoreAddress(document, operation);
        if (root is null || root.Resource != store.Address || (root.Owner ?? declaration.ScopeRef) != store.ScopeRef
            || actions.Count(item => BootstrapStoreProducerBinding.StoreAction(actions, item)?.Id == root.Id) != 1)
            throw new BootstrapApprovedPreflightException("bootstrap_plan_store_producer_store_authority_required");

        var pack = root.ExpectedPack;
        var source = profiles.SingleOrDefault(profile => profile.Resources.Single().Resource is { } resource
            && resource.Metadata.Namespace == store.Namespace && resource.Kind == store.Kind && resource.Metadata.Name == store.Name);
        var previous = execution.Steps.Single(step => step.Id == root.Id);
        if (source?.CompositionRevision is not { } revision || revision.Pack != pack || revision.Profile != bindingApplication.Profile
            || previous is not
            {
                State: BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained,
                Receipt: { Address: { } priorAddress, Revision: { } prior, NativeStateDigest: { } baseline }
            }
            || priorAddress != store || !BootstrapStoreProducerBinding.IsStateDigest(baseline))
            throw new BootstrapApprovedPreflightException("bootstrap_plan_store_producer_store_authority_required");

        var application = new ResourceBootstrapApplication(BootstrapVersionHistory.DeclarativeProfileId(revision),
            revision.Profile, revision.Version, execution.ApplicationId, store.ScopeRef, source.Resources.Single().Location);
        if (pack is not null && (observeOnly || action.Kind == BootstrapDeclarativeActionKind.Retain))
            _ = await authority!.ReadVerifiedClaimAsync(pack, application, store, cancellationToken, execution.ApprovedPlan.Variant);

        var (native, input) = await handler.ReadApprovedAsync(document, operation, cancellationToken);
        var uid = StoreProducerBootstrapResourceHandler.BindingId(declaration, prior.Uid);
        var retained = action.Kind == BootstrapDeclarativeActionKind.Retain;
        if (native.Value.Uid != prior.Uid || native.Value.Generation != prior.Generation || pack is null && native.Value.Governance.IsManaged
            || !retained && native.Value.Governance.AppliedBy?.ApplicationId != execution.ApplicationId)
            throw new BootstrapApprovedPreflightException("bootstrap_plan_native_revision_changed");
        if (retained)
        {
            await ensureFence(cancellationToken);
            return native.ETag == prior.ETag && BootstrapStoreProducerBinding.StateDigest(native.Value) == baseline
                && native.Value.Producers.SingleOrDefault(item => item.Uid == uid)?.Configuration == input
                ? Receipt(native.ETag) : null;
        }
        if (observeOnly)
        {
            await ensureFence(cancellationToken);
            return native.ETag != prior.ETag && BootstrapStoreProducerBinding.MatchesBoundState(native.Value, uid, input, baseline)
                ? Receipt(native.ETag) : null;
        }
        if (native.ETag != prior.ETag || BootstrapStoreProducerBinding.StateDigest(native.Value) != baseline
            || native.Value.Producers.Any(item => item.Uid == uid))
            throw new BootstrapApprovedPreflightException("bootstrap_plan_native_revision_changed");

        var updated = pack is null ? await ApplyAsync(cancellationToken)
            : await authority!.ReconcileAsync(pack, application, store, native.Value.Governance, execution.ApprovedPlan.Variant,
                (_, token) => ApplyAsync(token), cancellationToken);
        var (confirmed, latestInput) = await handler.ReadApprovedAsync(document, operation, cancellationToken);
        if (confirmed.ETag != updated.ETag || latestInput != input
            || !BootstrapStoreProducerBinding.MatchesBoundState(confirmed.Value, uid, input, baseline))
            throw new BootstrapApprovedPreflightException("bootstrap_plan_native_revision_changed");
        return Receipt(confirmed.ETag);

        async Task<StoredResource<StoreResource>> ApplyAsync(CancellationToken token)
        {
            await ensureFence(token);
            beginWrite();
            return await handler.ApplyApprovedAsync(store, uid, input, native.ETag, token);
        }

        BootstrapDerivedEffectReceipt Receipt(string etag) => new(declaration.Kind, key, uid, null, [new(store, prior with { ETag = etag })]);
    }
}
