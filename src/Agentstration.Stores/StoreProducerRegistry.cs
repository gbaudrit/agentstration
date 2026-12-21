using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Stores;

public sealed class StoreProducerRegistry(StoreService stores, IResourceStore resources, IResourceScopeOperations scopes,
    IResourceIdentityCatalog identities, IResourceAccessPolicyService access, IStoreProviderValidation provider,
    DataMaterializationService materializations, IStoreProducerExecution execution, TimeProvider clock)
{
    public async Task<StoreProducerInventory> ObserveAsync(ScopedResourceAddress address, CancellationToken ct)
    {
        var stored = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct);
        return StoreProducerPolicy.ObserveAll(stored.Value.Producers, clock.GetUtcNow());
    }

    public async Task<IReadOnlyList<StoreProducerCandidate>> ListCandidatesAsync(ScopedResourceAddress address, CancellationToken ct)
    {
        var stored = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct);
        RequireReady(stored.Value);
        var candidates = await execution.ListCandidatesAsync(stored.Value, ct);
        var visible = new List<StoreProducerCandidate>();
        foreach (var candidate in candidates)
        {
            try
            {
                await RequireProducerAsync(candidate.Producer, address.ScopeRef, ct);
                visible.Add(candidate);
            }
            catch (StoreException exception) when (exception.Code == "store_producer_unavailable") { }
        }
        return visible;
    }

    public async Task<StoredResource<StoreResource>> ConfigureAsync(ScopedResourceAddress address, Guid id, StoreProducerBindingInput input,
        string? etag, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var stored = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct);
        if (id == Guid.Empty || etag is null || stored.ETag != etag)
            throw new StoreException("store_producer_conflict", "Refresh the Store before changing its producer bindings.", 409);
        var store = stored.Value;
        return await scopes.WriteAsync(store, address.ScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var previous = await ValidateConfigurationAsync(store, id, input, applying: true, token);
            var other = store.Producers.Where(value => value.Uid != id);
            var binding = StoreProducerPolicy.Configure(id, input, previous);
            return await resources.PutExactAsync(address.ScopeRef, store with { Producers = [.. other, binding] }, etag, false, token);
        }, ct);
    }

    public Task<StoreProducerBinding?> PreviewConfigurationAsync(StoreResource store, Guid id, StoreProducerBindingInput input,
        CancellationToken ct) => scopes.WriteAsync(store, store.ScopeRef!.Value, AuthorizationPermissions.ResourcesWrite,
            token => ValidateConfigurationAsync(store, id, input, applying: false, token), ct);

    public static void ValidateFreshness(StoreProducerFreshnessPolicy fresh)
    {
        if (fresh is null || fresh.MaximumAge <= TimeSpan.Zero || fresh.MaximumAge > TimeSpan.FromDays(3650)
            || fresh.MaximumFallbackAge is { } fallback && (fallback < fresh.MaximumAge || fallback > TimeSpan.FromDays(3650)))
            throw new StoreException("store_producer_freshness_invalid", "Choose bounded freshness and fallback durations.");
    }

    private async Task<StoreProducerBinding?> ValidateConfigurationAsync(StoreResource store, Guid id, StoreProducerBindingInput input,
        bool applying, CancellationToken ct)
    {
        ValidateFreshness(input.Freshness);
        if (input.Freshness.RefreshOnDemand) RequirePublishedMapping(input);
        RequireReady(store);
        var scope = store.ScopeRef!.Value;
        var other = store.Producers.Where(value => value.Uid != id).ToArray();
        if (other.Length >= 32 || other.Any(value => StoreProducerPolicy.Overlaps(value.Configuration.Scope, input.Scope)))
            throw new StoreException("store_producer_overlap", "A different producer already has this write scope.", 409);
        var previous = store.Producers.SingleOrDefault(value => value.Uid == id);
        if ((applying || previous?.Configuration != input) && previous is { RefreshUid: not null } && previous.RetryAfter > clock.GetUtcNow())
            throw new StoreException("store_producer_refreshing", "Wait for the current refresh before editing this binding.", 409);
        await RequireProducerAsync(input.Producer, scope, ct);
        try { await execution.ValidateDestinationAsync(store, input, ct); }
        catch (StoreProducerException exception)
        { throw new StoreException("store_producer_destination_invalid", exception.Message, 409); }
        if (input.Scope.EntitySetUid is { } partition)
        {
            var model = store.ModelRevisions.LastOrDefault();
            var set = model?.EntitySets.SingleOrDefault(value => value.Uid == partition);
            if (model is null || set is null || input.Materialization is not { } exact)
                throw new StoreException("store_producer_partition_unverifiable", "A partition requires an adopted EntitySet and a published mapping.");
            var version = await materializations.ResolveAsync(exact, scope, ct);
            if (version.Target.DefinitionHash != model.Model.DefinitionHash || version.Mapping.TargetEntitySet != set.Name)
                throw new StoreException("store_producer_mapping_incompatible", "The published mapping targets a different model or EntitySet.");
            await provider.CheckAsync(new(store, model, set), new(scope, store.Address), ct);
        }
        else if (input.Freshness.RefreshOnDemand && input.Materialization is { } mapping)
            _ = await materializations.ResolveAsync(mapping, scope, ct);
        return previous;
    }

    internal static void RequirePublishedMapping(StoreProducerBindingInput input)
    {
        if (input.Materialization is null)
            throw new StoreException("store_producer_mapping_required", "On-demand refresh requires an exact published mapping.", 409);
    }

    public async Task<StoredResource<StoreResource>> DetachAsync(ScopedResourceAddress address, Guid id, string? etag, CancellationToken ct)
    {
        var stored = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct);
        if (etag is null || stored.ETag != etag)
            throw new StoreException("store_producer_conflict", "Refresh the Store before changing its producer bindings.", 409);
        var store = stored.Value;
        var binding = store.Producers.SingleOrDefault(value => value.Uid == id);
        if (binding is { RefreshUid: not null } && binding.RetryAfter > clock.GetUtcNow())
            throw new StoreException("store_producer_refreshing", "Wait for the current refresh before detaching this binding.", 409);
        return await scopes.WriteAsync(store, address.ScopeRef, AuthorizationPermissions.ResourcesWrite, token =>
            resources.PutExactAsync(address.ScopeRef, store with
            { Producers = store.Producers.Where(value => value.Uid != id).ToArray(), RequiresExplicitProducerBinding = true },
                etag, false, token), ct);
    }

    public Task RequireProducerAsync(StoreProducerReference producer, ResourceScopeRef consumer, CancellationToken ct) =>
        RequireProducerAsync(identities, access, producer, consumer, ct);

    public static async Task RequireProducerAsync(IResourceIdentityCatalog identities, IResourceAccessPolicyService access,
        StoreProducerReference producer, ResourceScopeRef consumer, CancellationToken ct)
    {
        if (producer.Uid == Guid.Empty || producer.Generation <= 0 || producer.Address.Kind is not ("DataSource" or "Projection"))
            throw new StoreException("store_producer_invalid", "Choose an exact Data Source or Projection.");
        var current = await identities.GetIdentityByUidAsync(producer.Uid, ct);
        if (current is null || current.ScopeRef != producer.Address.ScopeRef || current.Namespace != producer.Address.Namespace
            || current.Kind != producer.Address.Kind || current.Name != producer.Address.Name || current.Generation != producer.Generation)
            throw new StoreException("store_producer_unavailable", "The exact producer is unavailable.", 403);
        var decision = await access.EvaluateAsync(new(current.Uid, current.ScopeRef, current.Namespace, current.Kind, current.Generation),
            consumer, ResourceAccessAction.Use, ct);
        if (!decision.Allowed)
            throw new StoreException("store_producer_unavailable", "The exact producer is unavailable.", 403);
    }

    public static StoreProducerBinding? DemandWrite(StoreResource store, ScopedResourceAddress producer, Guid entitySet,
        DataMaterializationReference? mapping)
    {
        RequireReady(store);
        if (store.Producers.Count == 0 && !store.RequiresExplicitProducerBinding) return null;
        var matches = store.Producers.Where(binding => binding.Configuration.Producer.Address == producer
            && (binding.Configuration.Scope.EntitySetUid is null || binding.Configuration.Scope.EntitySetUid == entitySet)
            && binding.Configuration.Materialization == mapping).Take(2).ToArray();
        if (matches is not [var matched])
            throw new StoreException("store_producer_write_denied", "This producer has no matching EntitySet binding.", 403);
        return matched;
    }

    internal static void RequireReady(StoreResource store)
    {
        if (!store.Definition.Enabled || store.Status.ProvisioningState != ProvisioningState.Succeeded)
            throw new StoreException("store_allocation_unavailable", "The Store is not ready for writes.", 409);
    }
}
