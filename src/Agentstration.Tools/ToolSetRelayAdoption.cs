using Agentstration.Resources;

namespace Agentstration.Tools;

public sealed record ToolSetRelayAdoptionStamp(ResourceScopeRef Scope, ResourceNamespace Namespace, string Kind,
    string Name, Guid Uid, long Generation, string ETag);

public sealed record ToolSetRelayAdoptionEvidence(ToolSetRelayAdoptionStamp Draft, ToolSetRelayAdoptionStamp Source,
    ToolSetRelayAdoptionStamp FromRelay, ToolSetRelayAdoptionStamp ToRelay, string TargetVersion,
    IReadOnlyList<ToolSetRelayAdoptionStamp> Dependencies)
{
    public bool Matches(ToolSetRelayAdoptionEvidence other) => Draft == other.Draft && Source == other.Source
        && FromRelay == other.FromRelay && ToRelay == other.ToRelay && TargetVersion == other.TargetVersion
        && Dependencies.SequenceEqual(other.Dependencies);
}

public sealed record ToolSetRelayAdoptionReceipt(string EvidenceKey, ToolSetRelayAdoptionStamp Publication);

public sealed record ToolSetRelayAdoptionCommit(ToolSetRelayAdoptionReceipt Receipt, bool FirstCommit);

public interface IToolSetRelayAdoptionStore
{
    Task<ToolSetRelayAdoptionReceipt?> FindToolSetRelayAdoptionAsync(ResourceScopeRef scope, Guid actionId, CancellationToken ct);

    Task<ToolSetRelayAdoptionCommit?> CommitToolSetRelayAdoptionAsync(Guid actionId, string evidenceKey,
        ToolSetRelayAdoptionEvidence evidence, ToolSetVersionResource publication, CancellationToken ct);
}
