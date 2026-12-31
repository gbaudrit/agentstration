using Agentstration.Agents;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;

namespace Agentstration.Agents;

public sealed class ResourceRuntimeAgentResolver(
    IResourceStore store,
    IAgentResourceQueries queries,
    IResourceAccessPolicyService accessPolicies,
    ICurrentRequestContext requestContext,
    IRequestContextScopeFactory requestScopes) : IRuntimeAgentResolver
{
    public async Task<ResolvedRuntimeAgent> ResolveLatestAsync(string resourceId, CancellationToken cancellationToken)
        => await ResolveLatestAsync(resourceId, ResourceNamespace.Default, cancellationToken);

    public async Task<ResolvedRuntimeAgent> ResolveLatestAsync(string resourceId, ResourceNamespace @namespace, CancellationToken cancellationToken)
    {
        var agent = await store.GetAsync<AgentResource>(new ResourceKey(AgentResourceKinds.Agent, resourceId, @namespace), cancellationToken)
            ?? throw new RuntimeAgentResolutionException("agent_not_found", $"Agent '{@namespace}/{resourceId}' was not found.");
        return await ResolveAsync(new RuntimeAgentReference(resourceId, agent.Value.Generation) { Namespace = @namespace }, cancellationToken);
    }

    public async Task<ResolvedRuntimeAgent> ResolveAsync(RuntimeAgentReference reference, CancellationToken cancellationToken)
    {
        using var tenantResolutionScope = requestContext.AccessMode == ControlPlaneAccessMode.TenantAdministration
            ? requestScopes.PushTenant(requestContext.Current.PrincipalId, requestContext.Current.TenantId)
            : null;
        var agent = reference.ScopeRef is { } scopeRef
            ? await store.GetExactAsync<AgentResource>(ScopedResourceAddress.Create(scopeRef, reference.Namespace,
                AgentResourceKinds.Agent, reference.ResourceId), cancellationToken)
            : await store.GetAsync<AgentResource>(new ResourceKey(AgentResourceKinds.Agent, reference.ResourceId, reference.Namespace), cancellationToken);
        agent = agent
            ?? throw new RuntimeAgentResolutionException("agent_not_found", $"Agent '{reference.Namespace}/{reference.ResourceId}' was not found.");
        if (reference.ResourceUid is { } resourceUid && agent.Value.Uid != resourceUid)
            throw new RuntimeAgentResolutionException("agent_reference_stale", "The Agent no longer matches the exact pinned identity.");
        StoredResource<AgentRevision>? revision;
        using (requestScopes.PushSystem())
            revision = await queries.FindRevisionAsync(agent.Value.Uid, reference.Version, cancellationToken);
        if (revision is null)
            throw new RuntimeAgentResolutionException("agent_version_not_found", $"Agent version '{reference.Version}' does not exist.");
        if (revision.Value.ScopeRef != agent.Value.ScopeRef || revision.Value.AgentUid != agent.Value.Uid)
            throw new RuntimeAgentResolutionException("agent_revision_scope_mismatch", "The Agent revision does not belong to the exact Agent ownership scope.");
        if (reference.RevisionUid is { } revisionUid && revision.Value.Uid != revisionUid
            || reference.DefinitionHash is { } definitionHash
                && !string.Equals(revision.Value.DefinitionHash, definitionHash, StringComparison.Ordinal))
            throw new RuntimeAgentResolutionException("agent_reference_stale", "The Agent revision no longer matches the exact pinned identity.");
        await ValidatePinnedDependenciesAsync(revision.Value.Definition, agent.Value.ScopeRef, cancellationToken);
        RuntimeDeploymentReference? deployment = null;
        if (reference.Deployment is { } requested)
        {
            var dataScope = requestContext.IsInitialized && requestContext.Current.WorkspaceId != Guid.Empty
                ? ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId) : CurrentConsumerScopeRef();
            if (requestContext.AccessMode != ControlPlaneAccessMode.System && dataScope != requested.ScopeRef)
                throw new RuntimeAgentResolutionException("agent_deployment_unavailable", "The deployment assignment is unavailable.");
            var stored = await store.GetExactAsync<AgentDeployment>(new(requested.ScopeRef, requested.Namespace, AgentResourceKinds.AgentDeployment, requested.Name), cancellationToken);
            var config = stored?.Value.Uid == requested.Uid ? stored.Value.Configurations.SingleOrDefault(value => value.Id == requested.ConfigurationId) : null;
            if (config is null || config.AgentUid != agent.Value.Uid || config.RevisionUid != revision.Value.Uid
                || config.RevisionOwner != revision.Value.ScopeRef || config.RevisionNamespace != revision.Value.Namespace
                || config.RevisionName != revision.Value.Name || config.DefinitionHash != revision.Value.DefinitionHash)
                throw new RuntimeAgentResolutionException("agent_deployment_unavailable", "The deployment assignment is unavailable.");
            deployment = requested with { Name = stored!.Value.Name, ScopeRef = stored.Value.ScopeRef!.Value };
        }
        var modelProfileNamespace = revision.Value.Definition.ModelProfileNamespace
            ?? (agent.Value.Generation == reference.Version
                ? agent.Value.Definition.ModelProfile.Resolve(agent.Value.Namespace, ModelResourceKinds.ModelProfile).Namespace
                : ResourceNamespace.Default);
        return new ResolvedRuntimeAgent(
            agent.Value.Uid,
            agent.Value.Metadata.Name,
            revision.Value.AgentVersion,
            string.Empty,
            revision.Value.Metadata.Name,
            revision.Value.Definition.RuntimeProfileName,
            revision.Value.Definition.ModelProfileName,
            RuntimeAgentDefinitionMapper.ToExecutable(revision.Value.Definition, modelProfileNamespace),
            true,
            "Ready",
            null)
        {
            AgentNamespace = reference.Namespace,
            AgentScopeRef = agent.Value.ScopeRef,
            RevisionUid = revision.Value.Uid,
            Deployment = deployment,
            DefinitionHash = revision.Value.DefinitionHash,
            RuntimeProfileNamespace = revision.Value.Definition.RuntimeProfileNamespace,
            ModelProfileNamespace = modelProfileNamespace,
            ModelProfileScopeRef = revision.Value.Definition.ModelProfilePin?.ScopeRef
        };
    }

    private async Task ValidatePinnedDependenciesAsync(ResolvedAgentDefinition definition,
        ResourceScopeRef? agentScope, CancellationToken cancellationToken)
    {
        if (definition.ModelProfilePin is { } model)
        {
            var profile = await ValidatePinAsync<ModelProfileResource>(model, cancellationToken);
            var consumerScopeRef = CurrentConsumerScopeRef();
            if (consumerScopeRef is { } consumer && consumer != model.ScopeRef)
            {
                var access = await accessPolicies.EvaluateAsync(new ResourceAccessIdentity(
                    profile.Value.Uid, model.ScopeRef, profile.Value.Namespace, ModelResourceKinds.ModelProfile,
                    profile.Value.Generation), consumer, ResourceAccessAction.Use, cancellationToken);
                if (!access.Allowed)
                    throw new RuntimeAgentResolutionException("agent_model_profile_unavailable",
                        "The pinned Model Profile is unavailable in the execution context.");
            }
        }
        if (definition.RuntimeProfilePin is { } runtime)
            await ValidatePinAsync<RuntimeProfileResource>(runtime, cancellationToken);
        foreach (var tool in definition.ToolPins)
            await ValidatePinAsync<ToolResource>(tool, cancellationToken);
        // Direct references use grants to the Agent owner. Published ToolSet members
        // are selected through the set, so account for each exact membership once.
        var inherited = definition.ToolPins.Where(pin => pin.ScopeRef != agentScope).ToList();
        foreach (var assignment in definition.ToolSetAssignments)
        {
            var current = (await store.ListAllAsync<ToolSetVersionResource>(ToolResourceKinds.ToolSetVersion, cancellationToken))
                .SingleOrDefault(value => value.Value.Uid == assignment.ToolSetUid);
            if (current is null
                || current.Value.ScopeRef != assignment.ToolSetScopeRef
                || current.Value.Generation != assignment.ToolSetGeneration
                || !string.Equals(current.Value.DefinitionHash, assignment.DefinitionHash, StringComparison.Ordinal))
                throw new RuntimeAgentResolutionException("agent_dependency_stale",
                    $"Pinned ToolSet '{assignment.ToolSetNamespace}/{assignment.ToolSetName}:{assignment.Version}' is stale.");

            if (inherited.Count == 0) continue;
            foreach (var member in current.Value.Members)
            {
                if (assignment.Members.Contains(ToolResourceIdentity.CatalogId(member.ToolNamespace, member.ToolName),
                    StringComparer.Ordinal))
                    inherited.Remove(new(member.ToolUid, member.ToolScopeRef, member.ToolNamespace,
                        ToolResourceKinds.Tool, member.ToolName, member.ToolGeneration));
            }
        }
        foreach (var tool in inherited)
        {
            if (agentScope is not { } owner || !(await accessPolicies.EvaluateAsync(
                new(tool.Uid, tool.ScopeRef, tool.Namespace, ToolResourceKinds.Tool, tool.Generation),
                owner, ResourceAccessAction.Use, cancellationToken)).Allowed)
                throw new RuntimeAgentResolutionException("agent_access_denied",
                    "A pinned Tool is unavailable to the Agent.");
        }
    }

    private async Task<StoredResource<T>> ValidatePinAsync<T>(ResolvedResourceDependency pin,
        CancellationToken cancellationToken)
        where T : Resource
    {
        var current = await store.GetExactAsync<T>(ScopedResourceAddress.Create(
            pin.ScopeRef, pin.Namespace, pin.Kind, pin.Name), cancellationToken);
        if (current is null || current.Value.Uid != pin.Uid || current.Value.Generation != pin.Generation)
            throw new RuntimeAgentResolutionException(
                pin.Kind == ModelResourceKinds.ModelProfile
                    ? "agent_model_profile_unavailable"
                    : "agent_dependency_stale",
                $"Pinned {pin.Kind} '{pin.Namespace}/{pin.Name}' is unavailable in the execution context or no longer matches its published identity.");
        return current;
    }

    private ResourceScopeRef? CurrentConsumerScopeRef() => requestContext.AccessMode switch
    {
        ControlPlaneAccessMode.System or ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
        ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration =>
            ResourceScopeRef.Tenant(requestContext.Current.TenantId),
        ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId),
        _ => null
    };
}

public static class RuntimeAgentDefinitionMapper
{
    public static ExecutableAgentDefinition ToExecutable(ResolvedAgentDefinition definition, ResourceNamespace? modelProfileNamespace = null) => new()
    {
        AgentId = definition.AgentId,
        AgentKey = definition.AgentKey,
        DisplayName = definition.DisplayName,
        Description = definition.Description,
        AgentVersion = definition.AgentVersion,
        EffectiveInstructions = definition.EffectiveInstructions,
        InputSchema = definition.InputSchema,
        OutputSchema = definition.OutputSchema,
        OutputContract = definition.OutputContract,
        PublishedInputSchema = SchemaEvidence(definition, "$.inputSchema"),
        PublishedOutputSchema = SchemaEvidence(definition, "$.outputSchema"),
        ModelProfileName = definition.ModelProfileName,
        ModelProfileNamespace = modelProfileNamespace ?? definition.ModelProfileNamespace ?? ResourceNamespace.Default,
        RuntimeProfileName = definition.RuntimeProfileName,
        RuntimeProfileNamespace = definition.RuntimeProfileNamespace,
        EffectiveToolNames = definition.EffectiveToolNames,
        ToolCallPolicies = definition.ToolCallPolicies,
        ToolReferences = definition.ToolPins.Select(value => new RuntimeToolReference(
            ToolResourceIdentity.CatalogId(value.Namespace, value.Name), value.Namespace, value.ScopeRef,
            value.Uid, value.Generation)).ToArray(),
        MiddlewareIds = definition.MiddlewareIds,
        ContextProviderIds = definition.ContextProviderIds,
        KnowledgeRequirements = definition.Knowledge,
        HasPrivateStores = definition.PrivateStores.Count > 0,
        Capabilities = definition.Capabilities,
        Handler = definition.Handler,
        DefinitionHash = definition.DefinitionHash
    };

    private static Agentstration.Schemas.SchemaContractEvidence? SchemaEvidence(ResolvedAgentDefinition definition, string path)
    {
        var binding = definition.SchemaBindings.GetValueOrDefault(path);
        if (binding?.Source is not { ScopeRef: { } scope, Namespace: { } ns } source
            || binding.SchemaUid is not { } uid || binding.SchemaGeneration is not { } generation) return null;
        return new(source.Name, source.Version, scope, ns, uid, generation,
            binding.ParentDefinitionHash ?? binding.DefinitionHash, source.SchemaPath, binding.DefinitionHash);
    }
}
