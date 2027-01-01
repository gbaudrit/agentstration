using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Agents;

public sealed partial class AgentManagementService
{
    public Task<AgentModelProfileAdoptionResult> PublishPackModelProfileSuccessorAsync(Guid actionId, Guid applicationId,
        AgentAdoptionResourceVersion expectedAgent, AgentAdoptionResourceVersion expectedRevision,
        AgentAdoptionResourceVersion previousProfile, AgentAdoptionResourceVersion successorProfile, CancellationToken cancellationToken,
        bool observeOnly = false)
    {
        if (actionId == Guid.Empty || applicationId == Guid.Empty || store is not IAgentModelProfileAdoptionStore adoptionStore
            || expectedAgent.Kind != AgentResourceKinds.Agent || expectedAgent.Scope.Kind != ResourceScopeKind.Workspace)
            return Task.FromResult(new AgentModelProfileAdoptionResult(AgentModelProfileAdoptionStatus.Unsupported, "pack-agent-successor-unavailable"));

        return InAgentOwnerAsync(expectedAgent.Scope, async token =>
        {
            var agent = await store.GetExactAsync<AgentResource>(expectedAgent.Address, token);
            var authority = packGovernance?.CurrentFor(expectedAgent.Address);
            if (agent?.Value.Uid != expectedAgent.Uid || authority?.ManagedBy is not { Kind: ResourceManagementAuthorityKind.PackInstallation } manager
                || agent.Value.Governance.ManagedBy != manager || authority.Origin != agent.Value.Governance.Origin
                || packGovernance?.GetBootstrapApplication(expectedAgent.Address)?.ApplicationId != applicationId)
                return new(AgentModelProfileAdoptionStatus.Denied, "pack-agent-authority-required");

            var change = new AgentPackModelProfileSwitch(applicationId, previousProfile);
            if (await adoptionStore.FindReceiptAsync(expectedAgent.Scope, actionId, token) is { } existing)
                return existing.Evidence.Agent == expectedAgent && existing.Evidence.SourceRevision == expectedRevision
                    && existing.Evidence.ProposedProfile == successorProfile && existing.Evidence.PackSwitch == change
                    ? existing.Result : Changed();
            if (observeOnly) return Changed();

            if (AdoptionStamp(agent) != expectedAgent || agent.Value.Generation == long.MaxValue)
                return Changed();
            var source = await ReadAdoptionSourceAsync(agent.Value, expectedAgent.Scope, token);
            if (source is null || AdoptionStamp(source) != expectedRevision || source.Value.Definition.ModelProfilePin is not { } pinned
                || FindAdoptionPublicationSpec(agent.Value, source.Value) is not { } specification)
                return Changed();
            var dependencies = await ReadAdoptionOtherDependenciesAsync(source.Value.Definition, expectedAgent.Scope, token);
            if (dependencies is null) return Changed();

            var evidence = new AgentModelProfileAdoptionEvidence(expectedAgent, expectedRevision, source.Value.DefinitionHash,
                pinned, successorProfile, dependencies.Versions)
            {
                OtherDependencyUseProofs = dependencies.UseProofs,
                PackSwitch = change
            };
            if (!evidence.MatchesProfileSelection()) return Changed();
            var nextGeneration = checked(agent.Value.Generation + 1);
            var modelReference = new ResourceReference(successorProfile.Name, successorProfile.Scope, successorProfile.Namespace);
            var nextAgent = agent.Value with
            {
                Definition = agent.Value.Definition with { ModelProfile = modelReference },
                Generation = nextGeneration,
                ETag = null
            };
            var compiled = CompileAdoptionRevision(nextAgent, source.Value.Definition, specification, evidence.AdoptedPin);
            var revisionName = AgentRevision.NameFor(agent.Value.Name, nextGeneration);
            var address = expectedRevision.Address with { Name = revisionName };
            if (await GetRevisionInternalAsync(address, token) is not null)
                revisionName = AgentRevision.NameFor(agent.Value.Name, nextGeneration, agent.Value.Uid);
            var nextRevision = source.Value with
            {
                Uid = Guid.Empty,
                ETag = null,
                Metadata = source.Value.Metadata with { Name = revisionName },
                AgentVersion = nextGeneration,
                DefinitionHash = compiled.DefinitionHash,
                CreatedAt = timeProvider.GetUtcNow(),
                ModelProfileAdoptionSource = source.Value.Uid,
                ToolSetAdoptionSource = null
            };
            var committed = await adoptionStore.CommitAsync(new(actionId, evidence, nextAgent, nextRevision), token);
            if (committed.FirstCommit && committed.Receipt.Result.Publication is { } publication)
                await eventBus.PublishAsync(new AgentUpdated(publication.Agent.Uid, publication.Agent.Name,
                    publication.Agent.Generation, timeProvider.GetUtcNow()), token);
            return committed.Receipt.Result;
        }, cancellationToken);

        static AgentModelProfileAdoptionResult Changed() => new(AgentModelProfileAdoptionStatus.Conflict, "pack-agent-successor-evidence-changed");
    }
}
