using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Schemas;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Web.Hosting;

/// <summary>Comparison of only the bounded, authorized System Graph observations for a single Data Source rebind.</summary>
internal sealed record BootstrapSchemaMigrationImpactDelta(
    SystemGraphIdentity Predecessor, SystemGraphIdentity Consumer, BootstrapCompositionDependencyRevision ConsumerRevision,
    Guid PreviousPublicationUid, string DefinitionHash, string BindingDigest, string BeforeDigest, string ExpectedAfterDigest)
{
    private const string OutputSchemaField = "definition.dataset.outputSchema";

    internal static BootstrapSchemaMigrationImpactDelta? Capture(SystemGraphChangeObservation observation,
        SystemGraphIdentity predecessor, SystemGraphIdentity consumer, ResourceLifecycleTarget previousPublication,
        BootstrapCompositionDependencyRevision previousPublicationRevision, long previousSchemaGeneration,
        BootstrapCompositionDependencyRevision consumerRevision, string definitionHash)
    {
        if (predecessor.Kind != SchemaResourceKinds.Schema || consumer.Kind != DataSourceResourceKinds.DataSource
            || predecessor.OwnerScope != consumer.OwnerScope || consumerRevision.Generation == long.MaxValue
            || !ReadObservation(observation, predecessor, consumer, consumerRevision, out var neighborhood))
            return null;

        var oldRoot = SystemGraphIds.Publication(predecessor.ResourceUid, previousPublication.Version ?? "");
        var previous = observation.Comparison.Previous;
        if (!MatchesPublication(previous.Nodes, oldRoot, predecessor, previousPublication, previousPublicationRevision, previousSchemaGeneration, definitionHash)
            || !TryReadBinding(neighborhood, consumer, oldRoot, previousPublication.Version!, definitionHash, out var binding)
            || !previous.Paths.Any(path => path.Relations.Contains(binding)))
            return null;

        var current = observation.Comparison.Current;
        var retainedImpact = WithoutPathsThrough(previous, predecessor, binding);
        var retainedNeighborhood = WithoutBinding(neighborhood, consumer, binding);
        // Facts that leave this one-hop view must still be observable in one of the retained cones.
        // A relation absent from both cones cannot be distinguished from an unrelated removal.
        if (neighborhood.Nodes.Except(retainedNeighborhood.Nodes).Except(retainedImpact.Nodes.Concat(current.Nodes)).Any()
            || neighborhood.Relations.Except(retainedNeighborhood.Relations).Where(edge => edge != binding)
                .Except(retainedImpact.Paths.Concat(current.Paths).SelectMany(path => path.Relations)).Any())
            return null;

        var before = ObservationDigest(previous, current, neighborhood, consumer, consumerRevision);
        var after = ObservationDigest(retainedImpact, current, retainedNeighborhood, consumer, consumerRevision);
        return new(predecessor, consumer, consumerRevision, previousPublication.Uid, definitionHash, DigestBinding(binding), before, after);
    }

    internal bool MatchesAfter(SystemGraphChangeObservation observation, SystemGraphIdentity successor,
        BootstrapCompositionDependencyRevision successorRevision, ResourceLifecycleTarget successorPublication,
        BootstrapCompositionDependencyRevision publicationRevision, BootstrapCompositionDependencyRevision consumerReceipt)
    {
        if (consumerReceipt.Generation != ConsumerRevision.Generation + 1 || consumerReceipt.ETag == ConsumerRevision.ETag
            || !ReadObservation(observation, Predecessor, Consumer, consumerReceipt, out var neighborhood))
            return false;

        var successorRoot = SystemGraphIds.Publication(successor.ResourceUid, successorPublication.Version ?? "");
        if (successorRevision.Generation is not { } schemaGeneration
            || !MatchesPublication(neighborhood.Nodes, successorRoot, successor, successorPublication, publicationRevision, schemaGeneration, DefinitionHash)
            || !TryReadBinding(neighborhood, Consumer, successorRoot, successorPublication.Version!, DefinitionHash, out var binding)
            || DigestBinding(binding) != BindingDigest
            || !MatchesSuccessor(observation, successor, successorRevision, successorPublication, publicationRevision, binding))
            return false;

        var after = ObservationDigest(observation.Comparison.Previous, observation.Comparison.Current,
            WithoutBinding(neighborhood, Consumer, binding), Consumer, ConsumerRevision);
        return after == ExpectedAfterDigest;
    }

    internal bool MatchesSuccessor(SystemGraphChangeObservation observation, SystemGraphIdentity successor,
        BootstrapCompositionDependencyRevision successorRevision, ResourceLifecycleTarget successorPublication,
        BootstrapCompositionDependencyRevision publicationRevision, SystemGraphRelation? binding = null)
    {
        var root = SystemGraphIds.Publication(successor.ResourceUid, successorPublication.Version ?? "");
        var membership = new SystemGraphRelation(SystemGraphIds.Definition(successor.ResourceUid), root, "publication");
        return successor.Kind == SchemaResourceKinds.Schema && successor.ResourceUid != Predecessor.ResourceUid
            && successor.OwnerScope == Consumer.OwnerScope && successorPublication.Uid != PreviousPublicationUid
            && successorRevision.Uid == successor.ResourceUid && successorRevision.Version is null
            && successorRevision.Generation is { } generation && generation >= 1 && !string.IsNullOrWhiteSpace(successorRevision.ETag)
            && observation.Neighborhoods.TryGetValue(root, out var page) && !page.HasMore && page.NextCursor is null && !page.GloballyComplete
            && MatchesPublication(page.Nodes, root, successor, successorPublication, publicationRevision, generation, DefinitionHash)
            && page.Nodes.Any(node => node.Id == membership.Source && node.Identity == successor && node.State == "definition"
                && node.Evidence is { } evidence && evidence.Generation == generation && evidence.ETag == successorRevision.ETag)
            && page.Relations.Where(edge => edge.Source == root || edge.Target == root).ToHashSet()
                .SetEquals(binding is null ? [membership] : [membership, binding]);
    }

    private static bool ReadObservation(SystemGraphChangeObservation observation, SystemGraphIdentity predecessor,
        SystemGraphIdentity consumer, BootstrapCompositionDependencyRevision revision, out SystemGraphPage neighborhood)
    {
        neighborhood = null!;
        var (previous, current) = (observation.Comparison.Previous, observation.Comparison.Current);
        var predecessorRoot = SystemGraphIds.Definition(predecessor.ResourceUid);
        var consumerRoot = SystemGraphIds.Definition(consumer.ResourceUid);
        if (previous.Truncated || current.Truncated || previous.HasCycles || current.HasCycles
            || previous.GloballyComplete || current.GloballyComplete || string.IsNullOrWhiteSpace(previous.Snapshot)
            || previous.Snapshot != current.Snapshot || previous.ObservedAt != current.ObservedAt
            || !previous.Nodes.Any(node => node.Id == predecessorRoot && node.Identity == predecessor && node.State == "definition")
            || previous.Paths.Any(path => path.Nodes.FirstOrDefault() != predecessorRoot)
            || current.Paths.Any(path => path.Nodes.FirstOrDefault() != consumerRoot)
            || !current.Nodes.Any(IsConsumer) || !previous.Nodes.Where(node => node.Id == consumerRoot).All(IsConsumer)
            || !observation.Neighborhoods.TryGetValue(consumerRoot, out var page) || page.HasMore || page.NextCursor is not null
            || page.GloballyComplete || !page.Nodes.Any(IsConsumer))
            return false;
        neighborhood = page;
        return true;

        bool IsConsumer(SystemGraphNode node) => revision.Uid == consumer.ResourceUid
            && revision.Version is null && revision.Generation is >= 1 && !string.IsNullOrWhiteSpace(revision.ETag)
            && node.Id == consumerRoot && node.Identity == consumer && node.State == "definition"
            && node.Evidence is { } evidence && evidence.Generation == revision.Generation && evidence.ETag == revision.ETag;
    }

    private static bool MatchesPublication(IReadOnlyList<SystemGraphNode> nodes, string root, SystemGraphIdentity owner,
        ResourceLifecycleTarget publication, BootstrapCompositionDependencyRevision revision, long schemaGeneration, string definitionHash) =>
        publication.Address.Kind == SchemaResourceKinds.SchemaVersion && publication.Address.ScopeRef == owner.OwnerScope
        && publication.Address.Namespace == owner.Namespace && publication.Version is { Length: > 0 } version
        && publication.Address.Name == SchemaManagementService.VersionResourceName(owner.Name, version)
        && publication.Uid != Guid.Empty && revision.Uid == publication.Uid && revision.Version == version
        && !string.IsNullOrWhiteSpace(revision.ETag) && !string.IsNullOrWhiteSpace(definitionHash)
        && nodes.Any(node => node.Id == root && node.Identity == owner && node.State == "publication"
            && node.Evidence is { } evidence && evidence.PublicationUid == publication.Uid && evidence.Publication == version
            && evidence.Generation == schemaGeneration && evidence.ETag == revision.ETag && evidence.Hash == definitionHash);

    private static bool TryReadBinding(SystemGraphPage neighborhood, SystemGraphIdentity consumer, string target,
        string version, string hash, out SystemGraphRelation binding)
    {
        var root = SystemGraphIds.Definition(consumer.ResourceUid);
        var candidates = neighborhood.Relations.Where(edge => edge.Source == root && edge.SourceField == OutputSchemaField).Take(2).ToArray();
        if (candidates is [var match] && match.Target == target && match.Kind == "exact-dependency" && match.Resolution == "recorded-pin"
            && match.SelectedPublication == version && match.ExpectedHash == hash && match.ParentHash == hash
            && string.IsNullOrEmpty(match.TargetField) && match.ViaNodeId is null && match.Path is null)
        {
            binding = match;
            return true;
        }
        binding = null!;
        return false;
    }

    private static SystemGraphImpactResult WithoutPathsThrough(SystemGraphImpactResult impact, SystemGraphIdentity predecessor,
        SystemGraphRelation binding)
    {
        var paths = impact.Paths.Where(path => !path.Relations.Contains(binding)).ToArray();
        var reachable = paths.SelectMany(path => path.Nodes).ToHashSet(StringComparer.Ordinal);
        reachable.Add(SystemGraphIds.Definition(predecessor.ResourceUid));
        return impact with { Paths = paths, Nodes = impact.Nodes.Where(node => reachable.Contains(node.Id)).ToArray() };
    }

    private static SystemGraphPage WithoutBinding(SystemGraphPage neighborhood, SystemGraphIdentity consumer, SystemGraphRelation binding)
    {
        var root = SystemGraphIds.Definition(consumer.ResourceUid);
        var remaining = neighborhood.Relations.Where(edge => edge != binding).ToArray();
        var visible = new HashSet<string>(StringComparer.Ordinal) { root };
        foreach (var edge in remaining.Where(edge => edge.Source == root || edge.Target == root))
        {
            visible.Add(edge.Source);
            visible.Add(edge.Target);
            if (edge.ViaNodeId is { } via) visible.Add(via);
            if (edge.Path is { } path)
            {
                visible.Add(path.Source);
                visible.Add(path.Target);
            }
        }
        var nodes = neighborhood.Nodes.Where(node => visible.Contains(node.Id)).ToArray();
        var relations = remaining.Where(edge => visible.Contains(edge.Source) && visible.Contains(edge.Target))
            .Select(edge => edge.RestrictPath(visible.Contains)).Distinct().ToArray();
        return neighborhood with { Nodes = nodes, Relations = relations };
    }

    private static string ObservationDigest(SystemGraphImpactResult predecessor, SystemGraphImpactResult consumerImpact,
        SystemGraphPage neighborhood, SystemGraphIdentity consumer, BootstrapCompositionDependencyRevision previousRevision)
    {
        var root = SystemGraphIds.Definition(consumer.ResourceUid);
        SystemGraphNode[] Nodes(IEnumerable<SystemGraphNode> nodes) => nodes.Select(node =>
                node.Id == root && node.Identity == consumer && node.Evidence is { } evidence
                    ? node with { Evidence = evidence with { Generation = previousRevision.Generation, ETag = previousRevision.ETag } }
                    : node)
            .OrderBy(node => node.Id, StringComparer.Ordinal).ToArray();
        string Impact(SystemGraphImpactResult impact) => Digest(new
        {
            Nodes = Nodes(impact.Nodes),
            Paths = impact.Paths.OrderBy(Digest, StringComparer.Ordinal).ToArray(),
            impact.Truncated,
            impact.HasCycles,
            impact.GloballyComplete,
            impact.Limitations
        });
        var localNodes = Nodes(neighborhood.Nodes);
        var owners = localNodes.Select(node => node.Identity.OwnerScope).ToHashSet();
        return Digest(new
        {
            Predecessor = Impact(predecessor),
            Consumer = Impact(consumerImpact),
            Neighborhood = new
            {
                Nodes = localNodes,
                Relations = neighborhood.Relations.OrderBy(Digest, StringComparer.Ordinal).ToArray(),
                Scopes = neighborhood.Scopes.Where(scope => owners.Contains(scope.Scope)).Select(scope =>
                    scope with { Parent = scope.Parent is { } parent && owners.Contains(parent) ? parent : null })
                    .OrderBy(scope => scope.Scope.Value, StringComparer.Ordinal).ToArray(),
                neighborhood.Coverage,
                neighborhood.GloballyComplete
            }
        });
    }

    private static string Digest<T>(T value) =>
        ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));

    private static string DigestBinding(SystemGraphRelation binding) =>
        Digest(binding with { Target = "", SelectedPublication = null, TargetField = null });
}
