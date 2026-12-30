using Agentstration.Resources;

namespace Agentstration.Agents;

public sealed record AgentToolSetAdoptionDependency(AgentAdoptionResourceVersion Resource, string? AccessPolicyETag = null);

public sealed record AgentToolSetAdoptionEvidence(AgentAdoptionResourceVersion Agent, AgentAdoptionResourceVersion SourceRevision,
    string SourceDefinitionHash, AgentAdoptionResourceVersion ToolSet, AgentAdoptionResourceVersion PreviousToolSet,
    AgentAdoptionResourceVersion TargetToolSet, string PreviousVersion, string TargetVersion, string PreviousHash,
    string TargetHash, IReadOnlyList<AgentToolSetAdoptionDependency> Dependencies)
{
    public bool Matches(AgentToolSetAdoptionEvidence other) => Agent == other.Agent && SourceRevision == other.SourceRevision
        && SourceDefinitionHash == other.SourceDefinitionHash && ToolSet == other.ToolSet
        && PreviousToolSet == other.PreviousToolSet && TargetToolSet == other.TargetToolSet
        && PreviousVersion == other.PreviousVersion && TargetVersion == other.TargetVersion && PreviousHash == other.PreviousHash
        && TargetHash == other.TargetHash && Dependencies.SequenceEqual(other.Dependencies);
}

public sealed record AgentToolSetAdoptionReceipt(string EvidenceKey, AgentAdoptionResourceVersion Revision, string DefinitionHash);

public sealed record AgentToolSetAdoptionCommit(AgentToolSetAdoptionReceipt Receipt, bool FirstCommit);

public sealed class AgentToolSetAdoptionReceiptAccessException() : Exception("The Agent ToolSet adoption receipt is unavailable to the current principal.");

public interface IAgentToolSetAdoptionStore
{
    Task<AgentToolSetAdoptionReceipt?> FindToolSetAdoptionAsync(ResourceScopeRef owner, Guid actionId, CancellationToken ct);

    Task<AgentToolSetAdoptionCommit?> CommitToolSetAdoptionAsync(Guid actionId, string evidenceKey, AgentToolSetAdoptionEvidence evidence,
        AgentRevision revision, CancellationToken ct);
}
