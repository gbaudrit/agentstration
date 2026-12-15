using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.Stores;

public sealed record BorrowedStoreReference(ScopedResourceAddress Address, Guid Uid);
public sealed record StoreBindingSelection(BorrowedStoreReference? Existing, StoreProfileVersionReference? Profile,
    StoreBindingPolicy Policy);
public sealed record StoreBindingPreview(ScopedResourceAddress Target, Guid? StoreUid, bool Borrows, StoreProfileVersionReference Profile);
public sealed record ManualStoreBindingRequest(Guid BindingUid, string DisplayName, BorrowedStoreReference? Existing = null,
    StoreProfileVersionReference? Profile = null, ResourceScopeRef? ScopeRef = null, ResourceNamespace? Namespace = null);

public enum StoreAllocationObservation { Ready, Missing, Conflict, Unavailable, Uncertain, Deleted }

public interface IStoreAllocation
{
    Task<StoreAllocationObservation> EnsureAsync(InstallationUid installation, StoreResource store,
        StoreProfileSnapshot profile, CancellationToken cancellationToken);

    Task<StoreAllocationObservation> InspectAsync(InstallationUid installation, StoreResource store,
        StoreProfileSnapshot profile, CancellationToken cancellationToken);

    Task<StoreAllocationObservation> DeleteAsync(InstallationUid installation, StoreResource store,
        StoreProfileSnapshot profile, CancellationToken cancellationToken);
}

public sealed class StoreBindingService(IInstallationIdentity installation, StoreService stores, StoreProfileManagementService profiles,
    IResourceStore resources, IResourceScopeOperations scopes, IResourceAccessPolicyService access,
    IStoreAllocation allocation, TimeProvider clock)
{
    public async Task<StoreBindingPreview> PreviewManualAsync(ManualStoreBindingRequest request, CancellationToken ct)
    {
        var (selection, owner, ns, evidence) = await ManualAsync(request, ct);
        return await PreviewAsync(selection, owner, ns, evidence, ct);
    }

    public async Task<StoreResource> ResolveManualAsync(ManualStoreBindingRequest request, CancellationToken ct)
    {
        var (selection, owner, ns, evidence) = await ManualAsync(request, ct);
        return await ResolveAsync(selection, owner, ns, evidence, request.DisplayName, ct);
    }

    private async Task<(StoreBindingSelection Selection, ResourceScopeRef Owner, ResourceNamespace Namespace, StoreBindingResolutionContext Evidence)>
        ManualAsync(ManualStoreBindingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var owner = request.ScopeRef ?? scopes.DefaultScopeRef(StoreResourceKinds.Store);
        var instance = await installation.ReadAsync(ct);
        return (new(request.Existing, request.Profile, new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None)),
            owner, request.Namespace ?? ResourceNamespace.Default,
            new(new("AdministrativeScope", owner.TargetId ?? instance.Value), request.BindingUid, [], null, null));
    }

    public Task<StoreBindingPreview> PreviewAsync(StoreBindingSelection selection, ResourceScopeRef owner,
        ResourceNamespace ns, StoreBindingResolutionContext context, CancellationToken ct) =>
        PreviewAsync(selection, owner, ns, context, null, ct);

    public async Task<StoreBindingPreview> PreviewAsync(StoreBindingSelection selection, ResourceScopeRef owner,
        ResourceNamespace ns, StoreBindingResolutionContext context, StoreUseLease? continuation, CancellationToken ct)
    {
        var (preview, _, _) = await EvaluateAsync(selection, owner, ns, context, continuation, ct);
        return preview;
    }

    public async Task<StoreResource> ResolveAsync(StoreBindingSelection selection, ResourceScopeRef owner,
        ResourceNamespace ns, StoreBindingResolutionContext context, string displayName, CancellationToken ct)
    {
        var (preview, key, profile) = await EvaluateAsync(selection, owner, ns, context, null, ct);
        var target = preview.Target;
        var current = await resources.GetExactAsync<StoreResource>(target, ct);
        if (preview.Borrows)
            return RequireBorrowed(selection.Existing!, current).Value;
        if (current is null)
        {
            try
            {
                current = await stores.CreateAsync(new(target.Name, displayName, owner, target.Namespace, ProfileVersion: preview.Profile),
                    key, selection.Policy, ct);
            }
            catch (ResourceConcurrencyException)
            {
                current = await resources.GetExactAsync<StoreResource>(target, ct);
                if (current is null) throw;
            }
        }
        if (current.Value.Provisioning is not { } intent || intent.ResolutionKey != key || intent.Policy != selection.Policy
            || current.Value.Definition.ProfileVersion != preview.Profile)
            throw new StoreException("store_binding_conflict", "This Store reservation uses a different profile or policy.", 409);

        if (current.Value.Status.ProvisioningState == ProvisioningState.Succeeded)
        {
            var permission = await access.EvaluateAsync(new(current.Value.Uid, owner, current.Value.Namespace,
                current.Value.Kind, current.Value.Generation), owner, ResourceAccessAction.Use, ct);
            if (!permission.Allowed) throw BorrowUnavailable();
            return (await ReconcileAsync(current, key.Installation, profile, ct)).Value;
        }

        var reconciled = await scopes.WriteAsync(current.Value, owner, AuthorizationPermissions.ResourcesWrite,
            token => ReconcileAsync(current, key.Installation, profile, token), ct);
        return reconciled.Value;
    }

    public async Task<StoredResource<StoreResource>> ReconcileManualAsync(StoredResource<StoreResource> current, CancellationToken ct)
    {
        var store = current.Value;
        if (store.Provisioning?.RequiresEnsure != true || store.Definition.ProfileVersion is not { } exact)
            return current;
        var owner = store.ScopeRef!.Value;
        var profile = await profiles.ResolveAsync(exact, new StorageResolutionContext(owner, store.Address), ct);
        var scope = await installation.ReadAsync(ct);
        return await scopes.WriteAsync(store, owner, AuthorizationPermissions.ResourcesWrite,
            token => ReconcileAsync(current, scope, profile.Snapshot, token), ct);
    }

    public async Task<(InstallationUid Installation, StoreResource Store, StoreProfileSnapshot Profile)> ResolveContentAsync(
        ManagedStorageContentTarget target, StorageResolutionContext consumer, CancellationToken ct)
    {
        var stored = RequireBorrowed(new(target.Address, target.Uid),
            await resources.GetExactAsync<StoreResource>(target.Address, ct));
        var store = stored.Value;
        var permission = await access.EvaluateAsync(new(store.Uid, target.Address.ScopeRef, store.Namespace, store.Kind, store.Generation),
            consumer.ConsumerScopeRef, ResourceAccessAction.Use, ct);
        if (!permission.Allowed || store.Provisioning?.RequiresEnsure != true)
            throw BorrowUnavailable();
        if (target.OperationLeaseUid is { } grant && !store.Provisioning.UseLeases.Any(lease =>
            lease.GrantUid == grant && lease.ExecutionScope is null && lease.ExpiresAt > clock.GetUtcNow()))
            throw BorrowUnavailable();
        var identity = await installation.ReadAsync(ct);
        var profile = (await profiles.ResolveAsync(store.Definition.ProfileVersion!, consumer, ct)).Snapshot;
        if (HasInspection(profile) && await allocation.InspectAsync(identity, store, profile, ct) != StoreAllocationObservation.Ready)
            throw new StoreException("store_allocation_unavailable", "The previously admitted Store allocation is unavailable.", 409);
        return (identity, store, profile);
    }

    private async Task<(StoreBindingPreview Preview, InstanceResolutionKey Key, StoreProfileSnapshot Profile)> EvaluateAsync(
        StoreBindingSelection selection, ResourceScopeRef owner, ResourceNamespace ns, StoreBindingResolutionContext context,
        StoreUseLease? continuation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if ((selection.Existing is null) == (selection.Profile is null))
            throw new StoreException("store_binding_choice_invalid", "Choose one existing Store or one exact published profile.");
        var key = StoreBindingIdentity.Resolve(await installation.ReadAsync(ct), owner, selection.Policy, context, ns);
        var consumer = new ResourceAddress(ns, StoreResourceKinds.Store, StoreBindingIdentity.AddressName(key));
        if (selection.Existing is { } existing)
        {
            if (selection.Policy.MinimumRemoval != StoreDeletionGuarantee.None)
                throw new StoreException("store_binding_borrowed_cleanup", "A borrowed Store cannot satisfy a cleanup obligation.");
            var stored = RequireBorrowed(existing, await resources.GetExactAsync<StoreResource>(existing.Address, ct));
            var store = stored.Value;
            var scoped = store.Provisioning;
            if (scoped?.Policy is { } policy
                && (policy.Visibility == StoreVisibility.Private && scoped.ResolutionKey?.FunctionalOwner != key.FunctionalOwner
                    || policy.Lifetime == StoreLifetime.Contextual && scoped.ResolutionKey?.Context != key.Context
                    || policy.Isolation == InitiatorIsolationMode.PerInitiatorIdentity && scoped.ResolutionKey?.InitiatorIdentity != key.InitiatorIdentity
                    || policy.Isolation == InitiatorIsolationMode.PerInitiatorRun && scoped.ResolutionKey?.InitiatorRun != key.InitiatorRun))
                throw new StoreException("store_binding_partition_mismatch", "The existing Store partition is incompatible.", 403);
            var permission = await access.EvaluateAsync(new(store.Uid, existing.Address.ScopeRef, store.Namespace, store.Kind, store.Generation),
                owner, ResourceAccessAction.Use, ct);
            if (!permission.Allowed)
                throw BorrowUnavailable();
            RequireAdmission(scoped?.Policy, scoped, continuation);
            var reference = store.Definition.ProfileVersion!;
            var profile = await profiles.ResolveAsync(reference, new(owner, consumer), ct);
            return (new(existing.Address, store.Uid, true, reference), key, profile.Snapshot);
        }
        var selected = selection.Profile!;
        var snapshot = (await profiles.ResolveAsync(selected, new(owner, consumer), ct)).Snapshot;
        if (!snapshot.Implementation.Operations.Any(operation => operation.Profile == "asc.store/1" && operation.Operation == "store.ensure")
            || snapshot.Implementation.DeletionGuarantee < selection.Policy.MinimumRemoval)
            throw new StoreException("store_binding_capability_missing", "The profile cannot satisfy provisioning or removal for this binding.");
        var target = new ScopedResourceAddress(owner, ns, consumer.Kind, consumer.Name);
        var reserved = await resources.GetExactAsync<StoreResource>(target, ct);
        if (reserved is { Value: var present }
            && (present.Provisioning?.ResolutionKey != key || present.Provisioning.Policy != selection.Policy
                || present.Definition.ProfileVersion != selected))
            throw new StoreException("store_binding_conflict", "This Store reservation uses a different profile or policy.", 409);
        RequireAdmission(selection.Policy, reserved?.Value.Provisioning, continuation);
        return (new(target, reserved?.Value.Uid, false, selected), key, snapshot);
    }

    private void RequireAdmission(StoreBindingPolicy? policy, StoreProvisioningIntent? intent, StoreUseLease? continuation)
    {
        if (policy?.IsExpired(clock.GetUtcNow()) == true
            && (continuation is not { ExecutionScope: not null } || intent?.UseLeases.Contains(continuation) != true))
            throw StoreBindingPolicy.Expired();
    }

    private static StoredResource<StoreResource> RequireBorrowed(BorrowedStoreReference target, StoredResource<StoreResource>? stored)
    {
        if (target.Address.Kind != StoreResourceKinds.Store || target.Uid == Guid.Empty || stored?.Value is not { } store
            || store.Uid != target.Uid || !store.Definition.Enabled || store.Definition.ProfileVersion is null
            || store.Status.ProvisioningState != ProvisioningState.Succeeded)
            throw BorrowUnavailable();
        return stored;
    }

    private async Task<StoredResource<StoreResource>> ReconcileAsync(StoredResource<StoreResource> current, InstallationUid identity,
        StoreProfileSnapshot profile, CancellationToken ct)
    {
        var store = current.Value;
        var intent = store.Provisioning!;
        var scope = store.ScopeRef!.Value;
        if (store.Status.ProvisioningState is ProvisioningState.Deleting or ProvisioningState.Canceled
            || intent.Observation is "previous-allocation-unavailable" or "configuration-conflict"
            || intent.RetryAfter > clock.GetUtcNow())
            return current;

        // The persisted observation distinguishes an uncertain inspection from an uncertain initial ensure.
        // Only re-inspect an allocation that has already been ready, even after a restart.
        if (store.Status.ProvisioningState == ProvisioningState.Succeeded || intent.Observation == "inspection-uncertain")
        {
            var observed = await ObserveReadyAsync(store, identity, profile, ct);
            return observed == store ? current : await resources.PutExactAsync(scope, observed, current.ETag, false, ct);
        }

        StoredResource<StoreResource> admitted;
        try
        {
            admitted = await resources.PutExactAsync(scope, store with
            {
                Status = store.Status with { ProvisioningState = ProvisioningState.Creating },
                Provisioning = intent with { RetryAfter = clock.GetUtcNow().AddMinutes(1), Observation = "in-progress" }
            }, current.ETag, false, ct);
        }
        catch (ResourceConcurrencyException)
        {
            return await ReloadAsync(store, ct);
        }
        var result = await allocation.EnsureAsync(identity, store, profile, ct);
        return result switch
        {
            StoreAllocationObservation.Ready => await FinishAsync(admitted, ProvisioningState.Succeeded, "ready", null, ct),
            StoreAllocationObservation.Conflict => await FinishAsync(admitted, ProvisioningState.Failed, "configuration-conflict", null, ct),
            _ => await FinishAsync(admitted, ProvisioningState.Accepted, "outcome-uncertain", clock.GetUtcNow().AddSeconds(2), ct)
        };
    }

    private static bool HasInspection(StoreProfileSnapshot profile) => profile.Implementation.Operations
        .Any(operation => operation is { Profile: "asc.store/1", Operation: "store.inspect" });

    private async Task<StoreResource> ObserveReadyAsync(StoreResource store, InstallationUid identity, StoreProfileSnapshot profile,
        CancellationToken ct)
    {
        if (!store.Definition.Enabled)
            throw BorrowUnavailable();
        if (!HasInspection(profile)) return store;
        var observation = await allocation.InspectAsync(identity, store, profile, ct);
        var (state, reason) = observation switch
        {
            StoreAllocationObservation.Ready => (ProvisioningState.Succeeded, "ready"),
            StoreAllocationObservation.Missing or StoreAllocationObservation.Deleted => (ProvisioningState.Failed, "previous-allocation-unavailable"),
            StoreAllocationObservation.Conflict => (ProvisioningState.Failed, "configuration-conflict"),
            _ => (ProvisioningState.Accepted, "inspection-uncertain")
        };
        return store with
        {
            Status = store.Status with { ProvisioningState = state },
            Provisioning = store.Provisioning! with { RetryAfter = null, Observation = reason }
        };
    }

    private async Task<StoredResource<StoreResource>> FinishAsync(StoredResource<StoreResource> admitted, ProvisioningState state,
        string observation, DateTimeOffset? retry, CancellationToken ct)
    {
        var store = admitted.Value;
        try
        {
            return await resources.PutExactAsync(store.ScopeRef!.Value, store with
            {
                Status = store.Status with { ProvisioningState = state },
                Provisioning = store.Provisioning! with { RetryAfter = retry, Observation = observation }
            }, admitted.ETag, false, ct);
        }
        catch (ResourceConcurrencyException)
        {
            return await ReloadAsync(store, ct);
        }
    }

    private async Task<StoredResource<StoreResource>> ReloadAsync(StoreResource store, CancellationToken ct)
    {
        var current = await resources.GetExactAsync<StoreResource>(new(store.ScopeRef!.Value, store.Namespace, store.Kind, store.Name), ct);
        return current?.Value.Uid == store.Uid ? current
            : throw new StoreException("store_binding_conflict", "The reserved Store is no longer available.", 409);
    }

    private static StoreException BorrowUnavailable() => new("store_borrow_unavailable", "The exact Store cannot be borrowed.", 403);
}
