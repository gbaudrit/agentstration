using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.Agents;

public enum AgentModelProfileAdoptionStatus
{
    Eligible,
    Unchanged,
    Published,
    Conflict,
    Denied,
    Unsupported,
    Failed
}

public sealed record AgentAdoptionResourceVersion(
    ResourceScopeRef Scope, ResourceNamespace Namespace, string Kind, string Name,
    Guid Uid, long Generation, string ETag)
{
    [JsonIgnore]
    public ScopedResourceAddress Address => new(Scope, Namespace, Kind, Name);
}

public sealed record AgentAdoptionUseProof(AgentAdoptionResourceVersion Resource,
    AgentAdoptionResourceVersion PolicySource, string PolicyETag);

public sealed record AgentModelProfileAdoptionEvidence(
    AgentAdoptionResourceVersion Agent, AgentAdoptionResourceVersion SourceRevision,
    string SourceDefinitionHash, ResolvedResourceDependency PinnedProfile, AgentAdoptionResourceVersion ProposedProfile,
    IReadOnlyList<AgentAdoptionResourceVersion> OtherDependencies, string? ProfileAccessPolicyETag = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AgentAdoptionUseProof>? OtherDependencyUseProofs { get; init; }

    public bool Matches(AgentModelProfileAdoptionEvidence other) =>
        Agent == other.Agent && SourceRevision == other.SourceRevision && SourceDefinitionHash == other.SourceDefinitionHash
        && PinnedProfile == other.PinnedProfile && ProposedProfile == other.ProposedProfile
        && ProfileAccessPolicyETag == other.ProfileAccessPolicyETag && OtherDependencies.SequenceEqual(other.OtherDependencies)
        && (OtherDependencyUseProofs ?? []).SequenceEqual(other.OtherDependencyUseProofs ?? []);
}

public sealed record AgentModelProfileAdoptionReview(
    AgentModelProfileAdoptionStatus Status, string Reason, AgentModelProfileAdoptionEvidence? Evidence = null);

public sealed record AgentModelProfileAdoptionPublication(
    AgentAdoptionResourceVersion Agent, AgentAdoptionResourceVersion Revision, string DefinitionHash,
    AgentAdoptionResourceVersion ModelProfile);

public sealed record AgentModelProfileAdoptionResult(
    AgentModelProfileAdoptionStatus Status, string Reason, AgentModelProfileAdoptionPublication? Publication = null);

public sealed record AgentModelProfileAdoptionReceipt(
    AgentModelProfileAdoptionEvidence Evidence, AgentModelProfileAdoptionResult Result);

public sealed record AgentModelProfileAdoptionWrite(
    Guid ActionId, AgentModelProfileAdoptionEvidence Evidence, AgentResource? Agent, AgentRevision? Revision);

public sealed record AgentModelProfileAdoptionCommit(AgentModelProfileAdoptionReceipt Receipt, bool FirstCommit);

public interface IAgentModelProfileAdoptionStore
{
    Task<AgentModelProfileAdoptionReceipt?> FindReceiptAsync(ResourceScopeRef ownerScope, Guid actionId, CancellationToken cancellationToken);

    Task<AgentModelProfileAdoptionCommit> CommitAsync(AgentModelProfileAdoptionWrite write, CancellationToken cancellationToken);
}
