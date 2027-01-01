using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;

namespace Agentstration.Infrastructure.Flows;

public sealed class FlowAgentReferenceResolver(
    IResourceReferenceResolver references,
    IResourceAccessPolicyService accessPolicies,
    AgentManagementService agents,
    IAgentResourceQueries queries,
    IRequestContextScopeFactory requestScopes, IToolCatalog toolCatalog) : IFlowAgentReferenceResolver
{
    public async Task<FlowTargetReference> ResolvePublishedAdoptionAsync(ResourceScopeRef owner, FlowTargetReference target,
        Guid sourceRevisionUid, FlowAgentAdoptionOrigin origin, FlowAgentAdoptionRevisionStamps? stamps, CancellationToken ct)
    {
        if (target.ScopeRef != owner || target.Namespace is not { } ns)
            throw AdoptionReferenceUnavailable();
        if (origin == FlowAgentAdoptionOrigin.ToolSet)
            return await ResolveToolSetAdoptionAsync(owner, ns, target, sourceRevisionUid, stamps ?? throw AdoptionReferenceUnavailable(), ct);
        if (origin != FlowAgentAdoptionOrigin.ModelProfile) throw AdoptionReferenceUnavailable();

        var review = await agents.ReviewModelProfileAdoptionAsync(owner, ns, target.Id, ct);
        if (review.Status != AgentModelProfileAdoptionStatus.Unchanged || review.Evidence is not { } evidence
            || evidence.Agent.Uid != target.ResourceUid || evidence.SourceRevision.Uid != target.RevisionUid
            || evidence.Agent.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture) != target.Version
            || evidence.SourceDefinitionHash != target.DefinitionHash)
            throw AdoptionReferenceUnavailable();
        var revision = await agents.GetRevisionAsync(ns, target.Id, evidence.SourceRevision.Name, owner, ct);
        if (revision.Value.Uid != target.RevisionUid || revision.ETag != evidence.SourceRevision.ETag
            || revision.Value.ModelProfileAdoptionSource != sourceRevisionUid)
            throw AdoptionReferenceUnavailable();
        return WithAdoptionSchemas(target, revision.Value);
    }

    private async Task<FlowTargetReference> ResolveToolSetAdoptionAsync(ResourceScopeRef owner, ResourceNamespace ns,
        FlowTargetReference target, Guid sourceRevisionUid, FlowAgentAdoptionRevisionStamps stamps, CancellationToken ct)
    {
        if (await agents.GetAgentExactAsync(owner, ns, target.Id, ct) is not { } agent
            || agent.Value.Uid != target.ResourceUid || agent.ETag != stamps.AgentETag || agent.Value.Governance.IsManaged
            || agent.Value.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture) != target.Version)
            throw AdoptionReferenceUnavailable();
        var name = AgentRevision.NameFor(target.Id, agent.Value.Generation);
        var revision = await agents.GetRevisionAsync(ns, target.Id, name, owner, ct);
        if (revision.Value.Uid != target.RevisionUid || revision.ETag != stamps.RevisionETag || revision.Value.Governance.IsManaged
            || revision.Value.AgentUid != target.ResourceUid || revision.Value.AgentVersion != agent.Value.Generation || revision.Value.DefinitionHash != target.DefinitionHash
            || revision.Value.ToolSetAdoptionSource != sourceRevisionUid || revision.Value.ModelProfileAdoptionSource is not null)
            throw AdoptionReferenceUnavailable();
        return WithAdoptionSchemas(target, revision.Value);
    }

    private static FlowTargetReference WithAdoptionSchemas(FlowTargetReference target, AgentRevision revision) => target with
    {
        InputSchema = revision.Definition.InputSchema,
        OutputSchema = revision.Definition.OutputSchema,
        OutputContract = revision.Definition.OutputContract
    };

    public async Task ValidateAdoptionReplayAsync(ResourceScopeRef owner, FlowTargetReference target, CancellationToken ct)
    {
        if (target.ScopeRef != owner || target.Namespace is not { } ns
            || await agents.GetAgentExactAsync(owner, ns, target.Id, ct) is not { } agent
            || agent.Value.Uid != target.ResourceUid || agent.Value.Governance.IsManaged)
            throw AdoptionReferenceUnavailable();
    }

    private static FlowValidationException AdoptionReferenceUnavailable() =>
        new("flow_agent_adoption_stale", "The reviewed Agent adoption is unavailable.");

    public async Task<IReadOnlyList<FlowAgentConstraintTool>> GetConstraintToolsAsync(ResourceScopeRef owner, ResourceNamespace ns,
        FlowResourceReference authored, CancellationToken ct)
    {
        if (authored.ResourceId.StartsWith("${", StringComparison.Ordinal)) return [];
        var pinned = await ResolveAsync(owner, ns, new(FlowTargetKind.Agent, authored.ResourceId,
            authored.Version?.ToString(System.Globalization.CultureInfo.InvariantCulture), authored.Namespace, authored.ScopeRef), ct);
        if (authored.RevisionUid is { } revision && revision != pinned.RevisionUid)
            throw new FlowValidationException("agent_constraint_revision_required", "The pinned Agent revision could not be verified.");
        return await ConstraintToolsAsync(authored with
        {
            Version = long.Parse(pinned.Version!, System.Globalization.CultureInfo.InvariantCulture),
            Namespace = pinned.Namespace,
            ScopeRef = pinned.ScopeRef,
            RevisionUid = pinned.RevisionUid
        }, ct);
    }

    public async Task<IReadOnlyList<FlowAgentConstraint>> PinConstraintsAsync(FlowResourceReference agent,
        IReadOnlyList<FlowAgentConstraint> constraints, CancellationToken ct)
    {
        if (!constraints.Any(rule => rule is FlowToolCallsConstraint)) return constraints;
        var exposures = await ConstraintToolsAsync(agent, ct);
        return constraints.Select(constraint =>
        {
            if (constraint is not FlowToolCallsConstraint rule) return constraint;
            if (rule.ResolveExposure(exposures) is not { } selected)
                throw new FlowValidationException("agent_constraint_tool_unavailable",
                    $"Constraint '{rule.Id}' requires one available synchronous Tool exposure of the pinned Agent.");
            return rule with { Tool = selected.Id, ToolUid = selected.Uid, ToolGeneration = selected.Generation };
        }).ToArray();
    }

    private async Task<IReadOnlyList<FlowAgentConstraintTool>> ConstraintToolsAsync(FlowResourceReference agent, CancellationToken ct)
    {
        if (agent.Version is not { } generation || agent.ScopeRef is not { } scope || agent.RevisionUid is null)
            throw new FlowValidationException("agent_constraint_revision_required", "Agent constraints require an exact Agent revision.");
        StoredResource<AgentRevision> revision;
        using (requestScopes.PushSystem())
            revision = await agents.EnsureExecutionRevisionAsync(agent.Namespace ?? default, agent.ResourceId, scope, generation, ct);
        if (revision.Value.Uid != agent.RevisionUid)
            throw new FlowValidationException("agent_constraint_revision_required", "The pinned Agent revision could not be verified.");
        var definition = revision.Value.Definition;
        IReadOnlyCollection<IAgentTool> exposures;
        try
        {
            exposures = definition.ToolPins.Count > 0
                ? await toolCatalog.ResolveAsync(definition.ToolPins.Select(pin => new RuntimeToolReference(
                    ToolResourceIdentity.CatalogId(pin.Namespace, pin.Name), pin.Namespace, pin.ScopeRef, pin.Uid, pin.Generation)), ct)
                : await toolCatalog.ResolveAsync(definition.EffectiveToolNames, ct);
        }
        catch (ToolResolutionException)
        {
            throw new FlowValidationException("agent_constraint_tool_unavailable",
                "The pinned Agent revision has unavailable Tool exposures. Select a revision with available Tools.");
        }
        return exposures.Where(tool => tool.Uid.HasValue && tool.Generation.HasValue && !tool.RequiresApproval && tool.Execution?.Deferred != true)
            .Select(tool => new FlowAgentConstraintTool(tool.Id, tool.Name, tool.Uid!.Value, tool.Generation!.Value)).ToArray();
    }

    public async Task<JsonElement?> PreviewOutputSchemaAsync(ResourceScopeRef owner, ResourceNamespace ns,
        FlowResourceReference authored, CancellationToken ct)
    {
        var (agent, scope, generation) = await ResolveAuthorizedAsync(owner, ns, new(FlowTargetKind.Agent,
            authored.ResourceId, authored.Version?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            authored.Namespace, authored.ScopeRef), ct);

        // A draft can inspect an existing revision, but only publication may materialize one.
        AgentRevision? revision;
        using (requestScopes.PushSystem())
            revision = (await queries.FindRevisionAsync(agent.Uid, generation, ct))?.Value;
        if (revision is null && generation != agent.Generation)
            throw new FlowValidationException("agent_version_not_found", "The requested Agent generation has no immutable revision.");
        if (revision is not null && (revision.ScopeRef != scope || revision.AgentUid != agent.Uid || revision.AgentVersion != generation)
            || authored.ResourceUid is { } uid && uid != agent.Uid
            || authored.RevisionUid is { } revisionUid && revisionUid != revision?.Uid
            || authored.DefinitionHash is { } hash && hash != revision?.DefinitionHash)
            throw new FlowValidationException("agent_constraint_revision_required", "The pinned Agent revision could not be verified.");

        return revision is null
            ? agent.Definition.OutputSchema ?? agent.Definition.OutputContract?.Schema
            : revision.Definition.OutputSchema ?? revision.Definition.OutputContract?.Schema;
    }

    public Task<FlowTargetReference> ResolveAsync(ResourceScopeRef ownerScopeRef,
        ResourceNamespace ownerNamespace, FlowTargetReference reference, CancellationToken cancellationToken) =>
        ResolveAsync(ownerScopeRef, ownerNamespace, reference, existingRevisionOnly: false, cancellationToken);

    public Task<FlowTargetReference> ResolveCatalogPublicationAsync(ResourceScopeRef ownerScopeRef,
        ResourceNamespace ownerNamespace, FlowTargetReference reference, CancellationToken cancellationToken) =>
        ResolveAsync(ownerScopeRef, ownerNamespace, reference, existingRevisionOnly: true, cancellationToken);

    private async Task<FlowTargetReference> ResolveAsync(ResourceScopeRef ownerScopeRef, ResourceNamespace ownerNamespace,
        FlowTargetReference reference, bool existingRevisionOnly, CancellationToken cancellationToken)
    {
        var (agent, agentScopeRef, generation) = await ResolveAuthorizedAsync(ownerScopeRef, ownerNamespace, reference, cancellationToken, existingRevisionOnly);
        StoredResource<AgentRevision> revision;
        using (requestScopes.PushSystem())
            revision = existingRevisionOnly
                ? await FindCatalogRevisionAsync(agent, reference, generation, cancellationToken)
                : await agents.EnsureExecutionRevisionAsync(agent.Namespace, agent.Name, agentScopeRef, generation, cancellationToken);
        return reference with
        {
            Namespace = agent.Namespace,
            ScopeRef = agentScopeRef,
            Version = generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ResourceUid = agent.Uid,
            RevisionUid = revision.Value.Uid,
            DefinitionHash = revision.Value.DefinitionHash,
            InputSchema = revision.Value.Definition.InputSchema,
            OutputSchema = revision.Value.Definition.OutputSchema,
            OutputContract = revision.Value.Definition.OutputContract,
            AuthorizedToolIds = revision.Value.Definition.EffectiveToolNames,
            ToolCallPolicies = revision.Value.Definition.ToolCallPolicies
        };
    }

    private async Task<(AgentResource Agent, ResourceScopeRef Scope, long Generation)> ResolveAuthorizedAsync(
        ResourceScopeRef ownerScopeRef, ResourceNamespace ownerNamespace, FlowTargetReference reference, CancellationToken cancellationToken,
        bool existingRevisionOnly = false)
    {
        var resourceReference = new ResourceReference(reference.Id, reference.ScopeRef, reference.Namespace);
        StoredResource<AgentResource>? stored;
        try
        {
            stored = await references.ResolveAsync<AgentResource>(resourceReference, ownerNamespace,
                AgentResourceKinds.Agent, ownerScopeRef, cancellationToken);
        }
        catch (ResourceReferenceAmbiguousException exception)
        {
            throw new FlowValidationException("agent_reference_ambiguous", exception.Message);
        }
        catch (ResourceReferenceOutsideScopeException exception)
        {
            throw new FlowValidationException("agent_reference_outside_scope", exception.Message);
        }
        if (stored is null)
            throw new FlowValidationException("agent_resource_not_found", $"Agent '{reference.Id}' was not found.");
        var agentScopeRef = stored.Value.ScopeRef
            ?? throw new FlowValidationException("agent_scope_missing", $"Agent '{stored.Value.Address}' has no ownership scope.");
        if (agentScopeRef != ownerScopeRef)
        {
            var access = await accessPolicies.EvaluateAsync(new ResourceAccessIdentity(stored.Value.Uid,
                agentScopeRef, stored.Value.Namespace, AgentResourceKinds.Agent, stored.Value.Generation),
                ownerScopeRef, ResourceAccessAction.Use, cancellationToken);
            if (!access.Allowed)
                throw new FlowValidationException("agent_access_denied",
                    $"Agent '{stored.Value.Address}' does not authorize use from '{ownerScopeRef}' ({access.ReasonCode}).");
        }
        var generation = stored.Value.Generation;
        if ((existingRevisionOnly || !string.IsNullOrWhiteSpace(reference.Version))
            && (!long.TryParse(reference.Version, out generation) || generation < 1))
            throw new FlowValidationException("agent_version_invalid",
                $"Agent version '{reference.Version}' is not a positive generation number.");
        return (stored.Value, agentScopeRef, generation);
    }

    private async Task<StoredResource<AgentRevision>> FindCatalogRevisionAsync(
        AgentResource agent, FlowTargetReference reference, long generation, CancellationToken cancellationToken)
    {
        var stored = await queries.FindRevisionAsync(agent.Uid, generation, cancellationToken);
        if (stored is null || stored.Value.AgentUid != agent.Uid || stored.Value.AgentVersion != generation
            || stored.Value.ScopeRef != agent.ScopeRef || stored.Value.Namespace != agent.Namespace
            || reference.ResourceUid is { } uid && uid != agent.Uid
            || reference.RevisionUid is { } revisionUid && revisionUid != stored.Value.Uid
            || reference.DefinitionHash is { } hash && hash != stored.Value.DefinitionHash)
            throw new FlowValidationException("flow_catalog_target_unresolved", "The Flow publication requires the exact published Agent revision.");
        return stored;
    }
}
