using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

public sealed class ToolGovernanceAuditReader(
    IRuntimeRunStore runtimeRuns,
    IFlowRepository flowRuns,
    ICurrentRequestContext requestContext,
    IRuntimeRunExecutionScope runtimeExecutionScope,
    IScopedAuthorizationService authorization,
    ToolResponseCaptures? captures = null) : IToolGovernanceAuditReader
{
    public static ScopedPermissionDefinition ListTraces { get; } = new("observability-traces/list",
        [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace], AuthorizationPermissions.RunsRead);

    public static ScopedPermissionDefinition ReadPayload { get; } = new(DiagnosticsPayloadAccess.Permission,
        [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace],
        AuthorizationPermissions.AuthorizationRead, AllowLegacyTokenGrant: false);

    public static ScopedPermissionDefinition CapturePrompt { get; } = new(DiagnosticsPayloadAccess.CapturePrompt,
        [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace],
        AuthorizationPermissions.AuthorizationRead, AllowLegacyTokenGrant: false);

    public async Task<ToolResponseCapture?> GetResponseAsync(ToolGovernanceAuditQuery query, CancellationToken cancellationToken = default)
    {
        Validate(query);
        if (query.ToolCallId is not { Length: > 0 and <= 1024 } || query.InvocationId is not { Length: > 0 and <= 1024 })
            throw new ToolGovernanceAuditValidationException("tool_call_required", "A Tool call and invocation are required.");
        query = await AuthorizeCaptureAsync(query, cancellationToken);
        return captures is null ? null : await captures.ReadAsync(query, cancellationToken);
    }

    public Task<ToolResponseCapture?> GetModelInputAsync(ToolGovernanceAuditQuery query, Guid modelCallId,
        CancellationToken cancellationToken = default) =>
        ReadModelCaptureAsync(query, modelCallId, prompt: false, cancellationToken);

    public Task<ToolResponseCapture?> GetModelPromptAsync(ToolGovernanceAuditQuery query, Guid modelCallId,
        CancellationToken cancellationToken = default) =>
        ReadModelCaptureAsync(query, modelCallId, prompt: true, cancellationToken);

    private async Task<ToolResponseCapture?> ReadModelCaptureAsync(ToolGovernanceAuditQuery query, Guid modelCallId,
        bool prompt, CancellationToken cancellationToken)
    {
        Validate(query);
        if (modelCallId == Guid.Empty)
            throw new ToolGovernanceAuditValidationException("model_call_required", "A model call is required.");
        query = await AuthorizeCaptureAsync(query, cancellationToken, prompt);
        if (captures is null) return null;
        return prompt ? await captures.ReadModelPromptAsync(query, modelCallId, cancellationToken)
            : await captures.ReadModelInputAsync(query, modelCallId, cancellationToken);
    }

    private async Task<ToolGovernanceAuditQuery> AuthorizeCaptureAsync(ToolGovernanceAuditQuery query, CancellationToken cancellationToken, bool prompt = false)
    {
        var (logicalScope, physicalScope) = ResolveScope(query);
        var permissions = await authorization.ListEffectiveAsync(logicalScope, cancellationToken);
        if (!permissions.Contains(ListTraces.Name, StringComparer.Ordinal))
            throw new AuthorizationDeniedException(ListTraces.Name);
        if (!permissions.Contains(ReadPayload.Name, StringComparer.Ordinal))
            throw new AuthorizationDeniedException(ReadPayload.Name);
        query = query with { ScopeRef = physicalScope };
        var logicalOverride = physicalScope == logicalScope ? (ResourceScopeRef?)null : logicalScope;
        if (query.OwnerKind == ToolExecutionOwnerKind.FlowRun)
        {
            var scope = FlowScope(query.ScopeRef) with { LogicalScopeRef = logicalOverride };
            if (await flowRuns.GetRunAsync(scope, query.RunId, cancellationToken) is null)
                throw new ToolGovernanceAuditRunNotFoundException(query.RunId);
        }
        else
        {
            var scope = RuntimeScope(query.ScopeRef) with { LogicalScopeRef = logicalOverride };
            if (prompt)
            {
                try { await runtimeExecutionScope.ValidateReadAsync(scope, cancellationToken); }
                catch (RuntimeRunValidationException) { throw new ToolGovernanceAuditRunNotFoundException(query.RunId); }
            }
            var stored = await runtimeRuns.GetScopeExactAsync(query.ScopeRef, query.RunId, cancellationToken);
            if (stored is null) throw new ToolGovernanceAuditRunNotFoundException(query.RunId);
            var storedScope = stored with { DelegatingCredentialId = null, PrincipalId = prompt ? scope.PrincipalId : stored.PrincipalId };
            if (storedScope != scope)
                throw new ToolGovernanceAuditRunNotFoundException(query.RunId);
        }
        return query;
    }

    public async Task<ToolGovernanceAuditPage> ListAsync(
        ToolGovernanceAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        Validate(query);
        var (logicalScope, physicalScope) = ResolveScope(query);
        var permissions = await authorization.ListEffectiveAsync(logicalScope, cancellationToken);
        if (!permissions.Contains(ListTraces.Name, StringComparer.Ordinal))
            throw new AuthorizationDeniedException(ListTraces.Name);
        var includeArguments = permissions.Contains(ReadPayload.Name, StringComparer.Ordinal);
        var records = query.OwnerKind switch
        {
            ToolExecutionOwnerKind.RuntimeRun => await RuntimeRecordsAsync(query with { ScopeRef = physicalScope }, logicalScope, cancellationToken),
            ToolExecutionOwnerKind.FlowRun => await FlowRecordsAsync(query with { ScopeRef = physicalScope }, logicalScope, cancellationToken),
            _ => throw new ToolGovernanceAuditValidationException(
                "invalid_owner_kind",
                "Tool governance audit supports RuntimeRun and FlowRun owners.")
        };
        var filtered = records.Where(record => Matches(record, query)).Take(query.Limit + 1).ToArray();
        var hasMore = filtered.Length > query.Limit;
        var items = filtered.Take(query.Limit).Select(record => includeArguments ? record : record with { Arguments = null }).ToArray();
        return new ToolGovernanceAuditPage(items, hasMore ? items[^1].Sequence : null);
    }

    private (ResourceScopeRef Logical, ResourceScopeRef Physical) ResolveScope(ToolGovernanceAuditQuery query)
    {
        var current = requestContext.Current;
        var logical = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(current.TenantId),
            _ => ResourceScopeRef.Workspace(current.WorkspaceId)
        };
        var physical = current.WorkspaceId == Guid.Empty ? logical : ResourceScopeRef.Workspace(current.WorkspaceId);
        if (query.ScopeRef == logical || query.ScopeRef == physical) return (logical, physical);
        if (query.ScopeRef == ResourceScopeRef.Instance
            || current.TenantId != Guid.Empty && query.ScopeRef == ResourceScopeRef.Tenant(current.TenantId))
            return (query.ScopeRef, query.ScopeRef);
        throw new ToolGovernanceAuditRunNotFoundException(query.RunId);
    }

    private async Task<IReadOnlyList<ToolGovernanceAuditRecord>> RuntimeRecordsAsync(
        ToolGovernanceAuditQuery query,
        ResourceScopeRef logicalScope,
        CancellationToken cancellationToken)
    {
        var expectedScope = RuntimeScope(query.ScopeRef) with { LogicalScopeRef = logicalScope == query.ScopeRef ? null : logicalScope };
        var stored = await runtimeRuns.GetExactAsync(query.ScopeRef, query.RunId, cancellationToken);
        if (stored is null || (stored.Value.Scope with { DelegatingCredentialId = null }) != expectedScope)
            throw new ToolGovernanceAuditRunNotFoundException(query.RunId);
        var events = await runtimeRuns.ListEventsExactAsync(
            query.ScopeRef,
            query.RunId,
            query.AfterSequence,
            cancellationToken);
        return events
            .Where(runEvent => runEvent.Kind == RuntimeRunEventKind.ToolCallGovernanceEvaluated && runEvent.ToolCall is not null)
            .Select(runEvent => FromRuntime(runEvent, query.OwnerKind))
            .ToArray();
    }

    private async Task<IReadOnlyList<ToolGovernanceAuditRecord>> FlowRecordsAsync(
        ToolGovernanceAuditQuery query,
        ResourceScopeRef logicalScope,
        CancellationToken cancellationToken)
    {
        var scope = FlowScope(query.ScopeRef) with { LogicalScopeRef = logicalScope == query.ScopeRef ? null : logicalScope };
        if (await flowRuns.GetRunAsync(scope, query.RunId, cancellationToken) is null)
            throw new ToolGovernanceAuditRunNotFoundException(query.RunId);
        var events = await flowRuns.ListRunEventsExactAsync(
            query.ScopeRef,
            query.RunId,
            query.AfterSequence,
            cancellationToken);
        return events
            .Where(runEvent => runEvent.Type == FlowRunEventType.ToolCallGovernanceEvaluated && runEvent.Payload is not null)
            .Select(runEvent => FromFlow(runEvent, query.OwnerKind))
            .ToArray();
    }

    private static ToolGovernanceAuditRecord FromRuntime(RuntimeRunEvent runEvent, ToolExecutionOwnerKind ownerKind)
    {
        var call = runEvent.ToolCall!;
        return new ToolGovernanceAuditRecord
        {
            OwnerKind = ownerKind,
            RunId = runEvent.RunId,
            Sequence = runEvent.Sequence,
            Timestamp = runEvent.Timestamp,
            ToolCallId = call.Id,
            InvocationId = call.InvocationId,
            ToolId = call.ToolId,
            ToolName = call.Name,
            ProviderId = call.ProviderId,
            ExternalToolId = call.ExternalToolId,
            CorrelationId = call.CorrelationId,
            Arguments = call.Arguments,
            Evaluations = call.Governance
        };
    }

    private static ToolGovernanceAuditRecord FromFlow(FlowRunEvent runEvent, ToolExecutionOwnerKind ownerKind)
    {
        var payload = runEvent.Payload!.Value;
        return new ToolGovernanceAuditRecord
        {
            OwnerKind = ownerKind,
            RunId = runEvent.RunId,
            Sequence = runEvent.Sequence,
            Timestamp = runEvent.Timestamp,
            ToolCallId = RequiredString(payload, "ToolCallId"),
            InvocationId = RequiredString(payload, "InvocationId"),
            ToolId = RequiredString(payload, "ToolId"),
            ToolName = RequiredString(payload, "ToolName"),
            ProviderId = OptionalString(payload, "ProviderId"),
            ExternalToolId = OptionalString(payload, "ExternalToolId"),
            AgentId = OptionalString(payload, "AgentId"),
            CorrelationId = OptionalString(payload, "CorrelationId"),
            Arguments = OptionalString(payload, "Arguments"),
            Evaluations = Property(payload, "Governance") is { ValueKind: JsonValueKind.Array } governance
                ? governance.Deserialize<ToolExecutionHookEvaluation[]>() ?? []
                : []
        };
    }

    private static bool Matches(ToolGovernanceAuditRecord record, ToolGovernanceAuditQuery query) =>
        (query.ToolCallId is null || string.Equals(record.ToolCallId, query.ToolCallId, StringComparison.Ordinal))
        && (query.InvocationId is null || string.Equals(record.InvocationId, query.InvocationId, StringComparison.Ordinal))
        && (query.ToolId is null || string.Equals(record.ToolId, query.ToolId, StringComparison.Ordinal))
        && (query.HookId is null || record.Evaluations.Any(evaluation =>
            string.Equals(evaluation.Hook.Id, query.HookId, StringComparison.Ordinal)
            || string.Equals(evaluation.Hook.ResourceId, query.HookId, StringComparison.Ordinal)))
        && (query.ResourceGeneration is null || record.Evaluations.Any(evaluation =>
            evaluation.Hook.ResourceGeneration == query.ResourceGeneration))
        && (query.Decision is null || record.Evaluations.Any(evaluation => evaluation.Decision == query.Decision));

    private static void Validate(ToolGovernanceAuditQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.RunId))
            throw new ToolGovernanceAuditValidationException("run_id_required", "A Run identity is required.");
        if (query.AfterSequence < 0)
            throw new ToolGovernanceAuditValidationException("invalid_after_sequence", "afterSequence must be zero or greater.");
        if (query.Limit is < 1 or > 200)
            throw new ToolGovernanceAuditValidationException("invalid_limit", "limit must be between 1 and 200.");
        if (query.ResourceGeneration is <= 0)
            throw new ToolGovernanceAuditValidationException(
                "invalid_resource_generation",
                "resourceGeneration must be greater than zero.");
    }

    private RuntimeRunScope RuntimeScope(ResourceScopeRef scopeRef)
    {
        var current = requestContext.Current;
        return scopeRef.Kind switch
        {
            ResourceScopeKind.Instance => RuntimeRunScope.Instance(current.PrincipalId),
            ResourceScopeKind.Tenant when scopeRef.TargetId == current.TenantId =>
                RuntimeRunScope.Tenant(current.TenantId, current.PrincipalId),
            ResourceScopeKind.Workspace when scopeRef.TargetId == current.WorkspaceId =>
                RuntimeRunScope.Workspace(current.TenantId, new WorkspaceId(current.WorkspaceId), current.PrincipalId),
            _ => throw new ToolGovernanceAuditRunNotFoundException(string.Empty)
        };
    }

    private FlowRunScope FlowScope(ResourceScopeRef scopeRef)
    {
        var current = requestContext.Current;
        return scopeRef.Kind switch
        {
            ResourceScopeKind.Instance => FlowRunScope.Instance(current.PrincipalId),
            ResourceScopeKind.Tenant when scopeRef.TargetId == current.TenantId =>
                FlowRunScope.Tenant(current.TenantId, current.PrincipalId),
            ResourceScopeKind.Workspace when scopeRef.TargetId == current.WorkspaceId =>
                FlowRunScope.Workspace(current.TenantId, new WorkspaceId(current.WorkspaceId), current.PrincipalId),
            _ => throw new ToolGovernanceAuditRunNotFoundException(string.Empty)
        };
    }

    private static string RequiredString(JsonElement payload, string name) =>
        OptionalString(payload, name)
        ?? throw new InvalidOperationException($"Flow Tool governance event is missing '{name}'.");

    private static string? OptionalString(JsonElement payload, string name) =>
        Property(payload, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static JsonElement? Property(JsonElement payload, string name)
    {
        if (payload.TryGetProperty(name, out var value)) return value;
        var camelCase = JsonNamingPolicy.CamelCase.ConvertName(name);
        return payload.TryGetProperty(camelCase, out value) ? value : null;
    }
}
