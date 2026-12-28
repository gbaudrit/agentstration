using Agentstration.Resources;

namespace Agentstration.SystemGraph.Contracts;

public sealed record SystemGraphImpactQuery(string Root, ResourceNamespace? Namespace = null, int MaximumDepth = 16, int MaximumPaths = 200);
public sealed record SystemGraphChangeQuery(string From, string To, ResourceNamespace? Namespace = null, int MaximumDepth = 16, int MaximumPaths = 200);
public sealed record SystemGraphImpactPath(IReadOnlyList<string> Nodes, IReadOnlyList<SystemGraphRelation> Relations, string Assessment);
public sealed record SystemGraphImpactResult(
    IReadOnlyList<SystemGraphNode> Nodes,
    IReadOnlyList<SystemGraphImpactPath> Paths,
    string Snapshot,
    DateTimeOffset ObservedAt,
    bool Truncated,
    bool HasCycles,
    bool GloballyComplete,
    IReadOnlyList<string> Limitations);

public sealed record SystemGraphChangeResult(string Assessment, SystemGraphImpactResult Previous, SystemGraphImpactResult Current);

public interface ISystemGraphImpactService
{
    Task<SystemGraphImpactResult> AnalyzeAsync(SystemGraphImpactQuery query, CancellationToken cancellationToken);
    Task<SystemGraphChangeResult> CompareAsync(SystemGraphChangeQuery query, CancellationToken cancellationToken);
    Task<IReadOnlyList<SystemGraphContributorCoverage>> GetCoverageAsync(CancellationToken cancellationToken);
}

/// <summary>Bounded, first-page neighborhoods from the same authorized observation as the comparison.</summary>
public sealed record SystemGraphChangeObservation(
    SystemGraphChangeResult Comparison,
    IReadOnlyDictionary<string, SystemGraphPage> Neighborhoods);

/// <summary>Optional in-process read for clients combining impact and inventory from one source.</summary>
public interface ISystemGraphChangeReader
{
    Task<SystemGraphChangeObservation> CompareWithNeighborhoodsAsync(SystemGraphChangeQuery query,
        Func<SystemGraphChangeResult, IReadOnlyList<string>> selectRoots, CancellationToken cancellationToken);
}
