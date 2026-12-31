using System.Text.Json;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceGraph;

public sealed partial class ResourceGraph
{
    /// <summary>Expands the currently declared roots without modifying the authored graph.</summary>
    public Task<ResourceApplicationPlan> ResolveDependencyClosureAsync(
        IResourceGraphDependencyCatalog catalog, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        cancellationToken.ThrowIfCancellationRequested();
        var closure = new ResourceGraph(families.Values, visibleScopes, external);
        closure.issues.AddRange(issues);
        foreach (var node in nodes.Values)
            node.CopyIssuesTo(closure.AddNode(node.Address, node.NativeDefinition, node.Evidence, node.CatalogPublicationFingerprint));
        return closure.ExpandDependenciesAsync(catalog, cancellationToken);
    }

    private async Task<ResourceApplicationPlan> ExpandDependenciesAsync(IResourceGraphDependencyCatalog catalog,
        CancellationToken cancellationToken)
    {
        var lookups = new ClosureLookups(this);
        var remaining = new Queue<ResourceGraphNode>(nodes.Values);
        while (remaining.TryDequeue(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var requirement in node.Description.Requirements)
            {
                if (requirement.References.Count < requirement.Minimum || requirement.References.Count > requirement.Maximum)
                    continue;
                foreach (var reference in requirement.References.Distinct())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var lookup = Lookup(node, requirement, reference, lookups);
                    if (reference.Resource.ScopeRef is { } owner && !lookup.VisibleScopes.Contains(owner)) continue;
                    var matches = FindNodes(lookup);
                    if (matches.Any(target => target.CatalogPublicationFingerprint is null) || lookups.IsResolved(lookup)) continue;
                    if (reference.Output is null)
                    {
                        try
                        {
                            if (await lookups.GetExternalAsync(lookup, cancellationToken) is not null) continue;
                        }
                        catch (ResourceGraphExternalAmbiguousException)
                        {
                            lookups.AddIssue(lookup, "reference-ambiguous");
                            continue;
                        }
                    }

                    // Each consumer needs authorization even after another consumer discovers the same definition.
                    // A pinned physical identity cannot be declared by a distribution catalogue.
                    if (reference.Uid is not null || reference.Generation is not null) continue;
                    var resolution = await catalog.ResolveAsync(lookup, cancellationToken);
                    if (resolution is not { State: ResourceGraphCatalogState.Declared, Candidate: { } candidate }
                        || !MatchesCatalog(lookup, candidate))
                    {
                        lookups.AddIssue(lookup, resolution.State switch
                        {
                            ResourceGraphCatalogState.Ambiguous => "catalog-reference-ambiguous",
                            ResourceGraphCatalogState.Incompatible => "catalog-reference-incompatible",
                            ResourceGraphCatalogState.Promised => "catalog-reference-promised",
                            ResourceGraphCatalogState.Declared => "catalog-reference-pin-mismatch",
                            _ => "reference-unavailable"
                        });
                        continue;
                    }

                    if (nodes.TryGetValue(Id(candidate.Address), out var prior))
                    {
                        if (prior.CatalogPublicationFingerprint == candidate.PublicationFingerprint && JsonElement.DeepEquals(prior.NativeDefinition, candidate.NativeDefinition))
                            lookups.AllowDeclaration(lookup);
                        else
                            lookups.AddIssue(lookup, "catalog-reference-incompatible");
                        continue;
                    }
                    var declaration = AddNode(candidate.Address, candidate.NativeDefinition, evidence: null, candidate.PublicationFingerprint);
                    if (DeclarationMismatch(declaration, requirement, reference) is { } mismatch)
                    {
                        nodes.Remove(declaration.Id);
                        lookups.AddIssue(lookup, mismatch);
                        continue;
                    }
                    remaining.Enqueue(declaration);
                    lookups.AllowDeclaration(lookup);
                }
            }
        }
        return await GetApplicationPlanAsync(lookups, cancellationToken);
    }

    private ResourceGraphLookup Lookup(ResourceGraphNode node, ResourceGraphRequirement requirement,
        ResourceGraphReference reference, ClosureLookups? lookups)
    {
        if (reference.InConsumerScope && reference.Resource.ScopeRef is null)
            reference = reference with { Resource = reference.Resource with { ScopeRef = node.Address.ScopeRef } };
        return new(node.Address, reference.ProducerKind ?? requirement.TargetKind, reference,
            lookups?.VisibleScopes(node.Address.ScopeRef) ?? visibleScopes(node.Address.ScopeRef));
    }

    private ResourceGraphNode[] FindNodes(ResourceGraphLookup lookup) => lookup.VisibleScopes
        .Where(scope => lookup.Reference.Resource.ScopeRef is null || scope == lookup.Reference.Resource.ScopeRef)
        .Distinct()
        .Select(scope => nodes.GetValueOrDefault(Id(new(scope, lookup.Reference.Resource.Namespace ?? lookup.Consumer.Namespace,
            lookup.TargetKind, lookup.Reference.Resource.Name))))
        .OfType<ResourceGraphNode>().ToArray();

    private Task<ResourceGraphExternalTarget?> ResolveExternalAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken) =>
        external?.ResolveAsync(lookup, cancellationToken) ?? Task.FromResult<ResourceGraphExternalTarget?>(null);

    private static bool MatchesAddress(ResourceGraphLookup lookup, ScopedResourceAddress address) =>
        address.Kind == lookup.TargetKind && address.Name == lookup.Reference.Resource.Name
        && address.Namespace == (lookup.Reference.Resource.Namespace ?? lookup.Consumer.Namespace)
        && lookup.VisibleScopes.Contains(address.ScopeRef)
        && (lookup.Reference.Resource.ScopeRef is not { } exact || exact == address.ScopeRef);

    private static string? DeclarationMismatch(ResourceGraphNode target, ResourceGraphRequirement requirement,
        ResourceGraphReference reference)
    {
        if (reference.Output is { } output)
            return target.Description.Outputs.Any(item => item.Name == output && item.Kind == requirement.TargetKind)
                ? null : "output-not-declared";
        if (reference.Version is not { } version) return null;
        if (!target.Description.Publications.Contains(version, StringComparer.Ordinal) && target.Evidence?.Version != version)
            return "publication-not-declared";
        if (reference.TypePin is { } pin && reference.Uid is null && target.Description.TypePublications.GetValueOrDefault(version) != pin)
            return "publication-contract-mismatch";
        return null;
    }

    private static bool MatchesCatalog(ResourceGraphLookup lookup, ResourceGraphCatalogCandidate candidate) =>
        MatchesAddress(lookup, candidate.Address) && candidate.NativeDefinition.ValueKind == JsonValueKind.Object
        && !string.IsNullOrWhiteSpace(candidate.PublicationFingerprint);

    private sealed class ClosureLookups(ResourceGraph graph)
    {
        private readonly Dictionary<ResourceScopeRef, IReadOnlyList<ResourceScopeRef>> visible = [];
        private readonly Dictionary<(ScopedResourceAddress, string, ResourceGraphReference), ResourceGraphExternalTarget?> existing = [];
        private readonly Dictionary<(ScopedResourceAddress, string, ResourceGraphReference), string?> declarations = [];

        public IReadOnlyList<ResourceScopeRef> VisibleScopes(ResourceScopeRef scope)
        {
            if (!visible.TryGetValue(scope, out var scopes))
            {
                scopes = Array.AsReadOnly(graph.visibleScopes(scope).Distinct().ToArray());
                visible.Add(scope, scopes);
            }
            return scopes;
        }

        public async Task<ResourceGraphExternalTarget?> GetExternalAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken)
        {
            var key = Key(lookup);
            if (!existing.TryGetValue(key, out var target))
            {
                target = await graph.ResolveExternalAsync(lookup, cancellationToken);
                existing.Add(key, target);
            }
            return target;
        }

        public bool HasObservedExisting(ResourceGraphLookup lookup) => existing.GetValueOrDefault(Key(lookup)) is not null;
        public bool IsResolved(ResourceGraphLookup lookup) => declarations.ContainsKey(Key(lookup));
        public string? IssueFor(ResourceGraphLookup lookup) => declarations.GetValueOrDefault(Key(lookup));
        public void AddIssue(ResourceGraphLookup lookup, string code) => declarations.Add(Key(lookup), code);
        public void AllowDeclaration(ResourceGraphLookup lookup) => declarations.Add(Key(lookup), null);

        private static (ScopedResourceAddress, string, ResourceGraphReference) Key(ResourceGraphLookup lookup) =>
            (lookup.Consumer, lookup.TargetKind, lookup.Reference);
    }
}
