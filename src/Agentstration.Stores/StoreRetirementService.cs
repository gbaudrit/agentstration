using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Stores;

public sealed record StoreRetirementPreview(string State, StoreDeletionGuarantee Guarantee, int ActiveReferences,
    DateTimeOffset? RetainUntil, bool CanRetire, string? BlockReason);

public sealed class StoreRetirementService(StoreService stores, StoreProfileManagementService profiles, IInstallationIdentity installation,
    IResourceScopeOperations scopes, IResourceAccessPolicyService access, IResourceStore resources, IRequestContextScopeFactory requestScopes,
    IStoreAllocation allocation, TimeProvider clock, IResourceGovernanceContext governance, IStoreExecutionLeaseReader? executionLeases = null)
{
    public async Task ReconcileExpiredAsync(CancellationToken ct)
    {
        using var system = requestScopes.PushSystem();
        var now = clock.GetUtcNow();
        const int pageSize = 100;
        for (var skip = 0; ; skip += pageSize)
        {
            var page = await resources.ListAsync<StoreResource>(StoreResourceKinds.Store, skip, pageSize, ct);
            foreach (var stored in page)
            {
                var store = stored.Value;
                if (store.ScopeRef is not { } scope || store.Status.ProvisioningState == ProvisioningState.Canceled
                    || store.Provisioning?.Policy is not { RetireOnExpiry: true, RetainUntil: { } due } || due > now)
                    continue;
                try { await RetireAsync(new(scope, store.Namespace, store.Kind, store.Name), stored.ETag, ct); }
                catch (Exception exception) when (exception is StoreException or ResourceConcurrencyException or Agentstration.Storage.StorageException)
                { /* An active grant, changed state or unavailable provider is reconsidered on a later pass. */ }
            }
            if (page.Count < pageSize) return;
        }
    }

    public async Task<StoreRetirementPreview> PreviewAsync(ScopedResourceAddress address, CancellationToken ct)
    {
        var stored = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct);
        var profile = await ProfileAsync(stored.Value, ct);
        return await EligibilityAsync(stored.Value, profile, clock.GetUtcNow(), ct);
    }

    public async Task<StoredResource<StoreResource>> RetireAsync(ScopedResourceAddress address, string? etag, CancellationToken ct)
    {
        var stored = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct);
        if (etag is null || stored.ETag != etag)
            throw new StoreException("store_revision_conflict", "Refresh the Store before retirement.", 409);

        return await scopes.WriteAsync(stored.Value, address.ScopeRef, AuthorizationPermissions.ResourcesDelete, async token =>
        {
            var store = stored.Value;
            if (store.Status.ProvisioningState == ProvisioningState.Canceled) return stored;
            var profile = await ProfileAsync(store, token);
            var now = clock.GetUtcNow();
            var eligibility = await EligibilityAsync(store, profile, now, token);
            if (!eligibility.CanRetire)
                throw new StoreException("store_retirement_" + eligibility.BlockReason, "The Store is not eligible for retirement.", 409);
            var identity = await installation.ReadAsync(token);
            var intent = store.Provisioning!;
            var fenced = await resources.PutExactAsync(address.ScopeRef, store with
            {
                Definition = store.Definition with { Enabled = false },
                Status = store.Status with { ProvisioningState = ProvisioningState.Deleting },
                Provisioning = intent with { Observation = "retirement-in-progress", RetryAfter = now.AddMinutes(1), UseLeases = [], RetainedReferences = [] }
            }, stored.ETag, ifNoneMatch: false, token);
            var result = await allocation.DeleteAsync(identity, fenced.Value, profile, token);
            var removed = result == StoreAllocationObservation.Deleted;
            return await resources.PutExactAsync(address.ScopeRef, fenced.Value with
            {
                Status = fenced.Value.Status with { ProvisioningState = removed ? ProvisioningState.Canceled : ProvisioningState.Deleting },
                Provisioning = fenced.Value.Provisioning! with
                {
                    Observation = removed ? "retired" : "retirement-uncertain",
                    RetryAfter = removed ? null : clock.GetUtcNow().AddSeconds(2)
                }
            }, fenced.ETag, ifNoneMatch: false, token);
        }, ct);
    }

    public Task AcquireUseAsync(BorrowedStoreReference reference, ResourceScopeRef consumer, StoreUseLease grant, CancellationToken ct) =>
        AcquireUseAsync(reference, consumer, grant, null, ct);

    public Task AcquireUseAsync(BorrowedStoreReference reference, ResourceScopeRef consumer,
        StoreUseLease grant, StoreUseLease? continuation, CancellationToken ct) =>
        AcquireAsync(reference, consumer, new(grant.GrantUid, grant.ExpiresAt), grant, continuation, ct);

    public Task RetainReferenceAsync(BorrowedStoreReference reference, ResourceScopeRef consumer,
        StoreUseReference grant, CancellationToken ct) =>
        AcquireAsync(reference, consumer, grant, null, null, ct);

    private async Task AcquireAsync(BorrowedStoreReference reference, ResourceScopeRef consumer,
        StoreUseReference grant, StoreUseLease? lease, StoreUseLease? continuation, CancellationToken ct)
    {
        if (grant.GrantUid == Guid.Empty || grant.ExpiresAt <= clock.GetUtcNow())
            throw new StoreException("store_use_grant_invalid", "The Store use grant is invalid.");
        var address = reference.Address;
        for (var attempt = 0; ; attempt++)
        {
            var stored = await stores.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct);
            var store = stored.Value;
            if (store.Uid != reference.Uid || store.Provisioning is not { } intent
                || !store.Definition.Enabled || store.Status.ProvisioningState != ProvisioningState.Succeeded)
                throw new StoreException("store_use_unavailable", "The Store does not accept a new use grant.", 409);
            var permission = await access.EvaluateAsync(new(store.Uid, address.ScopeRef, store.Namespace, store.Kind, store.Generation),
                consumer, ResourceAccessAction.Use, ct);
            if (!permission.Allowed)
                throw new StoreException("store_use_denied", "The Store is unavailable to the current scope.", 403);
            var now = clock.GetUtcNow();
            if (grant.ExpiresAt <= now)
                throw new StoreException("store_use_grant_invalid", "The Store use grant is invalid.");
            // Recheck at each conditional write. A prior assignment can finish bounded operations,
            // but another assignment or a new permanent reference cannot extend its lifetime.
            if (intent.Policy?.IsExpired(now) == true)
            {
                if (lease is not null && intent.UseLeases.Contains(lease) && await IsActiveAsync(lease, now, ct)) return;
                if (lease is not { ExecutionScope: null, ExpiresAt: not null } || continuation is not { ExecutionScope: not null }
                    || !intent.UseLeases.Contains(continuation) || !await IsActiveAsync(continuation, now, ct))
                    throw StoreBindingPolicy.Expired();
            }
            // A retained instance protects the allocation without reserving an execution slot.
            if (lease is null)
            {
                if (intent.Policy is { RetireOnExpiry: true, RetainUntil: { } limit } && (grant.ExpiresAt is null || grant.ExpiresAt > limit))
                    grant = grant with { ExpiresAt = limit };
                if (intent.RetainedReferences.Contains(grant)) return;
                if (intent.RetainedReferences.Any(item => item.GrantUid == grant.GrantUid && item.BindingGeneration > grant.BindingGeneration))
                    throw new StoreException("store_use_grant_stale", "The retained Store reference has changed.", 409);
                var active = intent.RetainedReferences.Where(item => item.GrantUid != grant.GrantUid
                    && (item.ExpiresAt is null || item.ExpiresAt > now));
                intent = intent with { RetainedReferences = [.. active, grant] };
            }
            else
            {
                if (intent.UseLeases.Contains(lease)) return;
                var retained = new List<StoreUseLease>();
                foreach (var item in intent.UseLeases)
                    if (item.GrantUid != grant.GrantUid && await IsActiveAsync(item, now, ct))
                        retained.Add(item);
                if (retained.Count >= 512)
                    throw new StoreException("store_use_capacity", "The Store has reached its concurrent use limit.", 409);
                intent = intent with { UseLeases = [.. retained, lease] };
            }
            try
            {
                using var system = requestScopes.PushSystem();
                await WriteUseStateAsync(stored, address, intent, ct);
                return;
            }
            catch (ResourceConcurrencyException) when (attempt < 5) { }
        }
    }

    public Task ReleaseUseAsync(BorrowedStoreReference reference, Guid grant, CancellationToken ct) =>
        ReleaseAsync(reference, grant, retainedReference: false, null, ct);

    public Task ReleaseReferenceAsync(BorrowedStoreReference reference, Guid grant, CancellationToken ct) =>
        ReleaseAsync(reference, grant, retainedReference: true, null, ct);

    public Task ReleaseReferenceAsync(BorrowedStoreReference reference, Guid grant, long beforeGeneration, CancellationToken ct) =>
        ReleaseAsync(reference, grant, retainedReference: true, beforeGeneration, ct);

    private async Task ReleaseAsync(BorrowedStoreReference reference, Guid grant, bool retainedReference, long? beforeGeneration,
        CancellationToken ct)
    {
        var address = reference.Address;
        using var system = requestScopes.PushSystem();
        for (var attempt = 0; ; attempt++)
        {
            var stored = await resources.GetExactAsync<StoreResource>(address, ct);
            if (stored?.Value is not { } store || store.Uid != reference.Uid || store.Provisioning is not { } intent) return;
            if (retainedReference)
            {
                // A late cleanup must never withdraw a reference re-established by a newer adoption.
                if (intent.RetainedReferences.All(item => item.GrantUid != grant || item.BindingGeneration >= beforeGeneration)) return;
                intent = intent with { RetainedReferences = intent.RetainedReferences.Where(item => item.GrantUid != grant).ToArray() };
            }
            else
            {
                if (intent.UseLeases.All(item => item.GrantUid != grant)) return;
                intent = intent with { UseLeases = intent.UseLeases.Where(item => item.GrantUid != grant).ToArray() };
            }
            try
            {
                await WriteUseStateAsync(stored, address, intent, ct);
                return;
            }
            catch (ResourceConcurrencyException) when (attempt < 5) { }
        }
    }

    private async Task WriteUseStateAsync(StoredResource<StoreResource> stored, ScopedResourceAddress address, StoreProvisioningIntent intent,
        CancellationToken ct)
    {
        var store = stored.Value;
        using var authority = store.Governance is { Origin.Kind: ResourceOriginKind.Pack, ManagedBy.Kind: ResourceManagementAuthorityKind.PackInstallation }
            ? governance.PushExact(store.Governance, address) : null;
        await resources.PutExactAsync(address.ScopeRef, store with { Provisioning = intent }, stored.ETag, false, ct);
    }

    private async Task<StoreProfileSnapshot> ProfileAsync(StoreResource store, CancellationToken ct)
    {
        if (store.Definition.ProfileVersion is not { } reference)
            throw new StoreException("store_profile_version_unavailable", "The Store does not have an exact profile publication.", 409);
        return (await profiles.ResolveForRetirementAsync(reference, new(store.ScopeRef!.Value, store.Address), ct)).Snapshot;
    }

    private async Task<StoreRetirementPreview> EligibilityAsync(StoreResource store, StoreProfileSnapshot profile,
        DateTimeOffset now, CancellationToken ct)
    {
        var intent = store.Provisioning;
        var guarantee = profile.Implementation.DeletionGuarantee;
        var grants = store.Producers.Count + (intent?.RetainedReferences.Count(item => item.ExpiresAt is null || item.ExpiresAt > now) ?? 0);
        foreach (var lease in intent?.UseLeases ?? [])
            if (await IsActiveAsync(lease, now, ct)) grants++;
        var retainUntil = intent?.Policy?.RetainUntil;
        var state = store.Status.ProvisioningState;
        var reason = state switch
        {
            ProvisioningState.Canceled => "confirmed",
            _ when intent?.RequiresEnsure != true || guarantee == StoreDeletionGuarantee.None => "unsupported",
            _ when grants > 0 => "referenced",
            _ when retainUntil > now || store.ModelRevisions.Count > 0 => "retained",
            ProvisioningState.Deleting when intent.RetryAfter > now => "pending",
            _ => null
        };
        return new(intent?.Observation ?? "unobserved", guarantee, grants, retainUntil, reason is null, reason);
    }

    private async Task<bool> IsActiveAsync(StoreUseLease lease, DateTimeOffset now, CancellationToken ct)
    {
        if (lease.ExpiresAt <= now) return false;
        return lease.ExecutionScope is not { } scope || executionLeases is null
            || await executionLeases.IsActiveAsync(scope, lease.GrantUid, ct);
    }
}
