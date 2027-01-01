using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Bootstrap;

// Owned by the Instance initialization lease. State survives application version changes and profile replays.
public sealed class RuntimeReferenceBootstrapInitialization(IResourceStore store)
{
    private const string Kind = "RuntimeReferenceCatalogInitialization";
    private static readonly ScopedResourceAddress Address =
        ScopedResourceAddress.Create(ResourceScopeRef.Instance, ResourceNamespace.Default, Kind, "initial");

    private sealed record Initialization : Resource
    {
        public string? Directive { get; init; }
        public bool Sealed { get; init; }
    }

    internal async Task BeginAsync(BuiltinsDefaults? defaults, CancellationToken ct)
    {
        var directive = defaults?.Fingerprint();
        var current = await store.GetExactAsync<Initialization>(Address, ct);
        if (current is null)
        {
            try
            {
                await store.PutExactAsync(Address.ScopeRef, new Initialization
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = Address.Kind,
                    Metadata = new() { Name = Address.Name, Namespace = Address.Namespace },
                    ScopeRef = Address.ScopeRef,
                    Status = new() { ProvisioningState = ProvisioningState.Succeeded },
                    Generation = 1,
                    Directive = directive,
                    Sealed = directive is null
                }, null, true, ct);
                return;
            }
            catch (ResourceConcurrencyException)
            {
                current = await store.GetExactAsync<Initialization>(Address, ct);
                if (current is null) throw;
            }
        }

        // Completed applications may no longer be loaded by the regular startup profile scheduler.
        if (current.Value.Sealed && directive is null) return;
        EnsureDirective(current.Value, defaults);
    }

    internal async Task<bool> IsSealedAsync(BuiltinsDefaults defaults, CancellationToken ct)
    {
        var current = await RequiredAsync(ct);
        EnsureDirective(current.Value, defaults);
        return current.Value.Sealed;
    }

    internal async Task SealAsync(BuiltinsDefaults defaults, CancellationToken ct)
    {
        var current = await RequiredAsync(ct);
        EnsureDirective(current.Value, defaults);
        if (current.Value.Sealed) return;
        try
        {
            await store.PutExactAsync(Address.ScopeRef, current.Value with
            {
                Generation = checked(current.Value.Generation + 1),
                Sealed = true
            }, current.ETag, false, ct);
        }
        catch (ResourceConcurrencyException)
        {
            if (!await IsSealedAsync(defaults, ct)) throw;
        }
    }

    private async Task<StoredResource<Initialization>> RequiredAsync(CancellationToken ct) =>
        await store.GetExactAsync<Initialization>(Address, ct)
            ?? throw new BootstrapReferenceException("bootstrap_reference_initial_only", owner: ResourceScopeRef.Instance);

    private static void EnsureDirective(Initialization current, BuiltinsDefaults? defaults)
    {
        if (!string.Equals(current.Directive, defaults?.Fingerprint(), StringComparison.Ordinal))
            throw new BootstrapReferenceException("bootstrap_reference_initial_only", owner: ResourceScopeRef.Instance);
    }
}
