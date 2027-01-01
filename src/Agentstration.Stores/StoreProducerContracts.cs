using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Stores;

public sealed record StoreProducerReference(ScopedResourceAddress Address, Guid Uid, long Generation);
public sealed record StoreProducerWriteScope(Guid? EntitySetUid = null);
public sealed record StoreProducerFreshnessPolicy(TimeSpan MaximumAge, bool RefreshOnDemand, TimeSpan? MaximumFallbackAge = null);
public sealed record StoreProducerBindingInput(StoreProducerReference Producer, StoreProducerWriteScope Scope,
    StoreProducerFreshnessPolicy Freshness, DataMaterializationReference? Materialization = null);
public sealed record StoreProducerCandidate(StoreProducerReference Producer, string DisplayName, StoreProducerWriteScope Scope,
    DataMaterializationReference? Materialization);
public sealed record StoreProducerReceipt(string Reference, string Digest);
public sealed record StoreProducerPublication(Guid ExecutionUid, string Reference, string Digest, DateTimeOffset AcquiredAt,
    DateTimeOffset PublishedAt)
{
    public IReadOnlyList<StoreProducerReceipt> AdditionalReceipts { get; init; } = [];

    public bool References(string id, string digest) => Reference == id && Digest == digest
        || AdditionalReceipts.Any(item => item.Reference == id && item.Digest == digest);
}

public sealed record StoreProducerBinding(Guid Uid, StoreProducerBindingInput Configuration, StoreProducerPublication? Publication = null,
    string? Failure = null, DateTimeOffset? RetryAfter = null, Guid? RefreshUid = null)
{
    public bool AutomaticallyReserved { get; init; }
}

public enum StoreProducerFreshness { Unknown, Fresh, Stale, Refreshing, Failed }
public sealed record StoreProducerStatus(StoreProducerBinding Binding, StoreProducerFreshness State, bool CanServeStale);
public sealed record StoreProducerInventory(StoreProducerFreshness State, IReadOnlyList<StoreProducerStatus> Producers);

public static class StoreProducerPolicy
{
    public static StoreProducerBinding Configure(Guid id, StoreProducerBindingInput input, StoreProducerBinding? previous) =>
        previous is not null && (previous.Configuration with { Freshness = input.Freshness }) == input
            ? previous with { Configuration = input, AutomaticallyReserved = false }
            : new(id, input);

    public static StoreResource RebindProjection(StoreResource store, Guid bindingUid, StoreProducerReference previous,
        StoreProducerReference successor, StructuredIngestionDesign destination)
    {
        if (previous.Address.Kind != "Projection" || previous.Address != successor.Address || previous.Uid != successor.Uid
            || previous.Generation >= long.MaxValue || successor.Generation != previous.Generation + 1
            || bindingUid == Guid.Empty || store.ScopeRef != previous.Address.ScopeRef
            || destination.Destination.Address.ScopeRef != previous.Address.ScopeRef || destination.Destination.Address.Address != store.Address || destination.Destination.Uid != store.Uid
            || destination.Materialization is null || store.ModelRevisions.LastOrDefault() is not { } model
            || model.Uid != destination.Destination.ModelRevisionUid || !model.EntitySets.Any(item => item.Uid == destination.EntitySetUid)
            || store.Producers.Where(item => item.Uid == bindingUid).ToArray() is not [{ RefreshUid: null, AutomaticallyReserved: false } binding]
            || binding.Configuration.Producer != previous || binding.Configuration.Scope.EntitySetUid != destination.EntitySetUid
            || binding.Configuration.Materialization != destination.Materialization)
            throw new ResourceConcurrencyException("The approved Store producer binding has changed or is refreshing.");

        return store with
        {
            Producers = store.Producers.Select(item => item.Uid == bindingUid
                ? item with { Configuration = item.Configuration with { Producer = successor } } : item).ToArray()
        };
    }

    public static StoreProducerPublication? Latest(StoreProducerPublication? current, StoreProducerPublication? candidate)
    {
        if (candidate is null) return current;
        if (current is null) return candidate;
        if (candidate.AcquiredAt != current.AcquiredAt)
            return candidate.AcquiredAt > current.AcquiredAt ? candidate : current;
        return candidate.PublishedAt > current.PublishedAt ? candidate : current;
    }

    public static bool Overlaps(StoreProducerWriteScope first, StoreProducerWriteScope second) =>
        first.EntitySetUid is null || second.EntitySetUid is null || first.EntitySetUid == second.EntitySetUid;

    public static StoreProducerStatus Observe(StoreProducerBinding binding, DateTimeOffset now)
    {
        var policy = binding.Configuration.Freshness;
        var publication = binding.Publication;
        var canServeStale = publication is not null && policy.MaximumFallbackAge is { } fallback
            && now - publication.AcquiredAt <= fallback;
        var state = binding switch
        {
            { RefreshUid: not null, RetryAfter: { } due } when due > now => StoreProducerFreshness.Refreshing,
            { Failure: not null } => StoreProducerFreshness.Failed,
            { Publication: null } => StoreProducerFreshness.Unknown,
            _ when now - publication!.AcquiredAt <= policy.MaximumAge => StoreProducerFreshness.Fresh,
            _ => StoreProducerFreshness.Stale
        };
        return new(binding, state, canServeStale);
    }

    public static StoreProducerInventory ObserveAll(IEnumerable<StoreProducerBinding> bindings, DateTimeOffset now)
    {
        var statuses = bindings.Select(binding => Observe(binding, now)).ToArray();
        return new(statuses.Length == 0 ? StoreProducerFreshness.Unknown : statuses.MaxBy(status => Severity(status.State))!.State, statuses);
    }

    private static int Severity(StoreProducerFreshness state) => state switch
    {
        StoreProducerFreshness.Failed => 5,
        StoreProducerFreshness.Refreshing => 4,
        StoreProducerFreshness.Unknown => 3,
        StoreProducerFreshness.Stale => 2,
        _ => 1
    };
}
