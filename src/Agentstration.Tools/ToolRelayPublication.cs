using Agentstration.Resources;

namespace Agentstration.Tools;

public sealed record ToolRelayPublicationStamp(ResourceScopeRef Scope, ResourceNamespace Namespace, string Kind,
    string Name, Guid Uid, long Generation, string ETag);

public sealed record ToolRelayPublicationEvidence(ToolRelayPublicationStamp Draft, ToolRelayPublicationStamp PreviousPublication,
    ToolRelayPublicationStamp PreviousMaterialization, ToolRelayPublicationStamp Upstream, ToolRelayPublicationStamp UpstreamProvider,
    ToolRelayPublicationStamp RelayProvider, string PreviousVersion, string TargetVersion, long PreviousSourceGeneration);

public sealed record ToolRelayPublicationReceipt(string EvidenceKey, ToolRelayPublicationStamp Publication, ToolRelayPublicationStamp Materialized);

public interface IToolRelayPublicationStore
{
    Task<ToolRelayPublicationReceipt?> FindRelayPublicationAsync(ResourceScopeRef scope, Guid actionId, CancellationToken ct);

    Task<ToolRelayPublicationReceipt?> CommitRelayPublicationAsync(Guid actionId, string evidenceKey, ToolRelayPublicationEvidence evidence,
        ToolDefinitionVersionResource publication, ToolResource materialized, CancellationToken ct);
}
