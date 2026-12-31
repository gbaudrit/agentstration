using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Web.Hosting;

internal static class BootstrapPackStoreProducerBinding
{
    internal static bool IsBinding(BootstrapDeclarativePlanAction action) =>
        action.ExpectedPack is not null && action.Resource?.Kind == StoreProducerBootstrapResourceHandler.ResourceKind;

    internal static BootstrapDeclarativePlanAction? StoreAction(IEnumerable<BootstrapDeclarativePlanAction> actions,
        BootstrapDeclarativePlanAction binding)
    {
        if (!IsBinding(binding) || binding.Kind is not (BootstrapDeclarativeActionKind.Create or BootstrapDeclarativeActionKind.Retain)
            || binding.PackConsumers is { Count: > 0 }) return null;
        var stores = actions.Where(action => action.Resource?.Kind == StoreResourceKinds.Store
            && binding.DependsOn.Contains(action.Id, StringComparer.Ordinal)).Take(2).ToArray();
        return stores is [var store] && store.Kind == binding.Kind && store.Owner == binding.Owner
            && store.ExpectedPack == binding.ExpectedPack && store.Resource!.Value.Namespace == binding.Resource!.Value.Namespace
            && (store.Manifest is not null || store.UnboundPublication is not null) ? store : null;
    }

    internal static bool IsStoreRoot(IEnumerable<BootstrapDeclarativePlanAction> actions, BootstrapDeclarativePlanAction action) =>
        action.Resource?.Kind == StoreResourceKinds.Store && action.ExpectedPack is not null
        && actions.Any(binding => IsBinding(binding) && StoreAction(actions, binding)?.Id == action.Id);

    internal static IEnumerable<BootstrapDeclarativePlanIssue> ValidatePlan(IReadOnlyCollection<BootstrapDeclarativePlanAction> actions)
    {
        var bindings = actions.Where(IsBinding).Select(action => (Action: action, Store: StoreAction(actions, action))).ToArray();
        var duplicates = bindings.Where(item => item.Store is not null).GroupBy(item => item.Store!.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (action, store) in bindings)
        {
            if (store is null) yield return new("bootstrap_plan_store_producer_store_authority_required", action.Id);
            else if (duplicates.Contains(store.Id)) yield return new("bootstrap_plan_store_producer_store_conflict", action.Id);
        }
    }

    internal static bool MatchesCommittedBindingRevision(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction store,
        BootstrapDerivedNativeRevision observed)
    {
        if (store.Resource?.Kind != StoreResourceKinds.Store || store.Kind != BootstrapDeclarativeActionKind.Create) return false;
        var actions = execution.ApprovedPlan.Actions;
        // A producer binding changes the Store's ETag without changing its generation. Only its committed
        // receipt in this application can supersede the Store root's receipt for a downstream prerequisite.
        var candidates = actions.Where(action => StoreAction(actions, action)?.Id == store.Id).Take(2).ToArray();
        if (candidates is not [var binding] || execution.Steps.SingleOrDefault(step => step.Id == binding.Id) is not
            {
                State: BootstrapDeclarativeStepState.Committed, Key: var key,
                Receipt: { Derived.Outputs: [var output] } receipt
            } || receipt.ActionKey != key || output != observed)
            return false;
        BootstrapDeclarativeJournal.ValidateReceipt(execution, binding, receipt);
        return true;
    }

    internal static string StateDigest(StoreResource resource) => ResourceManifestCatalogReader.CanonicalDigest(
        JsonSerializer.SerializeToElement(resource with { ETag = null, Status = resource.Status with { ResourceVersion = null } }, JsonSerializerOptions.Web));

    internal static bool MatchesBoundState(StoreResource resource, Guid bindingUid, StoreProducerBindingInput input, string baselineDigest)
    {
        if (resource.Producers.SingleOrDefault(binding => binding.Uid == bindingUid) != new StoreProducerBinding(bindingUid, input)) return false;
        return StateDigest(resource with { Producers = resource.Producers.Where(binding => binding.Uid != bindingUid).ToArray() }) == baselineDigest;
    }

    internal static bool IsStateDigest(string? digest) => digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal)
        && digest[7..].All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
