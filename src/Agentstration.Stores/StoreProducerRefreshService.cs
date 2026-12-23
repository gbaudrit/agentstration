using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Stores;

public interface IStoreProducerExecution
{
    Task<IReadOnlyList<StoreProducerCandidate>> ListCandidatesAsync(StoreResource store, CancellationToken ct);
    Task ValidateDestinationAsync(StoreResource store, StoreProducerBindingInput input, CancellationToken ct);
    Task<StoreProducerPublication> RefreshAsync(StoreResource store, StoreProducerBinding binding, Guid refreshUid,
        Func<string, CancellationToken, Task>? onExecutionStarted, CancellationToken ct);
}

public sealed class StoreProducerRefreshService(StoreService stores, StoreProducerRegistry registry,
    IResourceScopeOperations scopes, IResourceStore resources, StoreRetirementService retirement,
    IStoreProducerExecution execution, TimeProvider clock)
{
    public Task<StoreProducerStatus> RefreshAsync(ScopedResourceAddress address, Guid bindingUid, CancellationToken ct) =>
        RefreshAsync(address, bindingUid, null, ct);

    public async Task<StoreProducerStatus> RefreshAsync(ScopedResourceAddress address, Guid bindingUid,
        Func<string, CancellationToken, Task>? onExecutionStarted, CancellationToken ct)
    {
        var stored = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct);
        StoreProducerRegistry.RequireReady(stored.Value);
        return await scopes.WriteAsync(stored.Value, address.ScopeRef, AuthorizationPermissions.RunsExecute, async token =>
        {
            var binding = Exact(stored.Value, bindingUid);
            await registry.RequireProducerAsync(binding.Configuration.Producer, address.ScopeRef, token);
            var now = clock.GetUtcNow();
            var observed = StoreProducerPolicy.Observe(binding, now);
            if (observed.State is StoreProducerFreshness.Fresh or StoreProducerFreshness.Refreshing) return observed;
            if (!binding.Configuration.Freshness.RefreshOnDemand)
                throw new StoreException("store_producer_refresh_disabled", "This binding does not permit on-demand refresh.", 403);
            StoreProducerRegistry.RequirePublishedMapping(binding.Configuration);
            var id = binding.RefreshUid ?? Guid.NewGuid();
            var reserving = binding with { RefreshUid = id, RetryAfter = now.AddMinutes(3), Failure = null };
            try { await ReplaceAsync(stored, reserving, token); }
            catch (ResourceConcurrencyException)
            {
                var latest = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, token);
                var current = StoreProducerPolicy.Observe(Exact(latest.Value, bindingUid), now);
                if (current.State is StoreProducerFreshness.Refreshing or StoreProducerFreshness.Fresh) return current;
                throw;
            }

            var exact = new BorrowedStoreReference(address, stored.Value.Uid);
            var lease = new StoreUseLease(id, now.AddMinutes(3));
            StoreProducerPublication? publication = null;
            string? error = null;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2), clock);
                using var call = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, token);
                await retirement.AcquireUseAsync(exact, address.ScopeRef, lease, call.Token);
                var report = binding.RefreshUid is null ? onExecutionStarted : null;
                publication = await execution.RefreshAsync(stored.Value, reserving, id, report, call.Token);
            }
            catch (StoreProducerException exception) { error = exception.Code; }
            catch (StoreException exception) { error = exception.Code; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { error = "refresh-pending"; }
            finally
            {
                if (!token.IsCancellationRequested && error != "refresh-pending")
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2), clock);
                    try { await retirement.ReleaseUseAsync(exact, lease.GrantUid, deadline.Token); }
                    catch (Exception exception) when (exception is ResourceConcurrencyException or OperationCanceledException) { }
                }
            }

            for (var attempt = 0; ; attempt++)
            {
                var latest = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, token);
                var active = Exact(latest.Value, bindingUid);
                if (latest.Value.Uid != exact.Uid || active.RefreshUid != id)
                    throw new StoreException("store_producer_refresh_stale", "The binding changed while the refresh ran.", 409);
                var completed = active with
                {
                    Publication = StoreProducerPolicy.Latest(active.Publication, publication),
                    Failure = error,
                    RefreshUid = error == "refresh-pending" ? id : null,
                    RetryAfter = error == "refresh-pending" ? clock.GetUtcNow().AddSeconds(2) : null
                };
                try
                {
                    await ReplaceAsync(latest, completed, token);
                    return StoreProducerPolicy.Observe(completed, clock.GetUtcNow());
                }
                catch (ResourceConcurrencyException) when (attempt < 5) { }
            }
        }, ct);
    }

    private Task<StoredResource<StoreResource>> ReplaceAsync(StoredResource<StoreResource> stored, StoreProducerBinding binding, CancellationToken ct) =>
        resources.PutExactAsync(stored.Value.ScopeRef!.Value, stored.Value with
        { Producers = stored.Value.Producers.Select(item => item.Uid == binding.Uid ? binding : item).ToArray() }, stored.ETag, false, ct);

    private static StoreProducerBinding Exact(StoreResource store, Guid uid) =>
        store.Producers.SingleOrDefault(binding => binding.Uid == uid)
        ?? throw new StoreException("store_producer_not_found", "The Store producer binding is unavailable.", 404);
}

public sealed class StoreProducerException(string code) : Exception("The governed producer could not refresh the Store.")
{
    public string Code { get; } = code;
}
