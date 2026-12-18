using System.Globalization;
using System.Text.Json;
using Agentstration.Application.Work;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

public sealed class ExecutionMetricsQueryService(IRuntimeRunStore runtime, IFlowRepository flows,
    IRuntimeWorkerAssignmentStore assignments, IRuntimeRunExecutionScope runtimeScopes, IFlowRunExecutionScope flowScopes,
    ICurrentRequestContext requestContext)
{
    private const int JournalPageSize = 1000;
    private const int MaxJournalPages = 4;

    public async Task<ExecutionDirectMetrics?> GetAsync(ExecutionRunReference reference, CancellationToken cancellationToken) =>
        (await ReadAsync(reference, includeCausality: false, cancellationToken))?.Direct;

    public async Task<ExecutionInclusiveMetrics?> GetInclusiveAsync(ExecutionRunReference reference, CancellationToken cancellationToken)
    {
        var root = await ReadAsync(reference, includeCausality: true, cancellationToken);
        return root is null ? null : await ExecutionUsageRollup.ReadAsync(root,
            (child, token) => ReadAsync(child, includeCausality: true, token), cancellationToken);
    }

    internal async Task<ExecutionUsageNode?> ReadAsync(ExecutionRunReference reference, bool includeCausality, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.RunId);
        var logicalScope = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId),
            _ => throw ScopeDenied()
        };
        var caller = requestContext.Current;
        var physicalScope = caller.WorkspaceId == Guid.Empty ? logicalScope : ResourceScopeRef.Workspace(caller.WorkspaceId);
        if (reference.Scope != logicalScope && reference.Scope != physicalScope) throw ScopeDenied();
        var exact = reference with { Scope = physicalScope };
        var workspace = new WorkspaceId(caller.WorkspaceId);
        var delegated = caller.Restriction?.ToExecutionEvidence();
        switch (reference.Kind)
        {
            case ExecutionRunKind.AgentRun:
                await runtimeScopes.ValidateReadAsync(new(caller.TenantId, workspace, caller.PrincipalId)
                { LogicalScopeRef = logicalScope, Delegation = delegated }, cancellationToken);
                return await ReadAgentAsync(exact, logicalScope, cancellationToken);
            case ExecutionRunKind.FlowRun:
                await flowScopes.ValidateReadAsync(new(caller.TenantId, workspace, caller.PrincipalId)
                { LogicalScopeRef = logicalScope, Delegation = delegated }, cancellationToken);
                return await ReadFlowAsync(exact, logicalScope, includeCausality, cancellationToken);
            default:
                throw new ArgumentOutOfRangeException(nameof(reference), "The execution kind is not supported.");
        }
    }

    private async Task<ExecutionUsageNode?> ReadAgentAsync(ExecutionRunReference reference, ResourceScopeRef scope,
        CancellationToken token)
    {
        var stored = await runtime.GetExactAsync(reference.Scope, reference.RunId, token);
        if (stored is null || stored.Value.Scope.AccessScopeRef != scope) return null;
        var run = stored.Value;
        var assignment = await assignments.GetByTargetExactAsync(reference.Scope, RuntimeAssignmentTargetKind.RuntimeRun, reference.RunId, token);
        var (events, fullyRead) = await ReadJournalAsync((cursor, ct) => runtime.ListEventsExactAsync(reference.Scope, reference.RunId, cursor, ct),
            entry => entry.Sequence, token);
        var latest = await runtime.GetExactAsync(reference.Scope, reference.RunId, token);
        if (latest is null) return null;
        var stable = latest.ETag == stored.ETag;
        var calls = events.Where(entry => entry.Kind == RuntimeRunEventKind.ModelCallCompleted && entry.ModelCall is not null)
            .DistinctBy(entry => entry.ModelCall!.Id).ToArray();
        var direct = RuntimeRunUsageMetrics.Project(calls.Select(entry => entry.ModelCall!), assignment?.Value, run.Status, fullyRead && stable);
        var observations = calls.Select(entry =>
        {
            var call = entry.ModelCall!;
            return new ExecutionModelObservation(call.Id, call.Model, call.Provider, call.ModelProfile ?? run.Status.ModelProfile,
                call.AgentName, call.AgentRevisionUid ?? run.Properties.Agent.RevisionUid, call.ParticipantId, null, call.StepExecutionId,
                call.TurnId, call.TurnAttemptId, call.StartedAt, entry.Timestamp, call.Succeeded, RuntimeRunUsageMetrics.Counts(call.Usage));
        }).ToArray();
        var tools = events.Select(entry => entry.ToolCall).OfType<RuntimeToolCall>().Concat(run.Status.ToolCalls)
            .Select(call => new ToolAttempt(call.Id, call.InvocationId, call.EstimatedResultTokens));
        var agent = run.Properties.Agent;
        var definition = new ExecutedDefinition(agent.ResourceId, agent.Version.ToString(CultureInfo.InvariantCulture), agent.Namespace.Value,
            agent.RevisionUid, agent.DefinitionHash, ResourceUid: agent.ResourceUid);
        var metrics = Build(reference, scope, definition, run.Status.State.ToString(), stable && run.Status.State.IsTerminal(), run.Status.CreatedAt,
            run.Status.StartedAt, run.Status.CompletedAt, fullyRead && stable, direct, observations, ReadTools(tools, noTools: false));
        var facts = events.Where(entry => entry.Kind == RuntimeRunEventKind.ExecutionDependencyObserved)
            .Select(entry => entry.CausalEvidence).OfType<ExecutionCausalEvidence>();
        var legacyAcquisitions = events.Where(entry => entry.Kind == RuntimeRunEventKind.ToolCallAcquisitionStarted)
            .Select(entry => entry.ToolCall?.InvocationId).OfType<string>();
        return UsageNode(metrics, RecordedScope(run.ExecutionScopeRef, run.Scope.PrincipalId, run.Scope.TenantId, run.Scope.WorkspaceId),
            null, facts, legacyAcquisitions, tools.Select(tool => tool.Invocation)) with
        { DeferredToolRuns = DeferredToolRuns(assignment?.Value, run.Id) };
    }

    private async Task<ExecutionUsageNode?> ReadFlowAsync(ExecutionRunReference reference, ResourceScopeRef scope,
        bool includeCausality, CancellationToken token)
    {
        var stored = await flows.GetRunExactAsync(reference.Scope, reference.RunId, token);
        if (stored is null || stored.Value.Scope.AccessScopeRef != scope) return null;
        var run = stored.Value;
        var (events, fullyRead) = await ReadJournalAsync((cursor, ct) => flows.ReadRunEventPageAsync(reference.Scope, reference.RunId, cursor, JournalPageSize, ct),
            entry => entry.Sequence, token);
        var latest = await flows.GetRunExactAsync(reference.Scope, reference.RunId, token);
        if (latest is null) return null;
        var stable = latest.ETag == stored.ETag;
        var calls = FlowRunUsageMetrics.ReadModelCalls(events);
        var direct = FlowRunUsageMetrics.Project(run, events, calls, fullyRead && stable);
        var observations = calls.Select(item =>
        {
            var call = item.Call;
            return new ExecutionModelObservation(call.Id, call.Model, call.Provider, call.ModelProfile, call.AgentName,
                call.AgentRevisionUid, call.ParticipantId, item.StepName, call.StepExecutionId, call.TurnId, call.TurnAttemptId,
                call.StartedAt, item.CompletedAt, call.Succeeded, call.Usage.ToTokenCounts());
        }).ToArray();
        var tools = events.Where(entry => entry.Type is FlowRunEventType.ToolCallStarted or FlowRunEventType.ToolCallCompleted
                or FlowRunEventType.ToolCallFailed or FlowRunEventType.ToolCallGovernanceEvaluated)
            .Select(entry => ReadFlowTool(entry.Payload)).OfType<ToolAttempt>();
        var definition = new ExecutedDefinition(run.FlowId.ToString(), run.FlowVersion, run.FlowId.Namespace.Value, null,
            run.DefinitionHash, run.DefinitionSnapshotId, run.DraftRevision);
        var metrics = Build(reference, scope, definition, run.Status.ToString(), stable && run.Status.IsTerminal(), run.CreatedAt,
            run.StartedAt, run.CompletedAt, fullyRead && stable, direct, observations,
            ReadTools(tools, fullyRead && stable && FlowRunUsageMetrics.IsDeterministic(run)));
        var facts = events.Where(entry => entry.Type == FlowRunEventType.ExecutionDependencyObserved)
            .Select(entry => entry.CausalEvidence).OfType<ExecutionCausalEvidence>();
        var legacyAcquisitions = events.Where(entry => entry.Type == FlowRunEventType.ToolCallAcquisitionStarted)
            .Select(entry => ReadFlowTool(entry.Payload)?.Invocation).OfType<string>();
        var assignment = includeCausality ? await assignments.GetByTargetExactAsync(reference.Scope, RuntimeAssignmentTargetKind.FlowRun,
            run.RootFlowRunId ?? run.Id, token) : null;
        return UsageNode(metrics, RecordedScope(run.ExecutionScopeRef, run.Scope.PrincipalId, run.Scope.TenantId, run.Scope.WorkspaceId),
            run, facts, legacyAcquisitions, tools.Select(tool => tool.Invocation)) with
        { DeferredToolRuns = DeferredToolRuns(assignment?.Value, run.Id) };
    }

    private static DeferredToolRunCandidate[] DeferredToolRuns(RuntimeWorkerAssignment? assignment, string runId)
    {
        if (assignment?.DeferredBatch is not { } batch) return [];
        var turns = assignment.Turns.Where(turn => turn.RunId == runId).Select(turn => turn.Id).ToHashSet();
        return batch.Calls.Where(call => call.ExecutionId is not null && turns.Contains(call.TurnId))
            .Select(call => new DeferredToolRunCandidate(RootFlowSubmissionService.RunIdFor(new(call.Id)), assignment.Id.Value, call.Id)).ToArray();
    }

    private static ExactExecutionScope? RecordedScope(ResourceScopeRef scope, Guid principal, Guid tenant, WorkspaceId workspace) =>
        principal == Guid.Empty || scope.Kind != ResourceScopeKind.Instance && tenant == Guid.Empty ? null
        : ExactExecutionScope.Create(scope, principal, tenant == Guid.Empty ? null : tenant, workspace.Value == Guid.Empty ? null : workspace.Value);

    private static ExecutionUsageNode UsageNode(ExecutionDirectMetrics direct, ExactExecutionScope? scope, FlowRun? flow,
        IEnumerable<ExecutionCausalEvidence> facts, IEnumerable<string> legacyAcquisitions, IEnumerable<string> toolInvocations)
    {
        var stored = facts.Distinct().ToArray();
        var known = stored.Select(fact => fact.OperationId).ToHashSet(StringComparer.Ordinal);
        return new(direct, scope, flow, stored, legacyAcquisitions.Any(id => !known.Contains(id)),
            toolInvocations.Any(id => !known.Contains(id)));
    }

    private static ExecutionDirectMetrics Build(ExecutionRunReference reference, ResourceScopeRef scope, ExecutedDefinition definition,
        string status, bool final, DateTimeOffset created, DateTimeOffset? started, DateTimeOffset? completed, bool fullyRead,
        ExecutionTokenMetrics direct, IReadOnlyList<ExecutionModelObservation> calls, ExecutionToolMetrics tools)
    {
        var models = calls.GroupBy(call => (call.Model, call.ProviderContribution, call.ModelProfile))
            .Select(group => new ExecutionModelUsage(group.Key.Model, group.Key.ProviderContribution, group.Key.ModelProfile,
                ExecutionTokenMetrics.FromUnits([new(group.Select(call => call.Tokens).ToArray(), null,
                    direct.ModelCallCoverage == ExecutionMetricCoverage.Complete)]))).ToArray();
        return new(reference, scope, definition, status, final ? ExecutionMetricsState.Final : ExecutionMetricsState.Collecting,
            created, started, completed, started is { } start && completed is { } end && end >= start ? end - start : null,
            fullyRead, direct, models, calls, tools);
    }

    private static async Task<(IReadOnlyList<T> Events, bool FullyRead)> ReadJournalAsync<T>(
        Func<long, CancellationToken, Task<IReadOnlyList<T>>> read, Func<T, long> sequence, CancellationToken token)
    {
        var events = new List<T>();
        long cursor = 0;
        for (var page = 0; page < MaxJournalPages; page++)
        {
            var entries = await read(cursor, token);
            events.AddRange(entries);
            if (entries.Count < JournalPageSize) return (events, true);
            cursor = sequence(entries[^1]);
        }
        return (events, false);
    }

    private sealed record ToolAttempt(string Call, string Invocation, int? Estimate);

    private static ToolAttempt? ReadFlowTool(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } entry) return null;
        var call = Text("ToolCallId");
        var invocation = Text("InvocationId");
        if (call is null || invocation is null) return null;
        var estimate = entry.TryGetProperty("EstimatedResultTokens", out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var count) && count >= 0 ? count : (int?)null;
        return new(call, invocation, estimate);

        string? Text(string name) => entry.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
    }

    private static ExecutionToolMetrics ReadTools(IEnumerable<ToolAttempt> tools, bool noTools)
    {
        var attempts = tools.GroupBy(tool => (tool.Call, tool.Invocation)).ToArray();
        var estimates = attempts.Select(group => group.LastOrDefault(tool => tool.Estimate is >= 0)?.Estimate).OfType<int>().ToArray();
        return new(attempts.Select(group => group.Key.Call).Distinct().Count(), attempts.Length,
            attempts.Length > 0 ? ExecutionMetricCoverage.Partial : noTools ? ExecutionMetricCoverage.Complete : ExecutionMetricCoverage.Unavailable,
            estimates.Length == 0 ? null : estimates.Sum(value => (long)value), estimates.Length);
    }

    private static UnauthorizedAccessException ScopeDenied() => new("The requested execution scope is not authorized.");
}
