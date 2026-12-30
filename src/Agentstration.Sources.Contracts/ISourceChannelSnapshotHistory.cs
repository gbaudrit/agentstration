using Agentstration.Resources;

namespace Agentstration.Sources.Contracts;

/// <summary>Reads immutable snapshots for one Source in name order, strictly after the supplied name.</summary>
public interface ISourceChannelSnapshotHistory
{
    Task<IReadOnlyList<SourceChannelSnapshotResource>> ReadPageAsync(
        ResourceScopeRef scopeRef,
        ResourceNamespace @namespace,
        Guid sourceUid,
        string? afterName,
        int take,
        CancellationToken cancellationToken);
}
