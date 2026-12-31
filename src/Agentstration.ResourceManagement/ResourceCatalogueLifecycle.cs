using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using CatalogueOperation = Agentstration.ResourceManagement.Contracts.ResourceLifecycleOperation;

namespace Agentstration.ResourceManagement;

public interface IResourceLifecycleStore
{
    Task<ResourceLifecycleSnapshot?> GetAsync(ResourceLifecycleTarget target, CancellationToken ct);
    Task<ResourceLifecycleSnapshot> PutAsync(ResourceLifecycleState state, string? ifMatch, CancellationToken ct);
    Task<IReadOnlySet<Guid>> FindUnlistedAsync(IReadOnlyCollection<Guid> candidates, CancellationToken ct);
    Task<IReadOnlySet<ResourceLifecycleTarget>> FindUnlistedTargetsAsync(IReadOnlyCollection<ResourceLifecycleTarget> candidates, CancellationToken ct);
    Task<IReadOnlyList<ResourceLifecycleSnapshot>> ListAsync(ResourceScopeRef scopeRef, int skip, int take, CancellationToken ct);
}

public sealed class ResourceLifecycleException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class ResourceLifecycleService(IResourceIdentityCatalog identities, IResourceLifecycleStore lifecycle,
    IResourceScopeOperations scopes, IResourceAccessPolicyService access,
    IResourceGovernanceContext governance, ISecurityAuditWriter audit)
{
    private const string WritePermission = "resources/write";

    public async Task<ResourceLifecycleSnapshot> GetAsync(Guid uid, string? version, CancellationToken ct)
    {
        var identity = await ReadVisibleAsync(uid, version, ct) ?? throw NotFound();
        var target = ToTarget(identity);
        var current = await lifecycle.GetAsync(target, ct) ?? new(new(target), null);
        return await PresentAsync(current, identity, ct);
    }

    public async Task<ResourceLifecyclePage> ListAsync(ResourceScopeRef owner, int offset, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        if (!await scopes.CanWriteAsync(owner, WritePermission, ct))
            throw new ResourceScopeAccessDeniedException(owner);
        var records = await lifecycle.ListAsync(owner, offset, limit + 1, ct);
        var visible = new List<ResourceLifecycleSnapshot>();
        foreach (var record in records.Take(limit))
        {
            var target = record.State.Target;
            var identity = await ReadVisibleAsync(target.Uid, target.Version, ct);
            if (identity is not null && ToTarget(identity) == target)
                visible.Add(await PresentAsync(record, identity, ct, canWriteOwner: true));
        }
        return new(visible, records.Count > limit ? checked(offset + limit) : null);
    }

    public async Task<ResourceLifecycleSnapshot> ChangeAsync(ResourceLifecycleChange change, string? ifMatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(change.Target);
        if (!Enum.IsDefined(change.Operation) || (change.Operation == CatalogueOperation.SetReplacement) != (change.Replacement is not null))
            throw new ResourceLifecycleException("resource_lifecycle_operation_invalid", "Choose a lifecycle operation and the required replacement input.");
        var target = change.Target;
        var initial = await ReadVisibleAsync(target.Uid, target.Version, ct);
        if (initial is null || ToTarget(initial) != target) throw NotFound();

        return await scopes.WriteAsync(target.Address.Kind, target.Address.ScopeRef, WritePermission, async token =>
        {
            var identity = await ReadVisibleAsync(target.Uid, target.Version, token);
            if (identity is null || ToTarget(identity) != target) throw NotFound();
            if (!HasManagementAuthority(identity))
                throw new ResourceLifecycleException("resource_lifecycle_managed", "The lifecycle of a managed resource may only be changed by its owner.");
            if (change.Operation == CatalogueOperation.Undeprecate && identity.PublisherDeprecated)
                throw new ResourceLifecycleException("resource_lifecycle_publisher_deprecated", "The published descriptor declares this version deprecated.");
            var existing = await lifecycle.GetAsync(target, token);
            if (existing?.ETag != ifMatch) throw new ResourceConcurrencyException("The lifecycle metadata has changed.");
            var state = existing?.State ?? new(target);
            var next = change.Operation switch
            {
                CatalogueOperation.List => state with { IsListed = true },
                CatalogueOperation.Unlist => state with { IsListed = false },
                CatalogueOperation.Deprecate => state with { IsDeprecated = true },
                CatalogueOperation.Undeprecate => state with { IsDeprecated = false, Replacement = null },
                CatalogueOperation.SetReplacement => await WithReplacementAsync(state, change.Replacement!, identity.PublisherDeprecated, token),
                CatalogueOperation.ClearReplacement => state with { Replacement = null },
                _ => throw new InvalidOperationException("Unknown lifecycle operation.")
            };
            if (next == state) return await PresentAsync(existing ?? new(state, null), identity, token);
            var updated = await lifecycle.PutAsync(next, ifMatch, token);
            await audit.WriteAsync(new(SecurityAuditActions.ResourceLifecycleChanged,
                TenantId: target.Address.ScopeRef.Kind == ResourceScopeKind.Tenant ? target.Address.ScopeRef.TargetId : null,
                WorkspaceId: target.Address.ScopeRef.Kind == ResourceScopeKind.Workspace ? target.Address.ScopeRef.TargetId : null,
                ReasonCode: change.Operation.ToString()), token);
            return await PresentAsync(updated, identity, token);
        }, ct);
    }

    private async Task<ResourceLifecycleState> WithReplacementAsync(ResourceLifecycleState state, ResourceLifecycleTarget replacement,
        bool publisherDeprecated, CancellationToken ct)
    {
        if ((!state.IsDeprecated && !publisherDeprecated) || replacement == state.Target || replacement.Address.Kind != state.Target.Address.Kind)
            throw InvalidReplacement();
        var identity = await ReadVisibleAsync(replacement.Uid, replacement.Version, ct);
        if (identity is null || ToTarget(identity) != replacement
            || !(await access.EvaluateReadOnlyAsync(AccessIdentity(identity), state.Target.Address.ScopeRef, ResourceAccessAction.Use, ct)).Allowed)
            throw InvalidReplacement();
        return state with { Replacement = replacement };
    }

    private async Task<ResourceLifecycleIdentity?> ReadVisibleAsync(Guid uid, string? version, CancellationToken ct)
    {
        if (uid == Guid.Empty || version is { Length: 0 or > 128 }) return null;
        var identity = await identities.GetLifecycleIdentityAsync(uid, version, ct);
        if (identity is null || scopes.IsSystemContext || scopes.CurrentScopeRef == identity.Identity.ScopeRef) return identity;
        return scopes.CurrentScopeRef is { } consumer
            && (await access.EvaluateReadOnlyAsync(AccessIdentity(identity), consumer, ResourceAccessAction.Discover, ct)).Allowed
            ? identity : null;
    }

    private async Task<ResourceLifecycleSnapshot> PresentAsync(ResourceLifecycleSnapshot current, ResourceLifecycleIdentity identity, CancellationToken ct,
        bool canWriteOwner = false)
    {
        var state = identity.PublisherDeprecated ? current.State with { IsDeprecated = true } : current.State;
        if (state.Replacement is { } replacement)
        {
            var visible = await ReadVisibleAsync(replacement.Uid, replacement.Version, ct);
            if (visible is null || ToTarget(visible) != replacement) state = state with { Replacement = null };
        }
        return current with
        {
            State = state,
            PublisherDeprecated = identity.PublisherDeprecated,
            CanManage = HasManagementAuthority(identity) && (canWriteOwner || await scopes.CanWriteAsync(identity.Identity.ScopeRef, WritePermission, ct))
        };
    }

    private bool HasManagementAuthority(ResourceLifecycleIdentity identity)
    {
        if (identity.Governance.ManagedBy is not { } expected) return true;
        var authority = governance.CurrentFor(ToTarget(identity).Address)?.ManagedBy;
        return authority is { } current && current.Kind == expected.Kind && current.Reference == expected.Reference;
    }

    private static ResourceLifecycleTarget ToTarget(ResourceLifecycleIdentity identity) =>
        new(identity.Identity.Uid, new(identity.Identity.ScopeRef, identity.Identity.Namespace, identity.Identity.Kind, identity.Identity.Name), identity.Version);

    private static ResourceAccessIdentity AccessIdentity(ResourceLifecycleIdentity identity) =>
        identity.Identity.AccessPolicySource ?? new(identity.Identity.Uid, identity.Identity.ScopeRef, identity.Identity.Namespace, identity.Identity.Kind);

    private static ResourceLifecycleException NotFound() => new("resource_lifecycle_target_not_found", "The exact target is unavailable.");

    private static ResourceLifecycleException InvalidReplacement() => new("resource_lifecycle_replacement_invalid",
        "A deprecated resource requires a distinct exact replacement of the same kind that its own scope may use.");
}
