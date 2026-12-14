using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.MicrosoftAgentFramework;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;
using Agentstration.Work;

namespace Agentstration.Infrastructure.Flows;

public sealed class WorkspaceFlowRunExecutionScope(
    IIdentityStore identities,
    Agentstration.Identity.Contracts.IAuthorizationService authorization,
    IPlatformAuthorizationService platformAuthorization,
    IRequestContextScopeFactory scopeFactory,
    IPersonalAccessTokenStore tokens,
    IScopedAuthorizationService scopedAuthorization,
    TimeProvider timeProvider, IPersonalAccessTokenExecutionAuthorizer? delegatedExecution = null) : IFlowRunExecutionScope, IWorkExecutionScopeAccessor
{
    private readonly AsyncLocal<FlowRunScope?> current = new();

    public FlowRunScope? Current => current.Value;

    public async ValueTask ValidatePromptCaptureAsync(FlowRunScope scope, CancellationToken cancellationToken)
    {
        const string permission = DiagnosticsPayloadAccess.CapturePrompt;
        if (scope.DelegatingCredentialId is { } credentialId)
        {
            if (delegatedExecution is null) throw new AuthorizationDeniedException(permission);
            _ = await delegatedExecution.RestoreAsync(credentialId, new(scope.PrincipalId, scope.TenantId, scope.WorkspaceId.Value),
                scope.AccessScopeRef, permission, cancellationToken);
        }
        else if (!await scopedAuthorization.HasPrincipalPermissionAsync(scope.PrincipalId, permission, scope.AccessScopeRef, cancellationToken))
            throw new AuthorizationDeniedException(permission);
    }

    public async ValueTask ValidateAsync(FlowRunScope scope, CancellationToken cancellationToken)
    {
        var principal = await identities.GetPrincipalAsync(scope.PrincipalId, cancellationToken);
        if (principal?.Status != PrincipalStatus.Active) throw Denied();
        if (scope.DelegatingCredentialId is { } credentialId)
        {
            if (scope.DelegatingPermission is { } permission)
            {
                if (delegatedExecution is null) throw Denied();
                try
                {
                    _ = await delegatedExecution.RestoreAsync(credentialId, new(scope.PrincipalId, scope.TenantId, scope.WorkspaceId.Value),
                        scope.AccessScopeRef, permission, cancellationToken);
                }
                catch (AuthorizationDeniedException) { throw Denied(); }
                return;
            }
            var token = (await tokens.GetCredentialAsync(credentialId, cancellationToken))?.Token;
            if (token is null || token.PrincipalId != scope.PrincipalId || token.WorkspaceId != scope.WorkspaceId.Value
                || token.Scope != scope.AccessScopeRef || scope.AccessScopeRef.Kind != ResourceScopeKind.Workspace
                || !await PersonalAccessTokenService.IsActiveAsync(tokens, scopedAuthorization, token, timeProvider.GetUtcNow(), cancellationToken) || !token.Permissions.Contains(AuthorizationPermissions.RunsExecute, StringComparer.Ordinal))
                throw Denied();
        }
        if (scope.AccessScopeRef.Kind == ResourceScopeKind.Instance)
        {
            if (!await platformAuthorization.IsPlatformAdministratorAsync(scope.PrincipalId, cancellationToken)) throw Denied();
            return;
        }
        var tenant = scope.TenantId == Guid.Empty ? null : await identities.GetTenantAsync(scope.TenantId, cancellationToken);
        if (tenant?.Status != TenantStatus.Active || scope.AccessScopeRef.TargetId != scope.TenantId && scope.AccessScopeRef.Kind == ResourceScopeKind.Tenant)
            throw Denied();
        if (scope.AccessScopeRef.Kind == ResourceScopeKind.Tenant)
        {
            if (await platformAuthorization.IsPlatformAdministratorAsync(scope.PrincipalId, cancellationToken)) return;
            var membership = await identities.FindMembershipAsync(scope.TenantId, scope.PrincipalId, cancellationToken);
            if (membership?.Status != MembershipStatus.Active || !await HasTenantPermissionAsync(scope, cancellationToken)) throw Denied();
            return;
        }
        var workspace = await identities.GetWorkspaceAsync(scope.TenantId, scope.WorkspaceId.Value, cancellationToken);
        if (workspace?.Status != WorkspaceStatus.Active || scope.AccessScopeRef != ResourceScopeRef.Workspace(scope.WorkspaceId.Value)) throw Denied();
        try { await authorization.EnsurePermissionAsync(new RequestContext(scope.PrincipalId, scope.TenantId, scope.WorkspaceId.Value), AuthorizationPermissions.RunsExecute, cancellationToken); }
        catch (AuthorizationDeniedException) { throw Denied(); }
    }

    public IDisposable Enter(FlowRunScope scope)
    {
        var previous = current.Value;
        current.Value = scope;
        var operational = new RequestContext(scope.PrincipalId, scope.TenantId, scope.WorkspaceId.Value);
        var requestScope = scope.AccessScopeRef.Kind switch
        {
            ResourceScopeKind.Instance => scopeFactory.PushInstance(operational),
            ResourceScopeKind.Tenant => scopeFactory.PushTenantAdministration(operational),
            ResourceScopeKind.Workspace => scopeFactory.Push(operational),
            _ => throw Denied()
        };
        return new ExecutionScopeLease(requestScope, () => current.Value = previous);
    }

    private async Task<bool> HasTenantPermissionAsync(FlowRunScope scope, CancellationToken cancellationToken)
    {
        var assignments = await identities.ListRoleAssignmentsAsync(scope.TenantId, scope.PrincipalId, cancellationToken);
        foreach (var assignment in assignments.Where(value => string.Equals(value.Scope, AuthorizationScopes.Tenant(scope.TenantId), StringComparison.Ordinal)))
        {
            var role = await identities.GetRoleDefinitionAsync(assignment.RoleDefinitionId, cancellationToken);
            if (role?.Permissions.Contains(AuthorizationPermissions.RunsExecute) == true) return true;
        }
        return false;
    }

    private static FlowValidationException Denied() =>
        new("flow_run_authorization_denied", "The Principal is no longer authorized to execute this Flow Run in its exact scope.");

    private sealed class ExecutionScopeLease(IDisposable requestScope, Action restore) : IDisposable
    {
        private IDisposable? activeRequestScope = requestScope;

        public void Dispose()
        {
            var active = Interlocked.Exchange(ref activeRequestScope, null);
            if (active is null) return;
            active.Dispose();
            restore();
        }
    }
}

public sealed class CurrentWorkExecutionScopeAccessor(ICurrentRequestContext requestContext) : IWorkExecutionScopeAccessor
{
    public FlowRunScope? Current => requestContext.AccessMode is ControlPlaneAccessMode.Workspace
        or ControlPlaneAccessMode.Instance
        or ControlPlaneAccessMode.TenantAdministration
        ? new FlowRunScope(requestContext.Current.TenantId, new WorkspaceId(requestContext.Current.WorkspaceId), requestContext.Current.PrincipalId)
        {
            DelegatingCredentialId = requestContext.Current.Restriction?.PersonalAccessTokenId,
            LogicalScopeRef = requestContext.AccessMode switch
            {
                ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
                ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(requestContext.Current.TenantId),
                _ => null
            }
        }
        : null;
}

public sealed class LocalFlowRunCancellationRegistry : IFlowRunCancellationRegistry
{
    private readonly ConcurrentDictionary<FlowRunKey, CancellationTokenSource> sources = new();

    public CancellationToken Register(FlowRunKey key, CancellationToken stoppingToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        if (!sources.TryAdd(key, source))
        {
            source.Dispose();
            return sources[key].Token;
        }
        return source.Token;
    }

    public bool Cancel(FlowRunKey key) => sources.TryGetValue(key, out var source) && TryCancel(source);

    public void Complete(FlowRunKey key)
    {
        if (sources.TryRemove(key, out var source)) source.Dispose();
    }

    private static bool TryCancel(CancellationTokenSource source)
    {
        try { source.Cancel(); return true; }
        catch (ObjectDisposedException) { return false; }
    }
}

public sealed class ManagementFlowResourceReferenceResolver(
    IResourceStore store,
    IFlowRepository flows,
    ToolSetService? toolSets = null,
    IEnumerable<IFlowScopeHierarchy>? scopeHierarchies = null) : IFlowResourceReferenceResolver
{
    public async Task<bool> ExistsAsync(string resourceId, ResourceNamespace? @namespace, CancellationToken cancellationToken) =>
        await store.GetAsync<AgentResource>(new ResourceKey(AgentResourceKinds.Agent, resourceId, @namespace ?? ResourceNamespace.Default), cancellationToken) is not null;

    public async Task<bool> ExistsExactAsync(ResourceScopeRef scopeRef, string resourceId,
        ResourceNamespace? @namespace, CancellationToken cancellationToken) =>
        await store.GetExactAsync<AgentResource>(ScopedResourceAddress.Create(scopeRef,
            @namespace ?? ResourceNamespace.Default, AgentResourceKinds.Agent, resourceId), cancellationToken) is not null;

    public async Task<ResolvedFlowCall?> ResolveFlowAsync(
        ResourceScopeRef ownerScopeRef,
        ResourceNamespace ownerNamespace,
        FlowCallReference reference,
        CancellationToken cancellationToken)
    {
        var id = reference.Resolve(ownerNamespace);
        var scopeRef = reference.ScopeRef ?? ownerScopeRef;
        var version = reference.Version;
        if (reference.VersionStrategy == FlowCallVersionStrategy.Active)
        {
            var current = await flows.GetExactAsync(scopeRef, id, cancellationToken);
            if (current is null || !current.Value.Enabled || current.Value.ActiveVersion is null) return null;
            version = current.Value.ActiveVersion;
        }
        else if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var published = await flows.GetVersionExactAsync(scopeRef, id, version, cancellationToken);
        return published is null
            ? null
            : new ResolvedFlowCall(
                id,
                published.Value.Version,
                published.Value.Graph?.ResolveInputSchema(),
                published.Value.Graph?.ResolveSingleSuccessOutputSchema(out _),
                published.Value.Graph?.GetOutputs())
            {
                ScopeRef = published.Value.ScopeRef,
                OutputMediaType = published.Value.Graph is { } graph ? FlowDataContracts.OutputMediaType(graph) : null
            };
    }

    public async Task<ResolvedFlowCall?> ResolveFlowAsync(
        WorkspaceId workspaceId,
        ResourceNamespace ownerNamespace,
        FlowCallReference reference,
        CancellationToken cancellationToken)
    {
        var id = reference.Resolve(ownerNamespace);
        var consumerScopeRef = ResourceScopeRef.Workspace(workspaceId.Value);
        var hierarchy = scopeHierarchies?.SingleOrDefault();
        var visibleScopes = hierarchy is null
            ? [consumerScopeRef]
            : await hierarchy.ListVisibleAsync(consumerScopeRef, cancellationToken);
        if (visibleScopes.Count == 0
            || visibleScopes[0] != consumerScopeRef
            || visibleScopes.Distinct().Count() != visibleScopes.Count)
        {
            throw new InvalidOperationException($"The visible Flow scope chain for '{consumerScopeRef}' is invalid.");
        }

        ResourceScopeRef? scopeRef = reference.ScopeRef;
        if (scopeRef is { } exactScopeRef)
        {
            if (!visibleScopes.Contains(exactScopeRef)) return null;
        }
        else
        {
            foreach (var visibleScope in visibleScopes)
            {
                if (await flows.GetExactAsync(visibleScope, id, cancellationToken) is null) continue;
                if (scopeRef is not null) return null;
                scopeRef = visibleScope;
            }
        }
        if (scopeRef is null) return null;

        var version = reference.Version;
        if (reference.VersionStrategy == FlowCallVersionStrategy.Active)
        {
            var current = await flows.GetExactAsync(scopeRef.Value, id, cancellationToken);
            if (current is null || !current.Value.Enabled || current.Value.ActiveVersion is null) return null;
            version = current.Value.ActiveVersion;
        }
        else if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var published = await flows.GetVersionExactAsync(scopeRef.Value, id, version, cancellationToken);
        return published is null
            ? null
            : new ResolvedFlowCall(
                id,
                published.Value.Version,
                published.Value.Graph?.ResolveInputSchema(),
                published.Value.Graph?.ResolveSingleSuccessOutputSchema(out _),
                published.Value.Graph?.GetOutputs())
            {
                ScopeRef = published.Value.ScopeRef,
                OutputMediaType = published.Value.Graph is { } graph ? FlowDataContracts.OutputMediaType(graph) : null
            };
    }

    public async Task<ResolvedFlowTool?> ResolveToolAsync(
        ResourceScopeRef ownerScopeRef,
        ResourceNamespace ownerNamespace,
        FlowToolReference reference,
        CancellationToken cancellationToken)
    {
        _ = ownerScopeRef;
        return await ResolveToolCoreAsync(ownerNamespace, reference, cancellationToken);
    }

    public async Task<ResolvedFlowTool?> ResolveToolAsync(
        WorkspaceId workspaceId,
        ResourceNamespace ownerNamespace,
        FlowToolReference reference,
        CancellationToken cancellationToken)
    {
        _ = workspaceId;
        return await ResolveToolCoreAsync(ownerNamespace, reference, cancellationToken);
    }

    private async Task<ResolvedFlowTool?> ResolveToolCoreAsync(
        ResourceNamespace ownerNamespace,
        FlowToolReference reference,
        CancellationToken cancellationToken)
    {
        var toolNamespace = reference.ResolveNamespace(ownerNamespace);
        var stored = reference.ScopeRef is { } scopeRef
            ? await store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(
                scopeRef, toolNamespace, ToolResourceKinds.Tool, reference.ResourceId), cancellationToken)
            : await store.GetAsync<ToolResource>(
                new ResourceKey(ToolResourceKinds.Tool, reference.ResourceId, toolNamespace),
                cancellationToken);
        if (stored is null || stored.Value.Definition.Schema is null) return null;
        var tool = stored.Value;
        return new ResolvedFlowTool(
            tool.Metadata.Name,
            tool.Metadata.Namespace,
            tool.Definition.Schema.Input.Clone(),
            tool.Definition.Schema.Output?.Clone(),
            tool.Definition.Enabled,
            tool.Definition.Discovery?.Available == true,
            tool.Definition.RequiresApproval);
    }

    public async Task<ResolvedFlowToolRoute?> ResolveToolRouteAsync(
        ResourceScopeRef ownerScopeRef,
        ResourceNamespace ownerNamespace,
        ToolRouteFlowStepDefinition step,
        CancellationToken cancellationToken)
    {
        _ = ownerScopeRef;
        return await ResolveToolRouteCoreAsync(ownerNamespace, step, cancellationToken);
    }

    public async Task<ResolvedFlowToolRoute?> ResolveToolRouteAsync(
        WorkspaceId workspaceId,
        ResourceNamespace ownerNamespace,
        ToolRouteFlowStepDefinition step,
        CancellationToken cancellationToken)
    {
        _ = workspaceId;
        return await ResolveToolRouteCoreAsync(ownerNamespace, step, cancellationToken);
    }

    private async Task<ResolvedFlowToolRoute?> ResolveToolRouteCoreAsync(
        ResourceNamespace ownerNamespace,
        ToolRouteFlowStepDefinition step,
        CancellationToken cancellationToken)
    {
        if (toolSets is null) return null;
        try
        {
            var toolSetNamespace = step.ToolSet.ResolveNamespace(ownerNamespace);
            var selected = step.ToolSet.ScopeRef is { } scopeRef
                ? await toolSets.ResolveRouteExactAsync(scopeRef, toolSetNamespace, step.ToolSet.ResourceId,
                    step.ToolSet.Version, step.Capability, step.Route, cancellationToken)
                : await toolSets.ResolveRouteAsync(toolSetNamespace, step.ToolSet.ResourceId,
                    step.ToolSet.Version, step.Capability, step.Route, cancellationToken);
            var member = selected.Member;
            return new ResolvedFlowToolRoute(
                new FlowToolReference(member.ToolName, member.ToolNamespace),
                selected.ToolSetName,
                selected.ToolSetNamespace,
                selected.ToolSetVersion,
                member.Capability,
                member.Route,
                member.ToolScopeRef,
                member.ToolUid,
                member.ToolGeneration,
                member.ProviderName,
                member.ProviderNamespace,
                member.ProviderScopeRef,
                member.ProviderUid,
                member.ProviderGeneration,
                member.InputSchema.Clone(),
                member.OutputSchema?.Clone(),
                member.RequiresApproval);
        }
        catch (ToolSetValidationException)
        {
            return null;
        }
    }

    public async Task<bool> CreatesFlowCycleAsync(
        WorkspaceId workspaceId,
        FlowId ownerFlowId,
        ResolvedFlowCall target,
        CancellationToken cancellationToken)
    {
        var pending = new Queue<(FlowId Id, string Version, ResourceScopeRef? ScopeRef)>();
        var visited = new HashSet<(FlowId Id, string Version, ResourceScopeRef? ScopeRef)>();
        pending.Enqueue((target.FlowId, target.Version, target.ScopeRef));
        while (pending.TryDequeue(out var current))
        {
            if (current.Id == ownerFlowId) return true;
            if (!visited.Add(current)) continue;
            var published = await flows.GetVersionExactAsync(
                current.ScopeRef ?? ResourceScopeRef.Workspace(workspaceId.Value),
                current.Id,
                current.Version,
                cancellationToken);
            if (published?.Value.Graph is null) continue;
            foreach (var reference in published.Value.Graph.Steps.Select(FlowReference).Where(reference => reference is not null))
            {
                var resolved = await ResolveFlowAsync(workspaceId, current.Id.Namespace, reference!, cancellationToken);
                if (resolved is not null) pending.Enqueue((resolved.FlowId, resolved.Version, resolved.ScopeRef));
            }
        }
        return false;
    }

    private static FlowCallReference? FlowReference(FlowStepDefinition step) => step switch
    {
        FlowCallStepDefinition call => call.Flow,
        RepeatFlowStepDefinition repeat => repeat.Flow,
        _ => null
    };
}

public sealed class ManagementFlowToolSetResolver(
    ToolSetService toolSets,
    ICurrentRequestContext requestContext,
    IRequestContextScopeFactory requestScopes) : IFlowToolSetResolver
{
    public async Task<ResolvedFlowToolRoute> ResolveAsync(
        WorkspaceId workspaceId,
        ResourceScopeRef ownerScopeRef,
        ResourceNamespace ownerNamespace,
        ToolRouteFlowStepDefinition step,
        CancellationToken cancellationToken)
    {
        _ = workspaceId;
        try
        {
            var toolSetNamespace = step.ToolSet.ResolveNamespace(ownerNamespace);
            var toolSetScopeRef = step.ToolSet.ScopeRef ?? ownerScopeRef;
            using var exactScope = toolSetScopeRef.Kind switch
            {
                ResourceScopeKind.Instance => requestScopes.PushInstance(requestContext.Current),
                ResourceScopeKind.Tenant when toolSetScopeRef.TargetId == requestContext.Current.TenantId =>
                    requestScopes.PushTenantAdministration(requestContext.Current),
                _ => null
            };
            var selected = await toolSets.ResolveRouteExactAsync(toolSetScopeRef,
                toolSetNamespace, step.ToolSet.ResourceId,
                step.ToolSet.Version, step.Capability, step.Route, cancellationToken);
            var member = selected.Member;
            return new ResolvedFlowToolRoute(
                new FlowToolReference(member.ToolName, member.ToolNamespace),
                selected.ToolSetName,
                selected.ToolSetNamespace,
                selected.ToolSetVersion,
                member.Capability,
                member.Route,
                member.ToolScopeRef,
                member.ToolUid,
                member.ToolGeneration,
                member.ProviderName,
                member.ProviderNamespace,
                member.ProviderScopeRef,
                member.ProviderUid,
                member.ProviderGeneration,
                member.InputSchema.Clone(),
                member.OutputSchema?.Clone(),
                member.RequiresApproval);
        }
        catch (ToolSetValidationException exception)
        {
            throw new FlowValidationException(exception.Code, exception.Message);
        }
    }
}

public sealed class ToolSetDeletionGuard(
    IResourceStore store,
    IFlowRepository flows,
    IRequestContextScopeFactory requestScopes) : IToolSetDeletionGuard
{
    public async Task ValidateDeleteAsync(
        ResourceScopeRef scopeRef,
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken)
    {
        if (scopeRef is not { Kind: ResourceScopeKind.Workspace, TargetId: { } targetId })
            throw new ToolSetValidationException("tool_set_scope_invalid", "A ToolSet requires a Workspace ownership scope.");
        using var requestScope = requestScopes.PushSystem();
        var agents = await store.ListAllAsync<AgentResource>(AgentResourceKinds.Agent, cancellationToken);
        if (agents.Any(stored => stored.Value.ScopeRef == scopeRef && stored.Value.Definition.ToolSets.Any(selection =>
                string.Equals(selection.ToolSet.Name, name, StringComparison.Ordinal)
                && (selection.ToolSet.Namespace ?? stored.Value.Namespace) == @namespace)))
            throw new ToolSetValidationException("tool_set_in_use_by_agent", $"ToolSet '{@namespace}/{name}' is assigned to an Agent.");

        var revisions = await store.ListAllAsync<AgentRevision>(AgentResourceKinds.AgentRevision, cancellationToken);
        if (revisions.Any(stored => stored.Value.ScopeRef == scopeRef && stored.Value.Definition.ToolSetAssignments.Any(assignment =>
                string.Equals(assignment.ToolSetName, name, StringComparison.Ordinal)
                && assignment.ToolSetNamespace == @namespace)))
            throw new ToolSetValidationException("tool_set_in_use_by_agent_revision", $"ToolSet '{@namespace}/{name}' is pinned by an Agent revision.");

        var exposures = await store.ListAllAsync<KnowledgeSourceToolExposureResource>(
            KnowledgeResourceKinds.KnowledgeSourceToolExposure, cancellationToken);
        if (exposures.Any(stored => stored.Value.ScopeRef == scopeRef
            && string.Equals(stored.Value.ToolSet.Name, name, StringComparison.Ordinal)
            && (stored.Value.ToolSet.Namespace ?? stored.Value.Namespace) == @namespace))
            throw new ToolSetValidationException("tool_set_in_use_by_knowledge_source", $"ToolSet '{@namespace}/{name}' exposes a KnowledgeSource.");

        var workspaceId = new WorkspaceId(targetId);
        for (var skip = 0; ; skip += 100)
        {
            var page = await flows.ListAsync(workspaceId, skip, 100, cancellationToken);
            foreach (var flow in page.Items)
            {
                if (References(flow.Value.Graph, flow.Value.Id.Namespace, @namespace, name))
                    throw new ToolSetValidationException("tool_set_in_use_by_flow", $"ToolSet '{@namespace}/{name}' is referenced by Flow '{flow.Value.Id}'.");
                foreach (var version in await flows.ListVersionsAsync(workspaceId, flow.Value.Id, cancellationToken))
                    if (References(version.Value.Graph, version.Value.FlowId.Namespace, @namespace, name))
                        throw new ToolSetValidationException("tool_set_in_use_by_flow", $"ToolSet '{@namespace}/{name}' is referenced by published Flow '{version.Value.FlowId}:{version.Value.Version}'.");
            }
            if (!page.HasMore) break;
        }
    }

    private static bool References(
        FlowGraphDefinition? graph,
        ResourceNamespace ownerNamespace,
        ResourceNamespace targetNamespace,
        string targetName) =>
        graph?.Steps.OfType<ToolRouteFlowStepDefinition>().Any(step =>
            string.Equals(step.ToolSet.ResourceId, targetName, StringComparison.Ordinal)
            && step.ToolSet.ResolveNamespace(ownerNamespace) == targetNamespace) == true;
}

public sealed class ManagedFlowToolExecutor(
    IResourceStore store,
    IToolExecutionPipeline pipeline,
    IRequestContextScopeFactory? requestScopes = null) : IFlowToolExecutor
{
    public async Task<FlowToolExecutionResult> ExecuteAsync(
        FlowToolExecutionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var toolNamespace = request.Tool.ResolveNamespace(request.OwnerFlowId.Namespace);
        var toolScope = request.Route?.ToolScopeRef ?? request.Tool.ScopeRef ?? request.DefinitionScopeRef;
        var stored = await GetForExecutionAsync<ToolResource>(ScopedResourceAddress.Create(
            toolScope, toolNamespace, ToolResourceKinds.Tool, request.Tool.ResourceId), request.Scope, cancellationToken);
        if (stored is null)
            throw Error("tool_not_found", $"Tool resource '{toolNamespace}/{request.Tool.ResourceId}' was not found.");

        var tool = stored.Value;
        if (request.Route is { } pinnedTool
            && (tool.Uid != pinnedTool.ToolUid || tool.Generation != pinnedTool.ToolGeneration))
            throw Error("tool_set_member_stale", $"Tool resource '{tool.Address}' no longer matches the published ToolSet member.");
        if (!tool.Definition.Enabled)
            throw Error("tool_disabled", $"Tool resource '{tool.Address}' is disabled.");
        if (tool.Definition.Discovery?.Available != true)
            throw Error("tool_unavailable", $"Tool resource '{tool.Address}' is no longer available from its provider.");
        if (tool.Definition.Execution.Mode == ToolExecutionMode.Deferred)
            throw Error("deferred_flow_step_unsupported", $"Tool resource '{tool.Address}' requires durable dispatch, which this Flow step does not support.");
        if (tool.Definition.RequiresApproval)
            throw Error("tool_approval_required", $"Tool resource '{tool.Address}' requires approval and cannot be invoked without an approval response.");
        var providerId = tool.Definition.Provider?.Name
            ?? throw Error("tool_mapping_invalid", $"Tool resource '{tool.Address}' has no ToolProvider mapping.");
        var providerNamespace = tool.Definition.Provider!.Namespace ?? tool.Metadata.Namespace;
        var providerScope = request.Route?.ProviderScopeRef ?? tool.Definition.Provider.ScopeRef ?? toolScope;
        var provider = await GetForExecutionAsync<ToolProviderResource>(ScopedResourceAddress.Create(
            providerScope, providerNamespace, ToolResourceKinds.ToolProvider, providerId), request.Scope, cancellationToken);
        if (provider is null)
            throw Error("tool_provider_not_found",
                $"ToolProvider resource '{providerNamespace}/{providerId}' was not found.");
        if (request.Route is { } pinnedProviderIdentity
            && (provider.Value.Uid != pinnedProviderIdentity.ProviderUid
                || provider.Value.Generation != pinnedProviderIdentity.ProviderGeneration))
            throw Error("tool_set_member_stale", $"ToolProvider resource '{provider.Value.Address}' no longer matches the published ToolSet member.");
        if (!provider.Value.Definition.Enabled)
            throw Error("tool_provider_disabled", $"ToolProvider resource '{provider.Value.Address}' is disabled.");
        var externalId = tool.Definition.ExternalId
            ?? throw Error("tool_mapping_invalid", $"Tool resource '{tool.Address}' has no external Tool identity.");
        var schema = tool.Definition.Schema?.Input
            ?? throw Error("tool_schema_missing", $"Tool resource '{tool.Address}' has no input schema.");
        var outputSchema = tool.Definition.Schema?.Output
            ?? throw Error("tool_contract_required", $"Tool '{tool.Address}' called directly by a Flow requires explicit input and output schemas.");
        var inputContract = Agentstration.Schemas.DataContracts.Declared(schema, $"tool:{tool.Address}/input");
        var businessOutputContract = Agentstration.Schemas.DataContracts.Declared(outputSchema, $"tool:{tool.Address}/structured-output");
        var invocationOutputSchema = ToolInvocationContracts.OutputSchema(outputSchema, provider.Value.Definition)!.Value;
        var outputContract = Agentstration.Schemas.DataContracts.Declared(invocationOutputSchema, $"tool:{tool.Address}/output");
        if (request.Tool.InputSchema is { } pinnedInput && !JsonElement.DeepEquals(pinnedInput, schema)
            || request.Tool.OutputSchema is { } pinnedOutput && !JsonElement.DeepEquals(pinnedOutput, invocationOutputSchema))
            throw Error("tool_contract_stale", "The Tool contract changed after this Flow was published. Publish a new Flow version.");
        if (request.Arguments.ValueKind != JsonValueKind.Object)
            throw Agentstration.Schemas.DataContracts.Failure("tool_arguments_object_required", "tool-input", inputContract!.Origin, "$", "json_object", "object", request.Arguments.ValueKind.ToString(), request.RunId, request.StepName);
        var effectiveArguments = Agentstration.Schemas.DataContracts.BindOutputParameter(request.Arguments, schema, businessOutputContract, "tool-input", request.RunId, request.StepName);
        try
        {
            Agentstration.Schemas.DataContracts.Validate(inputContract,
            effectiveArguments, "tool-input", request.RunId, request.StepName, value => Agentstration.Secrets.Abstractions.SecretInputs.IsReference(value, request.SecretInputs));
        }
        catch (Agentstration.Schemas.DataContractException exception)
        {
            var code = exception.Failure.Rule switch
            {
                "json_schema_instance_type" => "tool_argument_type_invalid",
                "json_schema_instance_required" => "tool_argument_required",
                "json_schema_instance_additional_property" => "tool_argument_unknown",
                _ => exception.Code
            };
            throw new FlowValidationException(code, exception.Message) { ContractFailure = exception.Failure };
        }

        var logicalCallId = $"flow:{request.RunId}:step:{request.StepName}";
        var invocationId = $"{logicalCallId}:attempt:{request.Attempt}";
        try
        {
            var result = await pipeline.ExecuteAsync(new ToolExecutionContext
            {
                OwnerKind = ToolExecutionOwnerKind.FlowRun,
                ToolCallId = logicalCallId,
                InvocationId = invocationId,
                ToolId = tool.Metadata.Name,
                ToolNamespace = tool.Metadata.Namespace,
                ToolScopeRef = tool.ScopeRef,
                ToolUid = tool.Uid,
                ToolGeneration = tool.Generation,
                ToolName = externalId,
                ToolProviderId = providerId,
                ToolProviderNamespace = tool.Definition.Provider!.Namespace ?? tool.Metadata.Namespace,
                ToolProviderScopeRef = provider.Value.ScopeRef,
                ToolProviderUid = provider.Value.Uid,
                ToolProviderGeneration = provider.Value.Generation,
                ExternalToolId = externalId,
                TenantId = request.Scope.TenantId,
                WorkspaceId = request.Scope.WorkspaceId,
                PrincipalId = request.Scope.PrincipalId,
                RunId = request.RunId,
                FlowStepId = request.StepName,
                ScopeRef = request.Scope.ScopeRef,
                PersistResponse = request.PersistToolResponses,
                CorrelationId = request.CorrelationId,
                SecretInputs = request.SecretInputs,
                TransientPayloads = request.TransientPayloads,
                HasSensitiveArguments = request.TransientPayloads || request.SecretInputs.Count > 0,
                PersistArguments = request.TransientPayloads || request.SecretInputs.Count > 0 ? false : request.PersistToolArguments,
                Arguments = effectiveArguments.Clone()
            }, cancellationToken);
            Agentstration.Schemas.DataContracts.Validate(outputContract, result ?? JsonSerializer.SerializeToElement<object?>(null), "tool-output", request.RunId, request.StepName);
            return new(
                result?.Clone(),
                tool.Metadata.Name,
                tool.Metadata.Namespace,
                tool.Uid,
                tool.Generation,
                providerId,
                providerNamespace,
                provider.Value.Definition.ProviderType.ToString(),
                externalId);
        }
        catch (ToolExecutionDeniedException exception)
        {
            throw Error(exception.Code, exception.Message, exception);
        }
        catch (ToolResolutionException exception)
        {
            throw Error(exception.Code, exception.Message, exception);
        }
        catch (Agentstration.Artifacts.Contracts.ArtifactValidationException exception)
        {
            throw Error(exception.Code, exception.Message, exception);
        }
        catch (ToolSetValidationException exception)
        {
            throw Error(exception.Code, $"{exception.Code}: {exception.Message}", exception);
        }
    }

    private async Task<StoredResource<T>?> GetForExecutionAsync<T>(
        ScopedResourceAddress address,
        FlowRunScope runScope,
        CancellationToken cancellationToken) where T : Resource
    {
        using var exactScope = ExactResolutionScope(address.ScopeRef, runScope);
        return await store.GetExactAsync<T>(address, cancellationToken);
    }

    private IDisposable? ExactResolutionScope(ResourceScopeRef resourceScope, FlowRunScope runScope)
    {
        if (requestScopes is null || resourceScope.Kind == ResourceScopeKind.Workspace) return null;
        var operational = new RequestContext(runScope.PrincipalId, runScope.TenantId, runScope.WorkspaceId.Value);
        return resourceScope.Kind switch
        {
            ResourceScopeKind.Instance => requestScopes.PushInstance(operational),
            ResourceScopeKind.Tenant when resourceScope.TargetId == runScope.TenantId =>
                requestScopes.PushTenantAdministration(operational),
            _ => null
        };
    }

    private static void ValidateArguments(JsonElement arguments, JsonElement schema)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw Error("tool_arguments_object_required", "Tool arguments must be a JSON object.");
        if (schema.ValueKind != JsonValueKind.Object)
            throw Error("tool_input_schema_invalid", "The Tool input schema must be a JSON object schema.");

        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            foreach (var item in required.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String))
                if (!arguments.TryGetProperty(item.GetString()!, out _))
                    throw Error("tool_argument_required", $"Tool argument '{item.GetString()}' is required.");

        if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object) return;
        var schemas = properties.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        foreach (var argument in arguments.EnumerateObject())
        {
            if (!schemas.TryGetValue(argument.Name, out var propertySchema))
                throw Error("tool_argument_unknown", $"Tool argument '{argument.Name}' is not declared by the Tool schema.");
            if (!propertySchema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) continue;
            var valid = type.GetString() switch
            {
                "string" => argument.Value.ValueKind == JsonValueKind.String,
                "number" => argument.Value.ValueKind == JsonValueKind.Number,
                "integer" => argument.Value.ValueKind == JsonValueKind.Number && argument.Value.TryGetInt64(out _),
                "boolean" => argument.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "object" => argument.Value.ValueKind == JsonValueKind.Object,
                "array" => argument.Value.ValueKind == JsonValueKind.Array,
                "null" => argument.Value.ValueKind == JsonValueKind.Null,
                _ => true
            };
            if (!valid)
                throw Error("tool_argument_type_invalid", $"Tool argument '{argument.Name}' does not match schema type '{type.GetString()}'.");
        }
    }

    private static FlowValidationException Error(string code, string message, Exception? exception = null) =>
        new(code, exception is null ? message : $"{message} ({exception.GetType().Name})");
}
