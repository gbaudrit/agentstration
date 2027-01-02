using System.Text;
using System.Text.Json;
using Agentstration.Aep.Client;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Web.Hosting;

internal sealed record BootstrapResolvedDependency(BootstrapResourceDocument Document, BootstrapCompositionRootEvidence Evidence);

internal sealed class BootstrapPinnedDependencyCatalog(
    ResourceScopeRef target,
    IReadOnlyList<BootstrapCatalogUnitPin> candidates,
    IReadOnlyDictionary<BootstrapCatalogUnitPin, IReadOnlyList<ResourceManifestBindingSelection>> selections,
    IReadOnlySet<ScopedResourceAddress> roots,
    Func<BootstrapCatalogUnitPin, ResourceScopeRef, CancellationToken, Task<BootstrapLoadedUnit>> loadUnit,
    ResourceManifestBindingPreparer bindings,
    Action<int> chargeBytes,
    Func<ScopedResourceAddress, string?, CancellationToken, Task<BootstrapCatalogUnitPin?>>? findPolicyUnit = null)
    : IResourceGraphDependencyCatalog, IResourceManifestBindingDeclarationResolver
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ILookup<ScopedResourceAddress, BootstrapCatalogUnitPin> pins = candidates.Distinct().ToLookup(pin =>
        new ScopedResourceAddress(target, pin.Reference.Manifest.Namespace, pin.Reference.Manifest.Kind, pin.Reference.Manifest.Name));
    private readonly Dictionary<BootstrapCatalogUnitPin, BootstrapLoadedUnit?> reads = [];
    private readonly Dictionary<ScopedResourceAddress, BootstrapResolvedDependency> resolved = [];

    public IReadOnlyDictionary<ScopedResourceAddress, BootstrapResolvedDependency> Resolved => resolved;

    public async Task<ResourceGraphCatalogResolution> ResolveAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken)
    {
        var reference = lookup.Reference.Resource;
        if (reference.ScopeRef is { } exact && exact != target || lookup.Consumer.ScopeRef != target || !lookup.VisibleScopes.Contains(target))
            return new(ResourceGraphCatalogState.Unavailable);
        var address = new ScopedResourceAddress(target, reference.Namespace ?? lookup.Consumer.Namespace, lookup.TargetKind, reference.Name);
        var authorized = await ReadAuthorizedAsync(address, cancellationToken, lookup.Reference.Version);
        if (authorized.Count != 1)
            return new(authorized.Count == 0 ? ResourceGraphCatalogState.Unavailable : ResourceGraphCatalogState.Ambiguous);
        if (!resolved.TryGetValue(address, out var prepared))
        {
            var (pin, unit) = authorized[0];
            try
            {
                var result = await bindings.PrepareForGraphAsync(unit.Manifest, target, null, selections.GetValueOrDefault(pin), this, cancellationToken);
                var evidence = new BootstrapCompositionRootEvidence(address, pin.ContentDigest, pin, unit.Source,
                    unit.Source is null && pin.Aep is null && pin.ProvisionalAep is null ? null : unit.Manifest.Entry.Path,
                    unit.Manifest.Entry.ManagementIntent, result.EvidenceDigest);
                chargeBytes(Encoding.UTF8.GetByteCount(result.Document.Definition.GetRawText()));
                prepared = new(result.Document, evidence);
                resolved.Add(address, prepared);
            }
            catch (ResourceValidationException)
            {
                return new(ResourceGraphCatalogState.Incompatible);
            }
        }
        var fingerprint = ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(prepared.Evidence, Json));
        return new(ResourceGraphCatalogState.Declared, new(address, prepared.Document.Definition, fingerprint));
    }

    public async Task<bool> IsDeclaredAsync(ScopedResourceAddress consumer, ResourceManifestBindingReference reference,
        CancellationToken cancellationToken)
    {
        if (reference.ScopeRef != target || consumer.ScopeRef != target || reference.Version is not null) return false;
        return roots.Contains(reference.Address) || (await ReadAuthorizedAsync(reference.Address, cancellationToken)).Count == 1;
    }

    private async Task<IReadOnlyList<(BootstrapCatalogUnitPin Pin, BootstrapLoadedUnit Unit)>> ReadAuthorizedAsync(
        ScopedResourceAddress address, CancellationToken cancellationToken, string? version = null)
    {
        var result = new List<(BootstrapCatalogUnitPin Pin, BootstrapLoadedUnit Unit)>();
        IEnumerable<BootstrapCatalogUnitPin> eligible = pins[address];
        if (!pins.Contains(address) && findPolicyUnit is not null
            && await findPolicyUnit(address, version, cancellationToken) is { } policyPin)
            eligible = [policyPin];
        foreach (var pin in eligible)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (version is not null && version != pin.Reference.Manifest.Version) continue;
            if (!reads.TryGetValue(pin, out var unit))
            {
                try
                {
                    unit = await loadUnit(pin, target, cancellationToken);
                }
                catch (Exception exception) when (exception is AuthorizationDeniedException or ResourceScopeAccessDeniedException
                    or ResourceValidationException or SourceValidationException
                    || (pin.Aep is not null || pin.ProvisionalAep is not null)
                        && exception is (AepProtocolException or BootstrapDependencyException or AepEnrollmentException))
                {
                    unit = null;
                }
                reads.Add(pin, unit);
            }
            if (unit is not null) result.Add((pin, unit));
            if (result.Count > 1) break;
        }
        return result;
    }
}
