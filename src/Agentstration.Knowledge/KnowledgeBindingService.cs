using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Knowledge;

public sealed class KnowledgeBindingService(IResourceStore resources, IResourceScopeOperations scopes,
    IResourceAccessPolicyService access, KnowledgeDefinitionService definitions, StoreProfileManagementService profiles,
    IResourceLifecycleStore? lifecycle = null)
{
    public Task<IReadOnlyList<StoredResource<KnowledgeBindingResource>>> ListAsync(int skip, int take, CancellationToken ct)
    {
        var target = scopes.DefaultScopeRef(KnowledgeKinds.Binding);
        return lifecycle.ListPageAsync<KnowledgeBindingResource>((offset, limit, token) =>
            resources.ListVisibleAsync<KnowledgeBindingResource>(target, KnowledgeKinds.Binding, offset, limit, token), skip, take, ct);
    }

    public async Task<StoredResource<KnowledgeBindingResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct) =>
        await resources.GetExactAsync<KnowledgeBindingResource>(address, ct)
        ?? throw Error("knowledge_binding_unavailable", "The exact Knowledge binding is unavailable.");

    public Task<StoredResource<KnowledgeBindingResource>> CreateAsync(CreateKnowledgeBindingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = request.ScopeRef ?? scopes.DefaultScopeRef(KnowledgeKinds.Binding);
        var binding = new KnowledgeBindingResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Binding,
            ScopeRef = scope,
            Metadata = new() { Name = request.Name, Namespace = request.Namespace ?? ResourceNamespace.Default },
            Definition = request.Definition,
            Generation = 1
        };
        ResourceScopePolicy.EnsureAllowed(binding, scope);
        return scopes.WriteAsync(binding, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            await ValidateAsync(binding, token);
            return await resources.PutExactAsync(scope, binding, null, true, token);
        }, ct);
    }

    public async Task<StoredResource<KnowledgeBindingResource>> UpdateAsync(ScopedResourceAddress address,
        KnowledgeBindingDefinition definition, string? etag, CancellationToken ct)
    {
        var current = await GetAsync(address, ct);
        if (etag is null || current.ETag != etag)
            throw new ResourceConcurrencyException("Refresh the Knowledge binding before editing it.");
        return await scopes.WriteAsync(current.Value, address.ScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            if (System.Text.Json.JsonElement.DeepEquals(System.Text.Json.JsonSerializer.SerializeToElement(current.Value.Definition),
                System.Text.Json.JsonSerializer.SerializeToElement(definition)))
                return current;
            var before = await definitions.ResolveAsync(current.Value.Definition.Version, address.ScopeRef, token);
            var changed = current.Value with { Definition = definition, Generation = checked(current.Value.Generation + 1), ActiveToolOffer = null };
            var (after, _) = await ValidateAsync(changed, token);
            if (before.KnowledgeUid != after.KnowledgeUid)
                throw Error("knowledge_binding_identity_changed", "Create a separate binding for a different Knowledge definition.");
            return await resources.PutExactAsync(address.ScopeRef, changed, etag, false, token);
        }, ct);
    }

    public async Task<(KnowledgeVersionResource Version, KnowledgeBindingStatus Status)> ValidateAsync(KnowledgeBindingResource binding, CancellationToken ct)
    {
        var scope = binding.ScopeRef!.Value;
        var definition = binding.Definition;
        if (definition is null || definition.Version is null || !ValidPolicy(definition.Policy)
            || definition.Policy.MinimumRemoval != StoreDeletionGuarantee.None || definition.Policy.RetireOnExpiry
            || definition.Units is not { Count: <= 64 } || definition.Units.Any(unit => unit is null || unit.UnitUid == Guid.Empty)
            || definition.Units.Select(unit => unit.UnitUid).Distinct().Count() != definition.Units.Count)
            throw Error("knowledge_binding_invalid", "Choose a shared Knowledge binding with explicit, distinct unit selections.");
        var version = await definitions.ResolveAsync(definition.Version, scope, ct);
        var selected = definition.Units.ToDictionary(unit => unit.UnitUid);
        if (selected.Keys.Except(version.Units.Select(unit => unit.Uid)).Any())
            throw Error("knowledge_unit_unknown", "A binding refers to a unit outside the adopted Knowledge version.");

        var statuses = new List<KnowledgeBindingUnitStatus>(version.Units.Count);
        foreach (var unit in version.Units)
        {
            var readiness = selected.TryGetValue(unit.Uid, out var selection)
                ? await ValidateUnitAsync(version, unit, selection, binding, ct) : KnowledgeUnitReadiness.Unbound;
            statuses.Add(new(unit.Uid, unit.Definition.Key, unit.Definition.Required, readiness));
        }
        return (version, new(statuses.All(unit => !unit.Required || unit.Readiness != KnowledgeUnitReadiness.Unbound), statuses));
    }

    private async Task<KnowledgeUnitReadiness> ValidateUnitAsync(KnowledgeVersionResource version, KnowledgeUnit unit,
        KnowledgeUnitBinding selection,
        KnowledgeBindingResource binding, CancellationToken ct)
    {
        var scope = binding.ScopeRef!.Value;
        var requirements = unit.Definition.Requirements;
        var count = (selection.DataSource is null ? 0 : 1) + (selection.ExistingStore is null ? 0 : 1)
            + (selection.StoreProfile is null ? 0 : 1);
        var discovery = new StoreOperationRequirement(KnowledgeToolNames.ListSnapshots);
        var chosen = selection.Operations?.Contains(discovery) == true;
        if (count != 1 || selection.PublishedQueryTool is not null && selection.DataSource is null
            || chosen != (selection.PublishedDiscoveryTool is not null)
            || chosen && (selection.DataSource is not { } target ||
                !KnowledgeToolNames.OffersDiscovery(version, unit.Definition.Key, target.Uid) ||
                selection.PublishedDiscoveryTool is not { ScopeRef: { } owner, Namespace: { } ns } tool ||
                owner != target.Address.ScopeRef || ns != target.Address.Namespace || string.IsNullOrWhiteSpace(tool.Name) ||
                selection.PublishedQueryTool == tool)
            || selection.Operations is not { Count: <= 32 }
            || selection.Operations.Distinct().Count() != selection.Operations.Count
            || !selection.Operations.All(operation => operation == discovery || requirements.Operations.Contains(operation)))
            throw Error("knowledge_unit_selection_invalid", "Choose one target and only operations from the unit contract.");
        if (selection.DataSource is { } source)
        {
            var resolved = source.Address.Kind == DataSourceResourceKinds.DataSource
                ? (await resources.GetExactAsync<DataSourceResource>(source.Address, ct))?.Value : null;
            if (!SupportsDirectSelection(requirements, selection.Operations, selection.StorePolicy)
                || resolved is null || resolved.Uid != source.Uid || resolved.Generation != source.Generation || !resolved.Definition.Enabled)
                throw Error("knowledge_source_incompatible", "The exact Data Source does not satisfy this unit.");
            await RequireUseAsync(resolved, scope, ct);
            return KnowledgeUnitReadiness.Direct;
        }

        var policy = selection.StorePolicy;
        if (!ValidPolicy(policy) || requirements.RequiredIsolation is { } isolation && policy!.Isolation != isolation
            || policy!.MinimumRemoval < requirements.MinimumRemoval)
            throw Error("knowledge_store_policy_incompatible", "The selected Store policy does not satisfy this unit.");
        var parent = binding.Definition.Policy;
        if (policy.Isolation > parent.Isolation
            || policy.ContextScope is { } unitContext && parent.ContextScope != unitContext)
            throw Error("knowledge_store_policy_incompatible", "An instance cannot retain a Store target that varies within its own partition.");
        var consumer = new StorageResolutionContext(scope, binding.Address);
        if (selection.ExistingStore is { } existing)
        {
            var store = existing.Address.Kind == StoreResourceKinds.Store
                ? (await resources.GetExactAsync<StoreResource>(existing.Address, ct))?.Value : null;
            if (store is null
                || store.Uid != existing.Uid || !store.Definition.Enabled || store.Status.ProvisioningState != ProvisioningState.Succeeded
                || store.Definition.ProfileVersion is not { } exact || !CanBorrow(policy, store.Provisioning?.Policy))
                throw Error("knowledge_borrow_incompatible", "The exact Store does not satisfy the unit ownership, isolation or lifetime.");
            await RequireUseAsync(store, scope, ct);
            var adopted = await profiles.ResolveAsync(exact, consumer, ct);
            RequireOperations(adopted.Snapshot, selection);
            return KnowledgeUnitReadiness.Borrowed;
        }

        var publication = await profiles.ResolveAsync(selection.StoreProfile!, consumer, ct);
        RequireOperations(publication.Snapshot, selection);
        if (publication.Snapshot.Implementation.DeletionGuarantee < policy.MinimumRemoval
            || !publication.Snapshot.Implementation.Operations.Any(operation => operation is { Profile: "asc.store/1", Operation: "store.ensure" }))
            throw Error("knowledge_store_lifecycle_unavailable", "The selected profile cannot ensure or remove a Store with the requested guarantees.");
        return KnowledgeUnitReadiness.NeedsProvisioning;
    }

    public static bool SupportsDirectSelection(KnowledgeUnitRequirements requirements,
        IReadOnlyList<StoreOperationRequirement> operations, StoreBindingPolicy? storePolicy) =>
        storePolicy is null && requirements.RequiredIsolation is null or InitiatorIsolationMode.None
        && requirements.MinimumRemoval == StoreDeletionGuarantee.None
        && operations.All(operation => operation is { Profile: null, Operation: "acquire" or "query" or KnowledgeToolNames.ListSnapshots });

    public static bool CanBorrow(StoreBindingPolicy policy, StoreBindingPolicy? adoptedPolicy) =>
        policy.MinimumRemoval == StoreDeletionGuarantee.None && !policy.RetireOnExpiry
        && adoptedPolicy?.Visibility != StoreVisibility.Private
        && (adoptedPolicy?.Isolation ?? InitiatorIsolationMode.None) == policy.Isolation
        && (adoptedPolicy?.Lifetime ?? StoreLifetime.Durable) == policy.Lifetime
        && adoptedPolicy?.ContextScope == policy.ContextScope;

    private async Task RequireUseAsync(Resource resource, ResourceScopeRef consumer, CancellationToken ct)
    {
        var decision = await access.EvaluateAsync(new(resource.Uid, resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Generation),
            consumer, ResourceAccessAction.Use, ct);
        if (!decision.Allowed) throw Error("knowledge_target_denied", "The exact unit target is unavailable to this scope.");
    }

    private static void RequireOperations(StoreProfileSnapshot profile, KnowledgeUnitBinding binding)
    {
        if (!binding.Operations.All(profile.Implementation.Operations.Contains))
            throw Error("knowledge_store_operations_unavailable", "The adopted Store profile does not cover the selected operations.");
    }

    private static bool ValidPolicy(StoreBindingPolicy? policy) => policy is { Visibility: StoreVisibility.Shared } && Enum.IsDefined(policy.Lifetime)
        && Enum.IsDefined(policy.Isolation) && Enum.IsDefined(policy.MinimumRemoval)
        && (policy.Lifetime == StoreLifetime.Contextual) == (policy.ContextScope is not null)
        && (policy.ContextScope is null || Enum.IsDefined(policy.ContextScope.Value))
        && (!policy.RetireOnExpiry || policy.RetainUntil is not null && policy.MinimumRemoval != StoreDeletionGuarantee.None);

    private static KnowledgeProjectionException Error(string code, string message) => new(code, message);
}
