using System.Globalization;
using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public sealed record PackWorkflowSource(ResourceScopeRef Owner, FlowId Flow, Guid Uid, string DefinitionETag,
    FlowPackVariantPublication Publication, string SuccessorVersion);

public sealed record PackWorkflowAgentSuccessor(FlowTargetReference Previous, FlowTargetReference Successor);

public sealed record PackWorkflowChildSuccessor(FlowId Flow, Guid Uid, string PreviousVersion, string PreviousETag,
    string SuccessorVersion, string SuccessorETag);

public sealed partial class FlowService
{
    public async Task<StoredFlowVersion> QualifyPackWorkflowSuccessorAsync(PackWorkflowSource source,
        IReadOnlyList<PackWorkflowAgentSuccessor> agents, IReadOnlyList<PackWorkflowChildSuccessor> children,
        CancellationToken cancellationToken)
    {
        var (definition, predecessor) = await ReadPackVariantSourceAsync(source, cancellationToken);
        var graph = predecessor.Value.Graph ?? throw Changed();
        var steps = new List<FlowStepDefinition>(graph.Steps.Count);
        var usedAgents = new HashSet<PackWorkflowAgentSuccessor>();
        var usedFlows = new HashSet<PackWorkflowChildSuccessor>();
        foreach (var step in graph.Steps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (step is AgentFlowStepDefinition agent && agents.SingleOrDefault(item => item.Previous.ResourceUid == agent.Agent.ResourceUid) is { } agentChange)
            {
                usedAgents.Add(agentChange);
                steps.Add(await QualifyAgentAsync(agent, agentChange));
            }
            else if (step is FlowCallStepDefinition call && children.SingleOrDefault(item => item.Flow == call.Flow.Resolve(source.Flow.Namespace)) is { } childChange)
            {
                usedFlows.Add(childChange);
                steps.Add(await QualifyChildAsync(call, childChange));
            }
            else steps.Add(step);
        }
        if (usedAgents.Count != agents.Count || usedFlows.Count != children.Count || usedAgents.Count + usedFlows.Count == 0)
            throw Changed();

        graph = graph with { Steps = steps };
        var desired = predecessor.Value with
        {
            Version = source.SuccessorVersion,
            Graph = graph,
            DefinitionHash = FlowDefinitionHash.Compute(graph),
            PublishedAt = timeProvider.GetUtcNow(),
            PackVariantPublication = source.Publication
        };
        FlowValidator.ValidateVersion(desired);
        foreach (var guard in activationGuards ?? []) await guard.ValidateActivationAsync(source.Owner, desired, cancellationToken);
        if (await repository.GetVersionExactAsync(source.Owner, source.Flow, source.SuccessorVersion, cancellationToken) is { } existing)
            return VerifyExisting(existing);
        if (definition.ETag != source.DefinitionETag || definition.Value.ActiveVersion != source.Publication.SourceVersion)
            throw Changed();
        try { return await repository.CreateVersionAsync(desired, cancellationToken); }
        catch (FlowConcurrencyException)
        {
            return await repository.GetVersionExactAsync(source.Owner, source.Flow, source.SuccessorVersion, cancellationToken) is { } replay
                ? VerifyExisting(replay) : throw Changed();
        }

        StoredFlowVersion VerifyExisting(StoredFlowVersion current) => current.Value.PackVariantPublication == source.Publication
            && current.Value.ResourceUid == source.Uid && current.Value.DefinitionHash == desired.DefinitionHash
            ? current : throw Changed();

        async Task<AgentFlowStepDefinition> QualifyAgentAsync(AgentFlowStepDefinition step, PackWorkflowAgentSuccessor change)
        {
            var old = step.Agent;
            var previous = change.Previous;
            var successor = change.Successor;
            if (agentReferences is null || step.ModelProfileOverride is not null || old.ResourceId != previous.Id || old.ResourceId != successor.Id
                || old.Version?.ToString(CultureInfo.InvariantCulture) != previous.Version || old.ResourceUid != previous.ResourceUid
                || old.ScopeRef != source.Owner || old.ScopeRef != previous.ScopeRef || old.ScopeRef != successor.ScopeRef
                || old.Namespace != previous.Namespace || old.Namespace != successor.Namespace || old.ResourceUid != successor.ResourceUid
                || old.RevisionUid != previous.RevisionUid || old.DefinitionHash != previous.DefinitionHash
                || successor.RevisionUid is null || !long.TryParse(successor.Version, CultureInfo.InvariantCulture, out var version))
                throw Changed();
            var exact = await agentReferences.ResolveAsync(source.Owner, source.Flow.Namespace, successor, cancellationToken);
            if (exact.RevisionUid != successor.RevisionUid || exact.ResourceUid != successor.ResourceUid || exact.DefinitionHash != successor.DefinitionHash
                || exact.ScopeRef != old.ScopeRef || exact.Namespace != old.Namespace || exact.Version != successor.Version
                || !SameJson(old.InputSchema, exact.InputSchema) || !SameJson(old.OutputSchema, exact.OutputSchema)
                || !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(old.OutputContract, JsonOptions),
                    JsonSerializer.SerializeToElement(exact.OutputContract, JsonOptions)))
                throw Changed();
            var pin = old with { Version = version, RevisionUid = exact.RevisionUid, DefinitionHash = exact.DefinitionHash };
            var constraints = step.Constraints is { Count: > 0 }
                ? await agentReferences.PinConstraintsAsync(pin, step.Constraints, cancellationToken) : step.Constraints;
            return step with { Agent = pin, Constraints = constraints };
        }

        async Task<FlowCallStepDefinition> QualifyChildAsync(FlowCallStepDefinition step, PackWorkflowChildSuccessor change)
        {
            var old = step.Flow;
            if (old.Resolve(source.Flow.Namespace) != change.Flow || (old.ScopeRef ?? source.Owner) != source.Owner || old.Version != change.PreviousVersion
                || old.VersionStrategy != FlowCallVersionStrategy.Exact || old.ResourceUid is { } priorUid && priorUid != change.Uid)
                throw Changed();
            var previous = await repository.GetVersionExactAsync(source.Owner, change.Flow, change.PreviousVersion, cancellationToken);
            var next = await repository.GetVersionExactAsync(source.Owner, change.Flow, change.SuccessorVersion, cancellationToken);
            if (previous?.ETag != change.PreviousETag || previous.Value.ResourceUid != change.Uid
                || old.DefinitionHash is { } priorHash && priorHash != previous.Value.DefinitionHash
                || next?.ETag != change.SuccessorETag || next.Value.ResourceUid != change.Uid
                || next.Value.PackVariantPublication?.ApplicationId != source.Publication.ApplicationId
                || next.Value.PackVariantPublication.SourceETag != previous.ETag || previous.Value.Graph is not { } oldGraph
                || next.Value.Graph is not { } newGraph || !SameJson(oldGraph.ResolveInputSchema(), newGraph.ResolveInputSchema())
                || !SameJson(oldGraph.OutputSchema, newGraph.OutputSchema) || FlowDataContracts.OutputMediaType(oldGraph) != FlowDataContracts.OutputMediaType(newGraph))
                throw Changed();
            return step with
            {
                Flow = old with
                {
                    ScopeRef = source.Owner,
                    ResourceUid = change.Uid,
                    Version = change.SuccessorVersion,
                    DefinitionHash = next.Value.DefinitionHash
                }
            };
        }
    }

    public async Task<StoredFlow> ActivatePackWorkflowSuccessorAsync(PackWorkflowSource source, string successorETag, CancellationToken cancellationToken)
    {
        var (definition, _) = await ReadPackVariantSourceAsync(source, cancellationToken);
        var next = await repository.GetVersionExactAsync(source.Owner, source.Flow, source.SuccessorVersion, cancellationToken);
        if (next?.ETag != successorETag || next.Value.ResourceUid != source.Uid || next.Value.PackVariantPublication != source.Publication)
            throw Changed();
        if (definition.Value.ActiveVersion == source.SuccessorVersion && definition.Value.Version == source.SuccessorVersion
            && definition.Value.Graph is { } active && FlowDefinitionHash.Compute(active) == next.Value.DefinitionHash)
            return definition;
        if (definition.ETag != source.DefinitionETag || definition.Value.ActiveVersion != source.Publication.SourceVersion)
            throw Changed();
        foreach (var guard in activationGuards ?? []) await guard.ValidateActivationAsync(source.Owner, next.Value, cancellationToken);
        var updated = definition.Value with
        {
            Version = source.SuccessorVersion,
            ActiveVersion = source.SuccessorVersion,
            Definition = next.Value.Definition,
            Graph = next.Value.Graph,
            UpdatedAt = timeProvider.GetUtcNow()
        };
        FlowValidator.Validate(updated);
        var stored = await repository.UpdateAsync(updated, source.DefinitionETag, cancellationToken);
        await AuditReconciliationAsync(updated.Governance, cancellationToken);
        return stored;
    }

    private async Task<(StoredFlow Definition, StoredFlowVersion Publication)> ReadPackVariantSourceAsync(PackWorkflowSource source,
        CancellationToken cancellationToken)
    {
        var flow = await repository.GetExactAsync(source.Owner, source.Flow, cancellationToken);
        if (source.Owner.Kind != ResourceScopeKind.Workspace || source.Publication.ApplicationId == Guid.Empty
            || string.IsNullOrWhiteSpace(source.Publication.ActionKey) || source.Publication.SourceVersion == source.SuccessorVersion
            || flow?.Value.Uid != source.Uid || IsSystemManaged(flow.Value.Metadata)
            || flow.Value.Governance.ManagedBy?.Kind != ResourceManagementAuthorityKind.PackInstallation
            || effectiveGovernanceContext.GetBootstrapApplication(FlowAddress(flow.Value))?.ApplicationId != source.Publication.ApplicationId)
            throw Changed();
        await EnsureManagerAsync(flow.Value, cancellationToken);
        var publication = await repository.GetVersionExactAsync(source.Owner, source.Flow, source.Publication.SourceVersion, cancellationToken);
        if (publication?.ETag != source.Publication.SourceETag || publication.Value.ResourceUid != source.Uid
            || publication.Value.Governance != flow.Value.Governance)
            throw Changed();
        return (flow, publication);
    }

    private static bool SameJson(JsonElement? left, JsonElement? right) => left is { } a && right is { } b
        ? JsonElement.DeepEquals(a, b) : left is null && right is null;

    private static FlowConcurrencyException Changed() => new("The approved Workflow successor evidence changed.");
}
