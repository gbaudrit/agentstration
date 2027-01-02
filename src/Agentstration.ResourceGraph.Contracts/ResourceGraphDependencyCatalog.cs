using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.ResourceGraph.Contracts;

/// <summary>A native definition with an opaque fingerprint of its exact immutable catalogue and binding evidence.</summary>
public sealed record ResourceGraphCatalogCandidate(ScopedResourceAddress Address, JsonElement NativeDefinition,
    string PublicationFingerprint);

public enum ResourceGraphCatalogState { Unavailable, Declared, Ambiguous, Incompatible, Promised }

public sealed record ResourceGraphCatalogResolution(ResourceGraphCatalogState State, ResourceGraphCatalogCandidate? Candidate = null);

/// <summary>Looks up a single missing native requirement in authorized immutable publications.</summary>
public interface IResourceGraphDependencyCatalog
{
    /// <remarks>Only a compatible, uniquely selected and authorized publication is declared. Denied and missing are indistinguishable.</remarks>
    Task<ResourceGraphCatalogResolution> ResolveAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken);
}

/// <summary>Multiple authorized native resources match a reference without an exact owner.</summary>
public sealed class ResourceGraphExternalAmbiguousException() : Exception("Multiple usable native resources match the reference.");
