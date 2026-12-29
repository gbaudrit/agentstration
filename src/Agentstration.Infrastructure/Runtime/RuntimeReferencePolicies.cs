using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Infrastructure.Runtime;

/// <summary>
/// One internal catalog document is the atomic compare-and-swap boundary for a hierarchy.
/// Expose only the requested lineage. Never return another tenant's revision or settings.
/// </summary>
public sealed class RuntimeReferencePolicies(IResourceStore store, IResourceScopeResolver resolver,
    IResourceGovernanceContext governance, IRequestContextScopeFactory scopes, ReferencePolicyEvaluator evaluator)
    : IRuntimeReferencePolicies
{
    private static readonly ScopedResourceAddress Address = new(ResourceScopeRef.Instance,
        ResourceNamespace.Default, "RuntimeReferenceCatalog", "runtime-references");

    private sealed record Catalog : Resource
    {
        public IReadOnlyList<Entry> Entries { get; init; } = [];
    }

    private sealed record Entry(ResourceScopeRef Scope, IReadOnlyList<ResourceScopeRef> Parents, Guid Revision,
        ReferencePolicyLayer Layer);

    public async Task<ReferencePolicySnapshot> ReadAsync(ResourceScopeRef scope, CancellationToken ct)
    {
        using var system = scopes.PushSystem();
        var catalog = await store.GetExactAsync<Catalog>(Address, ct);
        return (await SnapshotAsync(catalog?.Value.Entries ?? [], scope, ct)).Snapshot;
    }

    public ReferencePolicySnapshot Validate(ReferencePolicySnapshot current, ReferencePolicyLayer replacement)
        => evaluator.Validate(current, replacement);

    public async Task<ReferencePolicySnapshot> WriteAsync(ResourceScopeRef scope, string revision,
        ReferencePolicyLayer replacement, CancellationToken ct)
    {
        using var system = scopes.PushSystem();
        using var authority = governance.Push(ResourceGovernance.Core("runtime.references", "1.0.0"));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var stored = await store.GetExactAsync<Catalog>(Address, ct);
            var catalog = stored?.Value ?? new Catalog
            {
                Metadata = new() { Name = Address.Name }, ScopeRef = Address.ScopeRef,
                ApiVersion = ResourceApiVersions.CoreV1, Kind = Address.Kind
            };
            var (snapshot, parents) = await SnapshotAsync(catalog.Entries, scope, ct);
            if (revision != snapshot.Revision) throw new ReferencePolicyException("revision_conflict");
            _ = Validate(snapshot, replacement);
            // Reject a new ancestor definition that would shadow an existing descendant or tombstone.
            var occupied = catalog.Entries.Where(x => x.Parents.Contains(scope)).SelectMany(x => x.Layer.Rules)
                .Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            if (replacement.Rules.Any(r => occupied.Contains(r.Id))) throw new ReferencePolicyException("duplicate_id");
            Entry[] entries = [.. catalog.Entries.Where(e => e.Scope != scope),
                new(scope, parents, Guid.NewGuid(), replacement)];
            try
            {
                var saved = await store.PutExactAsync(Address.ScopeRef, catalog with
                {
                    Generation = checked(catalog.Generation + 1), Entries = entries
                }, stored?.ETag, stored is null, ct);
                return (await SnapshotAsync(saved.Value.Entries, scope, ct)).Snapshot;
            }
            catch (ResourceConcurrencyException)
            {
                // A concurrent sibling edit may be harmless. Re-read all ancestors before retrying.
            }
        }
        throw new ReferencePolicyException("revision_conflict");
    }

    private async Task<(ReferencePolicySnapshot Snapshot, ResourceScopeRef[] Parents)> SnapshotAsync(
        IReadOnlyList<Entry> entries, ResourceScopeRef scope, CancellationToken ct)
    {
        var resolved = await resolver.ResolveAsync(scope, ct) ?? throw new ReferencePolicyException("scope_unavailable");
        var parents = resolved.Ancestors.Reverse().Select(x => x.Ref).ToArray();
        var lineage = entries.Where(x => x.Scope == scope || parents.Contains(x.Scope)).ToDictionary(x => x.Scope);
        ReferencePolicyLayer Layer(ResourceScopeRef key) => lineage.GetValueOrDefault(key)?.Layer ?? new();
        var revision = string.Join('.', parents.Append(scope).Select(key =>
            $"{key.Value}={lineage.GetValueOrDefault(key)?.Revision.ToString("N") ?? "initial"}"));
        return (evaluator.Resolve(scope, revision, Layer(scope),
            parents.Select(p => new ScopedReferencePolicy(p, Layer(p))).ToArray()), parents);
    }
}
