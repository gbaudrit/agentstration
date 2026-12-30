using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Infrastructure.Runtime;

public sealed class ToolGovernanceAuditReader(
    IRuntimeRunStore runtimeRuns,
    IFlowRepository flowRuns,
    ICurrentRequestContext requestContext,
    IRuntimeRunExecutionScope runtimeExecutionScope,
    ToolResponseCaptures? captures = null,
    RuntimeReferenceRegistry? references = null,
    IRuntimeWorkerAssignmentStore? assignments = null) : IToolGovernanceAuditReader
{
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

    public async Task<ModelInputComparison?> GetModelComparisonAsync(ToolGovernanceAuditQuery query, Guid modelCallId,
        CancellationToken cancellationToken = default)
    {
        Validate(query);
        if (modelCallId == Guid.Empty)
            throw new ToolGovernanceAuditValidationException("model_call_required", "A model call is required.");
        // The authorized prompt reader may differ from the owner of the retained Tool lane.
        var scoped = await AuthorizeCaptureAsync(query, cancellationToken, prompt: true);
        if (captures is null) return null;
        var comparison = await captures.ReadComparisonAsync(scoped, modelCallId, cancellationToken);
        if (comparison is null || comparison.ModelCallId != modelCallId) return null;
        if (comparison.Parts.Any(part => part.ToolCallId is not null))
        {
            try { await AuthorizeCaptureAsync(query, cancellationToken); }
            catch (ToolGovernanceAuditRunNotFoundException)
            {
                var permitted = comparison.Parts.Where(part => part.ToolCallId is null).ToArray();
                if (permitted.Length == 0) throw;
                return comparison with { Parts = permitted, Partial = true };
            }
        }
        var disclosed = new List<ModelInputComparisonPart>();
        foreach (var part in comparison.Parts)
        {
            if (part.QueryReceipt is { } receipt)
            {
                if (await CanReadQueryComparisonAsync(scoped, receipt, cancellationToken))
                    disclosed.Add(part with { QueryReceipt = null });
            }
            else if (!WasUntrackedQuery(part))
            {
                disclosed.Add(part);
            }
        }
        return comparison with { Parts = disclosed, Partial = comparison.Partial || disclosed.Count != comparison.Parts.Count };
    }

    private async Task<bool> CanReadQueryComparisonAsync(ToolGovernanceAuditQuery query, ModelInputQueryReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (references is null || assignments is null) return false;
        var kind = query.OwnerKind == ToolExecutionOwnerKind.FlowRun ? RuntimeAssignmentTargetKind.FlowRun : RuntimeAssignmentTargetKind.RuntimeRun;
        var principal = requestContext.Current.PrincipalId;
        if (kind == RuntimeAssignmentTargetKind.FlowRun)
        {
            var run = await flowRuns.GetRunExactAsync(query.ScopeRef, query.RunId, cancellationToken);
            if (run?.Value is not { } flow || flow.Scope.PrincipalId != principal || flow.Status == FlowRunStatus.Cancelled
                || (receipt.RunId != flow.Id && receipt.RunId != flow.RootFlowRunId)) return false;
        }
        else
        {
            if (receipt.RunId != query.RunId) return false;
            var run = await runtimeRuns.GetExactAsync(query.ScopeRef, query.RunId, cancellationToken);
            if (run?.Value is not { } runtime || runtime.Scope.PrincipalId != principal || runtime.Status.State == RuntimeRunState.Cancelled)
                return false;
        }
        var assigned = await assignments.GetByTargetExactAsync(query.ScopeRef, kind, receipt.RunId, cancellationToken);
        if (assigned is null || !RuntimeReferenceDelivery.CanDisclose(assigned.Value)) return false;
        return await references.CanReadQueryCaptureAsync(new(query.ScopeRef, receipt.RunId, assigned.Value.Id, principal,
            assigned.Value.TransientPayloads), receipt.Location, cancellationToken);
    }

    private static bool WasUntrackedQuery(ModelInputComparisonPart part)
    {
        if (part.ToolCallId is null) return false;
        try
        {
            using var document = JsonDocument.Parse(part.Before);
            var result = document.RootElement;
            return RuntimeReferenceJson.Property(result, "queryVersionUid") is not null
                && RuntimeReferenceJson.Property(RuntimeReferenceJson.Property(result, "result"), "acquisitionUid") is not null;
        }
        catch (JsonException)
        {
            return true;
        }
    }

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
        var current = requestContext.Current;
        var logicalScope = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(current.TenantId),
            _ => ResourceScopeRef.Workspace(current.WorkspaceId)
        };
        var physicalScope = current.WorkspaceId == Guid.Empty ? logicalScope : ResourceScopeRef.Workspace(current.WorkspaceId);
        if (query.ScopeRef != logicalScope && query.ScopeRef != physicalScope)
            throw new ToolGovernanceAuditRunNotFoundException(query.RunId);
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
            var storedScope = (await runtimeRuns.GetExactAsync(query.ScopeRef, query.RunId, cancellationToken))?.Value.Scope;
            if (storedScope is null || (prompt ? storedScope with { PrincipalId = scope.PrincipalId } : storedScope) != scope)
                throw new ToolGovernanceAuditRunNotFoundException(query.RunId);
        }
        return query;
    }

    public async Task<ToolGovernanceAuditPage> ListAsync(
        ToolGovernanceAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        Validate(query);
        var records = query.OwnerKind switch
        {
            ToolExecutionOwnerKind.RuntimeRun => await RuntimeRecordsAsync(query, cancellationToken),
            ToolExecutionOwnerKind.FlowRun => await FlowRecordsAsync(query, cancellationToken),
            _ => throw new ToolGovernanceAuditValidationException(
                "invalid_owner_kind",
                "Tool governance audit supports RuntimeRun and FlowRun owners.")
        };
        var filtered = records.Where(record => Matches(record, query)).Take(query.Limit + 1).ToArray();
        var hasMore = filtered.Length > query.Limit;
        var items = filtered.Take(query.Limit).ToArray();
        return new ToolGovernanceAuditPage(items, hasMore ? items[^1].Sequence : null);
    }

    private async Task<IReadOnlyList<ToolGovernanceAuditRecord>> RuntimeRecordsAsync(
        ToolGovernanceAuditQuery query,
        CancellationToken cancellationToken)
    {
        var expectedScope = RuntimeScope(query.ScopeRef);
        var stored = await runtimeRuns.GetExactAsync(query.ScopeRef, query.RunId, cancellationToken);
        if (stored is null || stored.Value.Scope != expectedScope)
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
        CancellationToken cancellationToken)
    {
        var scope = FlowScope(query.ScopeRef);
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
