using System.Globalization;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public sealed partial class FlowService
{
    // The host enters the authorized write context for this exact owner, including during review.
    public async Task<FlowAgentAdoptionEvidence> ReviewAgentAdoptionAsync(ResourceScopeRef owner, FlowId flow,
        string sourceVersion, string targetVersion, FlowTargetReference expectedAgent, CancellationToken ct,
        FlowAgentAdoptionOrigin origin = FlowAgentAdoptionOrigin.ModelProfile)
    {
        DemandAgentAdoptionSupport();
        if (!IsExactOwnedAgent(expectedAgent, owner) || string.IsNullOrWhiteSpace(sourceVersion)
            || string.IsNullOrWhiteSpace(targetVersion) || sourceVersion.Length > 128 || targetVersion.Length > 128
            || string.Equals(sourceVersion, targetVersion, StringComparison.Ordinal))
            throw new FlowValidationException("flow_agent_adoption_invalid", "Select an exact source and a distinct target version.");

        var current = await RequireAdoptableFlowAsync(owner, flow, ct);
        var source = await repository.GetVersionExactAsync(owner, flow, sourceVersion, ct);
        if (source is null || source.Value.ResourceUid != current.Value.Uid || source.Value.ScopeRef != owner || source.Value.FlowId != flow)
            throw new FlowValidationException("flow_agent_adoption_stale", "The reviewed Flow publication is unavailable.");
        if (source.Value.Graph is not null || source.Value.SchemaBindings is { Count: > 0 }
            || source.Value.Governance.IsManaged || IsSystemManaged(source.Value.Metadata)
            || source.Value.Definition is not DirectFlowDefinition direct)
            throw UnsupportedAgentAdoption();
        if (AgentAdoptionIdentity(direct.Target) != AgentAdoptionIdentity(expectedAgent)
            || source.Value.DefinitionHash is not { } sourceHash || sourceHash != FlowDefinitionHash.Compute(source.Value.Definition))
            throw new FlowValidationException("flow_agent_adoption_stale", "The reviewed Flow or Agent pin has changed.");

        FlowValidator.ValidateVersion(source.Value with { Version = targetVersion });
        if (await repository.HasAgentAdoptionDraftAsync(owner, flow, ct))
            throw new FlowValidationException("flow_agent_adoption_draft_present", "A saved Flow draft requires a separate publication review.");
        if (await repository.GetVersionExactAsync(owner, flow, targetVersion, ct) is not null)
            throw new FlowValidationException("flow_agent_adoption_stale", "The selected target version is no longer available.");
        return new(owner, flow, current.Value.Uid, current.ETag, sourceVersion, source.ETag,
            sourceHash, targetVersion, AgentAdoptionIdentity(expectedAgent), origin);
    }

    // The action ID is stable across retries of the same reviewed publication.
    public async Task<FlowAgentAdoptionPublication> PublishAgentAdoptionAsync(Guid actionId, FlowAgentAdoptionEvidence evidence,
        FlowTargetReference adoptedAgent, CancellationToken ct, FlowAgentAdoptionRevisionStamps? stamps = null)
    {
        DemandAgentAdoptionSupport();
        var resolver = agentReferences!;
        var target = AgentAdoptionIdentity(adoptedAgent);
        var previous = AgentAdoptionIdentity(evidence.ExpectedAgent);
        if (actionId == Guid.Empty || evidence.Origin == FlowAgentAdoptionOrigin.ToolSet && stamps is null
            || !IsExactOwnedAgent(previous, evidence.Owner) || !IsExactOwnedAgent(target, evidence.Owner)
            || target.ResourceUid != previous.ResourceUid || target.Id != previous.Id || target.Namespace != previous.Namespace
            || target.RevisionUid == previous.RevisionUid || target.DefinitionHash == previous.DefinitionHash
            || !long.TryParse(previous.Version, CultureInfo.InvariantCulture, out var previousGeneration) || previousGeneration == long.MaxValue
            || target.Version != (previousGeneration + 1).ToString(CultureInfo.InvariantCulture))
            throw new FlowValidationException("flow_agent_adoption_invalid", "Select the exact authorized successor of the reviewed Agent revision.");

        if (await repository.FindAgentAdoptionAsync(evidence.Owner, actionId, ct) is { } existing)
            return await ReplayAsync(existing);

        FlowAgentAdoptionEvidence current;
        try
        {
            current = await ReviewAgentAdoptionAsync(evidence.Owner, evidence.Flow, evidence.SourceVersion,
                evidence.TargetVersion, previous, ct, evidence.Origin);
        }
        catch (FlowValidationException exception) when (exception.Code == "flow_agent_adoption_stale")
        {
            // A concurrent retry may have published the reserved version while this attempt reviewed it.
            if (await repository.FindAgentAdoptionAsync(evidence.Owner, actionId, ct) is { } concurrent)
                return await ReplayAsync(concurrent);
            throw;
        }
        if (current != evidence)
            throw new FlowValidationException("flow_agent_adoption_stale", "The Flow evidence changed after review.");

        var verified = await resolver.ResolvePublishedAdoptionAsync(evidence.Owner, target, previous.RevisionUid!.Value, evidence.Origin, stamps, ct);
        if (AgentAdoptionIdentity(verified) != target)
            throw new FlowValidationException("flow_agent_adoption_stale", "The selected Agent revision has changed.");
        var committed = await repository.CommitAgentAdoptionAsync(actionId, evidence, target, ct);
        return committed.FirstCommit ? committed.Receipt.Publication : await ReplayAsync(committed.Receipt);

        async Task<FlowAgentAdoptionPublication> ReplayAsync(FlowAgentAdoptionReceipt receipt)
        {
            if (receipt.Evidence != evidence || receipt.AdoptedAgent != target)
                throw new FlowValidationException("flow_agent_adoption_conflict", "This action identity has different reviewed evidence.");
            var flow = await RequireAdoptableFlowAsync(evidence.Owner, evidence.Flow, ct);
            if (flow.Value.Uid != evidence.FlowUid)
                throw new FlowValidationException("flow_agent_adoption_stale", "The reviewed Flow is unavailable.");
            await resolver.ValidateAdoptionReplayAsync(evidence.Owner, target, ct);
            return receipt.Publication;
        }
    }

    private async Task<StoredFlow> RequireAdoptableFlowAsync(ResourceScopeRef owner, FlowId flow, CancellationToken ct)
    {
        var current = await repository.GetExactAsync(owner, flow, ct);
        if (current is null)
            throw new FlowValidationException("flow_agent_adoption_stale", "The reviewed Flow is unavailable.");
        if (current.Value.ScopeRef != owner || current.Value.Id != flow || current.Value.Governance.IsManaged
            || IsSystemManaged(current.Value.Metadata))
            throw UnsupportedAgentAdoption();
        return current;
    }

    private void DemandAgentAdoptionSupport()
    {
        if (agentReferences is null || !repository.SupportsAgentAdoption) throw UnsupportedAgentAdoption();
    }

    private static FlowValidationException UnsupportedAgentAdoption() =>
        new("flow_agent_adoption_unsupported", "This Flow does not support a conditional Agent publication.");

    private static bool IsExactOwnedAgent(FlowTargetReference target, ResourceScopeRef owner) =>
        target.Kind == FlowTargetKind.Agent && target.ScopeRef == owner && target.Namespace.HasValue
        && !string.IsNullOrWhiteSpace(target.Id) && target.ResourceUid is { } uid && uid != Guid.Empty
        && target.RevisionUid is { } revision && revision != Guid.Empty && !string.IsNullOrWhiteSpace(target.DefinitionHash)
        && long.TryParse(target.Version, CultureInfo.InvariantCulture, out var generation) && generation > 0
        && string.Equals(target.Version, generation.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private static FlowTargetReference AgentAdoptionIdentity(FlowTargetReference target) =>
        new(target.Kind, target.Id, target.Version, target.Namespace, target.ScopeRef, target.ResourceUid, target.RevisionUid, target.DefinitionHash);
}
