using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Knowledge;

public sealed class KnowledgeInstanceService(IInstallationIdentity installation, IResourceStore resources,
    IResourceScopeOperations scopes, IResourceAccessPolicyService access, ICurrentRequestContext current,
    KnowledgeBindingService bindings, StoreBindingService stores, StoreRetirementService retirement, TimeProvider clock)
{
    public async Task<KnowledgeInstanceResource> GetAsync(ScopedResourceAddress address, CancellationToken ct) =>
        (await resources.GetExactAsync<KnowledgeInstanceResource>(address, ct))?.Value
        ?? throw Error("knowledge_instance_not_found", "The exact Knowledge instance is unavailable.");

    public async Task<KnowledgeInstanceResource> ResolveManualAsync(ScopedResourceAddress address, string? idempotencyKey,
        bool adoptChanges, CancellationToken ct)
    {
        var binding = (await bindings.GetAsync(address, ct)).Value;
        if (current.ActorPrincipalId is not { } user || user == Guid.Empty || idempotencyKey?.Length > 128)
            throw Error("knowledge_origin_unavailable", "Manual instantiation requires an authenticated origin and a bounded request key.");
        if (binding.Definition.Policy.Isolation == InitiatorIsolationMode.PerInitiatorRun && string.IsNullOrWhiteSpace(idempotencyKey))
            throw Error("knowledge_origin_unavailable", "Supply a request key to repeat this manual launch.");
        var occurrence = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.NewGuid() : new Guid(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { user, binding.Uid, idempotencyKey })).AsSpan(0, 16));
        return await ResolveAsync(binding, address.ScopeRef, new(InitiatorKind.User, user), new(InitiatorKind.User, occurrence), [],
            adoptChanges, ct);
    }

    public async Task<KnowledgeInstanceResource> ResolveAsync(KnowledgeBindingResource binding, ResourceScopeRef consumer,
        InitiatorIdentity initiator, InitiatorRun occurrence, IReadOnlyList<LogicalContextIdentity> logicalContexts,
        bool adoptChanges, CancellationToken ct)
    {
        var scope = binding.ScopeRef!.Value;
        var address = new ScopedResourceAddress(scope, binding.Namespace, binding.Kind, binding.Name);
        var exact = (await bindings.GetAsync(address, ct)).Value;
        if (binding.Uid != exact.Uid || binding.Generation != exact.Generation)
            throw Error("knowledge_instance_conflict", "The exact Knowledge binding has changed.");
        if (initiator.Uid == Guid.Empty || occurrence.Uid == Guid.Empty || !Enum.IsDefined(initiator.Kind)
            || initiator.Kind != occurrence.Kind)
            throw Error("knowledge_origin_unavailable", "Verified initiator and occurrence evidence is required.");
        var permission = await access.EvaluateAsync(new(exact.Uid, scope, exact.Namespace, exact.Kind, exact.Generation),
            consumer, ResourceAccessAction.Use, ct);
        if (!permission.Allowed)
            throw Error("knowledge_target_denied", "The exact Knowledge binding is unavailable to this scope.");
        var (version, readiness) = await bindings.ValidateAsync(exact, ct);
        if (!readiness.CanInstantiate)
            throw Error("knowledge_required_unit_unbound", "Every required unit needs a compatible binding before instantiation.");
        var definition = exact.Definition;
        var evidence = new StoreBindingResolutionContext(new(KnowledgeKinds.Knowledge, version.KnowledgeUid), exact.Uid,
            logicalContexts, initiator, occurrence);
        var key = StoreBindingIdentity.Resolve(await installation.ReadAsync(ct), scope, definition.Policy, evidence, exact.Namespace);
        var target = new ScopedResourceAddress(scope, exact.Namespace, KnowledgeKinds.Instance, StoreBindingIdentity.AddressName(key));
        var planned = await PlanAsync(exact, readiness, evidence, ct);
        var existing = await resources.GetExactAsync<KnowledgeInstanceResource>(target, ct);
        if (!adoptChanges && existing is { Value: var readyInstance } && readyInstance.Binding == address
            && readyInstance.BindingGeneration == exact.Generation && readyInstance.ResolutionKey == key
            && readyInstance.Status.ProvisioningState == ProvisioningState.Succeeded && readyInstance.PendingReferenceReleases.Count == 0)
        {
            var checkedInstance = await ResolveStoresAsync(existing, ct);
            if (checkedInstance.Units.Any(unit => !unit.Ready))
                return WithStatus(checkedInstance);
            return checkedInstance;
        }

        return await scopes.WriteAsync(KnowledgeKinds.Instance, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var stored = await ReserveAsync(exact, address, key, target, planned, adoptChanges, token);
            var resolved = await ResolveStoresAsync(stored, token, persist: true);
            return await ReleaseRemovedAsync(resolved, token);
        }, ct);

        async Task<KnowledgeInstanceResource> ResolveStoresAsync(StoredResource<KnowledgeInstanceResource> stored,
            CancellationToken token, bool persist = false)
        {
            var observations = stored.Value.Units.ToDictionary(unit => unit.UnitUid);
            foreach (var unit in planned.Where(unit => unit.Selection is not null && unit.Context is not null))
            {
                var previous = stored.Value.Units.Single(item => item.UnitUid == unit.Status.UnitUid);
                var resolved = await stores.ResolveAsync(unit.Selection!, scope, exact.Namespace, unit.Context!,
                    version.DisplayName, token);
                var targetRef = new BorrowedStoreReference(new(resolved.ScopeRef!.Value, resolved.Namespace, resolved.Kind, resolved.Name), resolved.Uid);
                if (previous.Store is { } retained && retained != targetRef)
                    throw Error("knowledge_instance_conflict", "The Store identity differs from the original unit reservation.");
                if (previous.StoreProfile != resolved.Definition.ProfileVersion)
                    throw Error("knowledge_instance_adoption_required", "Explicit adoption of the current Store profile is required.");
                var expiry = resolved.Provisioning?.Policy is { RetireOnExpiry: true } policy ? policy.RetainUntil : null;
                var ready = resolved.Status.ProvisioningState == ProvisioningState.Succeeded && !(expiry <= clock.GetUtcNow());
                if (ready && persist && resolved.Provisioning?.RequiresEnsure == true)
                    await retirement.RetainReferenceAsync(targetRef, consumer,
                        new(stored.Value.Uid, expiry) { BindingGeneration = stored.Value.BindingGeneration }, token);
                var observation = previous with { Ready = ready, Store = targetRef };
                if (persist)
                    stored = await RecordAsync(stored.Value, observation, token);
                observations[observation.UnitUid] = observation;
            }
            return persist ? stored.Value : stored.Value with { Units = stored.Value.Units.Select(unit => observations[unit.UnitUid]).ToArray() };
        }
    }

    public async Task<StoredResource<KnowledgeInstanceResource>> GetForAdoptionAsync(ScopedResourceAddress bindingAddress,
        string instanceName, CancellationToken ct)
    {
        var (_, instance) = await GetOwnedAsync(bindingAddress, instanceName, ct);
        return await scopes.WriteAsync(instance.Value, bindingAddress.ScopeRef, AuthorizationPermissions.ResourcesWrite,
            _ => Task.FromResult(instance), ct);
    }

    private async Task<(KnowledgeBindingResource Binding, StoredResource<KnowledgeInstanceResource> Instance)> GetOwnedAsync(
        ScopedResourceAddress bindingAddress, string instanceName, CancellationToken ct)
    {
        var binding = (await bindings.GetAsync(bindingAddress, ct)).Value;
        var address = new ScopedResourceAddress(bindingAddress.ScopeRef, bindingAddress.Namespace, KnowledgeKinds.Instance, instanceName);
        var stored = await resources.GetExactAsync<KnowledgeInstanceResource>(address, ct);
        if (stored is null || stored.Value.Binding != bindingAddress || stored.Value.ResolutionKey.BindingUid != binding.Uid)
            throw Error("knowledge_instance_not_found", "The binding does not own this instance.");
        return (binding, stored);
    }

    public async Task<StoredResource<KnowledgeInstanceResource>> AdoptAsync(ScopedResourceAddress bindingAddress, string instanceName,
        string? etag, CancellationToken ct)
    {
        var (binding, stored) = await GetOwnedAsync(bindingAddress, instanceName, ct);
        if (etag is null || stored.ETag != etag)
            throw new ResourceConcurrencyException("Refresh the Knowledge instance before adoption.");

        return await scopes.WriteAsync(stored.Value, bindingAddress.ScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var instance = stored.Value;
            var (version, readiness) = await bindings.ValidateAsync(binding, token);
            if (!readiness.CanInstantiate || version.KnowledgeUid != instance.ResolutionKey.FunctionalOwner.Uid
                || binding.Definition.Policy != instance.Configuration.Policy || instance.Configuration.Units.Count != binding.Definition.Units.Count
                || readiness.Units.Count != instance.Units.Count
                || readiness.Units.Any(unit => !instance.Units.Any(existing => existing.UnitUid == unit.UnitUid && existing.TargetKind == unit.Readiness)))
                throw ChangedTarget();
            var retained = await RetainedUnitsAsync(instance, binding, token);
            if (instance.BindingGeneration == binding.Generation && instance.Units.All(unit => retained[unit.UnitUid] == unit))
                return stored;
            return await resources.PutExactAsync(bindingAddress.ScopeRef, instance with
            {
                Configuration = binding.Definition,
                Units = instance.Units.Select(unit => retained[unit.UnitUid]).ToArray(),
                BindingGeneration = binding.Generation,
                Generation = checked(instance.Generation + 1)
            }, etag, false, token);
        }, ct);
    }

    private async Task<Dictionary<Guid, KnowledgeInstanceUnit>> RetainedUnitsAsync(KnowledgeInstanceResource instance,
        KnowledgeBindingResource binding, CancellationToken ct)
    {
        var prior = instance.Configuration.Units.ToDictionary(unit => unit.UnitUid);
        var retained = instance.Units.ToDictionary(unit => unit.UnitUid);
        var scope = binding.ScopeRef!.Value;
        foreach (var unit in binding.Definition.Units)
        {
            if (!prior.TryGetValue(unit.UnitUid, out var previous)) continue;
            if (previous.ExistingStore != unit.ExistingStore || previous.DataSource != unit.DataSource || previous.StorePolicy != unit.StorePolicy)
                throw ChangedTarget();
            if (unit.ExistingStore is { } borrowed)
            {
                if (!retained.TryGetValue(unit.UnitUid, out var current) || current.Store != borrowed)
                    throw ChangedTarget();
                var existing = (await resources.GetExactAsync<StoreResource>(borrowed.Address, ct))?.Value;
                if (existing is null || existing.Uid != borrowed.Uid || existing.Definition.ProfileVersion is not { } adopted
                    || !existing.Definition.Enabled || existing.Status.ProvisioningState != ProvisioningState.Succeeded)
                    throw ChangedTarget();
                // ValidateAsync has checked the required operations and current use rights on this exact Store.
                retained[unit.UnitUid] = current with { StoreProfile = adopted };
                continue;
            }
            if (previous.StoreProfile == unit.StoreProfile) continue;

            // Store adoption verifies compatibility. Follow it only on the already reserved
            // target, even when an administrator is adopting on behalf of a Trigger.
            if (unit.StoreProfile is null || previous.StoreProfile is null
                || !retained.TryGetValue(unit.UnitUid, out var observed) || observed.Store is not { } target
                || target.Address.ScopeRef != scope || target.Address.Namespace != binding.Namespace || target.Address.Kind != StoreResourceKinds.Store)
                throw ChangedTarget();
            var store = (await resources.GetExactAsync<StoreResource>(target.Address, ct))?.Value;
            if (store is null || store.Uid != target.Uid || store.Definition.ProfileVersion != unit.StoreProfile
                || !store.Definition.Enabled || store.Status.ProvisioningState != ProvisioningState.Succeeded
                || store.Provisioning?.ResolutionKey is not { } key || store.Provisioning.Policy != unit.StorePolicy
                || key.Installation != instance.ResolutionKey.Installation || key.OwningScope != scope
                || key.FunctionalOwner != new InstanceOwner(KnowledgeKinds.Binding, binding.Uid)
                || key.BindingUid != unit.UnitUid || StoreBindingIdentity.AddressName(key) != target.Address.Name)
                throw ChangedTarget();
            var permission = await access.EvaluateAsync(new(store.Uid, scope, store.Namespace, store.Kind, store.Generation),
                scope, ResourceAccessAction.Use, ct);
            if (!permission.Allowed)
                throw Error("knowledge_target_denied", "The exact unit target is unavailable to this scope.");
            retained[unit.UnitUid] = observed with { StoreProfile = unit.StoreProfile };
        }
        return retained;
    }

    private static KnowledgeProjectionException ChangedTarget() =>
        Error("knowledge_instance_conflict", "This adoption would change an established target or partition.");

    private async Task<UnitPlan[]> PlanAsync(KnowledgeBindingResource binding, KnowledgeBindingStatus status,
        StoreBindingResolutionContext evidence, CancellationToken ct)
    {
        var targets = binding.Definition.Units.ToDictionary(unit => unit.UnitUid);
        var result = new List<UnitPlan>(status.Units.Count);
        foreach (var entry in status.Units)
        {
            var unit = targets.GetValueOrDefault(entry.UnitUid);
            var observation = new KnowledgeInstanceUnit(entry.UnitUid, entry.Readiness,
                entry.Readiness is KnowledgeUnitReadiness.Direct or KnowledgeUnitReadiness.Unbound, unit?.DataSource);
            if (unit?.StorePolicy is not { } policy)
            {
                result.Add(new(entry, observation, null, null));
                continue;
            }
            var selection = new StoreBindingSelection(unit.ExistingStore, unit.StoreProfile, policy);
            var context = evidence with { Owner = new(KnowledgeKinds.Binding, binding.Uid), BindingUid = entry.UnitUid };
            var preview = await stores.PreviewAsync(selection, binding.ScopeRef!.Value, binding.Namespace, context, ct);
            observation = observation with { Store = unit.ExistingStore, StoreProfile = preview.Profile };
            result.Add(new(entry, observation, selection, context));
        }
        return [.. result];
    }

    private async Task<StoredResource<KnowledgeInstanceResource>> ReserveAsync(KnowledgeBindingResource binding, ScopedResourceAddress bindingAddress,
        InstanceResolutionKey key, ScopedResourceAddress target, IReadOnlyList<UnitPlan> planned, bool adopt, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var current = await resources.GetExactAsync<KnowledgeInstanceResource>(target, ct);
            try
            {
                if (current is null)
                {
                    var value = new KnowledgeInstanceResource
                    {
                        ApiVersion = ResourceApiVersions.CoreV1,
                        Kind = KnowledgeKinds.Instance,
                        ScopeRef = target.ScopeRef,
                        Metadata = new() { Name = target.Name, Namespace = target.Namespace },
                        Generation = 1,
                        Binding = bindingAddress,
                        BindingGeneration = binding.Generation,
                        ResolutionKey = key,
                        Configuration = binding.Definition,
                        Units = planned.Select(unit => unit.Observation).ToArray()
                    };
                    return await resources.PutExactAsync(target.ScopeRef, WithStatus(value), null, true, ct);
                }
                var instance = current.Value;
                if (instance.ResolutionKey != key || instance.Binding != bindingAddress)
                    throw Error("knowledge_instance_conflict", "The identity is already reserved by another binding.");
                if (instance.BindingGeneration == binding.Generation && (!adopt || planned.All(unit =>
                    unit.Selection?.Existing is null || instance.Units.Any(previous => previous.UnitUid == unit.Status.UnitUid
                        && previous.StoreProfile == unit.Observation.StoreProfile))))
                    return current;
                if (!adopt || instance.BindingGeneration > binding.Generation || instance.Configuration.Policy != binding.Definition.Policy)
                    throw Error("knowledge_instance_adoption_required", "Explicit adoption of a compatible Knowledge binding is required.");

                var retained = await RetainedUnitsAsync(instance, binding, ct);
                var units = planned.Select(unit => retained.TryGetValue(unit.Status.UnitUid, out var previous)
                    && previous.TargetKind == unit.Status.Readiness ? previous : unit.Observation).ToArray();
                // Commit the release intent with the new generation, before a provider can time out.
                var removed = instance.PendingReferenceReleases.Concat(instance.Units.Select(unit => unit.Store).OfType<BorrowedStoreReference>())
                    .Except(units.Select(unit => unit.Store).OfType<BorrowedStoreReference>()).ToArray();
                var next = instance with
                {
                    BindingGeneration = binding.Generation,
                    Generation = checked(instance.Generation + 1),
                    Configuration = binding.Definition,
                    Units = units,
                    PendingReferenceReleases = removed
                };
                return await resources.PutExactAsync(target.ScopeRef, WithStatus(next), current.ETag, false, ct);
            }
            catch (ResourceConcurrencyException) when (attempt < 5) { }
        }
    }

    private async Task<KnowledgeInstanceResource> ReleaseRemovedAsync(KnowledgeInstanceResource resolved, CancellationToken ct)
    {
        if (resolved.Status.ProvisioningState != ProvisioningState.Succeeded || resolved.PendingReferenceReleases.Count == 0)
            return resolved;
        var address = new ScopedResourceAddress(resolved.ScopeRef!.Value, resolved.Namespace, resolved.Kind, resolved.Name);
        foreach (var removed in resolved.PendingReferenceReleases)
            await retirement.ReleaseReferenceAsync(removed, resolved.Uid, resolved.BindingGeneration, ct);
        for (var attempt = 0; ; attempt++)
        {
            var current = await resources.GetExactAsync<KnowledgeInstanceResource>(address, ct);
            if (current?.Value is not { } value || value.Uid != resolved.Uid || value.Generation != resolved.Generation)
                throw ChangedTarget();
            if (value.PendingReferenceReleases.Count == 0) return value;
            try
            {
                return (await resources.PutExactAsync(address.ScopeRef, value with { PendingReferenceReleases = [] },
                    current.ETag, false, ct)).Value;
            }
            catch (ResourceConcurrencyException) when (attempt < 5) { }
        }
    }

    private async Task<StoredResource<KnowledgeInstanceResource>> RecordAsync(KnowledgeInstanceResource admitted, KnowledgeInstanceUnit unit,
        CancellationToken ct)
    {
        var address = new ScopedResourceAddress(admitted.ScopeRef!.Value, admitted.Namespace, admitted.Kind, admitted.Name);
        for (var attempt = 0; ; attempt++)
        {
            var current = await resources.GetExactAsync<KnowledgeInstanceResource>(address, ct);
            if (current?.Value is not { } value || value.Uid != admitted.Uid || value.Generation != admitted.Generation)
                throw Error("knowledge_instance_conflict", "The Knowledge binding changed during reconciliation.");
            var previous = value.Units.Single(item => item.UnitUid == unit.UnitUid);
            if (previous == unit)
                return current;
            if (previous.Store is { } existing && existing != unit.Store)
                throw Error("knowledge_instance_conflict", "The Store identity changed during reconciliation.");
            try
            {
                return await resources.PutExactAsync(address.ScopeRef, WithStatus(value with
                {
                    Units = value.Units.Select(item => item.UnitUid == unit.UnitUid ? unit : item).ToArray()
                }), current.ETag, false, ct);
            }
            catch (ResourceConcurrencyException) when (attempt < 5) { }
        }
    }

    private static KnowledgeInstanceResource WithStatus(KnowledgeInstanceResource instance) => instance with
    {
        Status = instance.Status with
        { ProvisioningState = instance.Units.All(unit => unit.Ready) ? ProvisioningState.Succeeded : ProvisioningState.Accepted }
    };

    public static KnowledgeInstanceView View(KnowledgeInstanceResource resource) =>
        new(resource.Uid, new(resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Name),
            resource.Configuration.Version, resource.Status.ProvisioningState, resource.Units);

    private static KnowledgeProjectionException Error(string code, string message) => new(code, message);

    private sealed record UnitPlan(KnowledgeBindingUnitStatus Status, KnowledgeInstanceUnit Observation, StoreBindingSelection? Selection,
        StoreBindingResolutionContext? Context);
}
