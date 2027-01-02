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

public sealed record AgentPackModelProfileSwitch(Guid ApplicationId, AgentAdoptionResourceVersion PreviousProfile);

public sealed record AgentModelProfileAdoptionEvidence(
    AgentAdoptionResourceVersion Agent, AgentAdoptionResourceVersion SourceRevision,
    string SourceDefinitionHash, ResolvedResourceDependency PinnedProfile, AgentAdoptionResourceVersion ProposedProfile,
    IReadOnlyList<AgentAdoptionResourceVersion> OtherDependencies, string? ProfileAccessPolicyETag = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AgentAdoptionUseProof>? OtherDependencyUseProofs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentPackModelProfileSwitch? PackSwitch { get; init; }

    [JsonIgnore]
    public ResolvedResourceDependency AdoptedPin => new(ProposedProfile.Uid, ProposedProfile.Scope, ProposedProfile.Namespace,
        ProposedProfile.Kind, ProposedProfile.Name, ProposedProfile.Generation);

    public bool MatchesProfileSelection() => PackSwitch is { } change
        ? change.ApplicationId != Guid.Empty && PinnedProfile.Version is null && AdoptedPin.Uid != PinnedProfile.Uid
            && ProposedProfile.Scope == Agent.Scope && change.PreviousProfile.Scope == Agent.Scope
            && ProposedProfile.Namespace == Agent.Namespace && change.PreviousProfile.Namespace == Agent.Namespace
            && PinnedProfile == new ResolvedResourceDependency(change.PreviousProfile.Uid, change.PreviousProfile.Scope,
                change.PreviousProfile.Namespace, change.PreviousProfile.Kind, change.PreviousProfile.Name, change.PreviousProfile.Generation)
            && change.PreviousProfile.Kind == ProposedProfile.Kind && change.PreviousProfile.Address != ProposedProfile.Address
        : PinnedProfile == AdoptedPin with { Generation = PinnedProfile.Generation };

    public bool MatchesPackAuthority(ResourceGovernance agent, ResourceGovernance source, ResourceGovernance previous,
        ResourceGovernance successor, ResourceGovernance? authority, ResourceBootstrapApplication? application) =>
        PackSwitch is { } change && application?.ApplicationId == change.ApplicationId && application.TargetScope == Agent.Scope
        && agent.ManagedBy is { Kind: ResourceManagementAuthorityKind.PackInstallation } manager
        && authority?.ManagedBy == manager && agent.Origin == authority.Origin && previous.ManagedBy == manager
        && previous.Origin == agent.Origin && successor.ManagedBy == manager && successor.Origin == agent.Origin
        && successor.AppliedBy?.ApplicationId == change.ApplicationId
        && (!source.IsManaged || source.ManagedBy == manager && source.Origin == agent.Origin);

    public bool Matches(AgentModelProfileAdoptionEvidence other) =>
        Agent == other.Agent && SourceRevision == other.SourceRevision && SourceDefinitionHash == other.SourceDefinitionHash
        && PinnedProfile == other.PinnedProfile && ProposedProfile == other.ProposedProfile && PackSwitch == other.PackSwitch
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
