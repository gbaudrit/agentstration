using Agentstration.Bootstrap.Contracts;
using Agentstration.Stores;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task RequireDerivedActionFenceAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecution execution,
        BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action, CancellationToken cancellationToken,
        bool allowCancellation = false)
    {
        if (BootstrapPackStoreProducerBinding.IsBinding(action))
            await CheckStoreProducerPrerequisitesAsync(execution, action, cancellationToken);
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken, allowCancellation);
    }

    private async Task<BootstrapDeclarativeEffectReceipt> AddStoreStateProofAsync(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, BootstrapDeclarativeEffectReceipt receipt, CancellationToken cancellationToken)
    {
        if (!BootstrapPackStoreProducerBinding.IsStoreRoot(execution.ApprovedPlan.Actions, action)) return receipt;
        if (receipt.Address is not { } target || receipt.Revision is not { } prior
            || await store.GetExactAsync<StoreResource>(target, cancellationToken) is not { } current
            || current.Value.Uid != prior.Uid || current.Value.Generation != prior.Generation || current.ETag != prior.ETag)
            throw new BootstrapApprovedPreflightException("bootstrap_plan_native_revision_changed");
        return receipt with { NativeStateDigest = BootstrapPackStoreProducerBinding.StateDigest(current.Value) };
    }

    private async Task CheckStoreProducerPrerequisitesAsync(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction binding, CancellationToken cancellationToken)
    {
        var actions = execution.ApprovedPlan.Actions;
        var storeRoot = BootstrapPackStoreProducerBinding.StoreAction(actions, binding)
            ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_store_producer_store_authority_required");
        var byId = actions.ToDictionary(action => action.Id, StringComparer.Ordinal);
        var steps = execution.Steps.ToDictionary(step => step.Id, StringComparer.Ordinal);
        var pending = new Stack<string>(binding.DependsOn);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryPop(out var id))
        {
            if (!visited.Add(id)) continue;
            if (!byId.TryGetValue(id, out var prerequisite) || !steps.TryGetValue(id, out var step)
                || step is not { State: BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained, Receipt: { } receipt })
                throw new BootstrapApprovedPreflightException("bootstrap_plan_store_producer_prerequisite_changed");
            foreach (var dependency in prerequisite.DependsOn) pending.Push(dependency);
            if (id == storeRoot.Id || prerequisite.Kind == BootstrapDeclarativeActionKind.CreateWorkspace) continue;
            if (receipt.Derived is { } derived)
            {
                foreach (var output in derived.Outputs) await RequireRevisionAsync(output);
            }
            else if (receipt.Address is { } address && receipt.Revision is { } revision)
                await RequireRevisionAsync(new(address, revision), prerequisite);
            else throw new BootstrapApprovedPreflightException("bootstrap_plan_store_producer_prerequisite_changed");
        }

        async Task RequireRevisionAsync(BootstrapDerivedNativeRevision expected, BootstrapDeclarativePlanAction? root = null)
        {
            var observed = (await ReadPlanResourceAsync(expected.Address, cancellationToken))?.Revision;
            if (observed is null || observed.Uid != expected.Revision.Uid || observed.Generation != expected.Revision.Generation)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_store_producer_prerequisite_changed");
            if (observed.ETag != expected.Revision.ETag && (root is null
                || !BootstrapPackStoreProducerBinding.MatchesCommittedBindingRevision(execution, root, new(expected.Address, observed))))
                throw new BootstrapApprovedPreflightException("bootstrap_plan_store_producer_prerequisite_changed");
        }
    }
}
