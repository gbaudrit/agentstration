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
        (await ReadAsync(reference, cancellationToken))?.Direct;

    public async Task<ExecutionInclusiveMetrics?> GetInclusiveAsync(ExecutionRunReference reference, CancellationToken cancellationToken)
    {
        var root = await ReadAsync(reference, cancellationToken);
        return root is null ? null : await ExecutionUsageRollup.ReadAsync(root, ReadAsync, cancellationToken);
    }

    internal async Task<ExecutionUsageNode?> ReadAsync(ExecutionRunReference reference, CancellationToken cancellationToken)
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
                return await ReadFlowAsync(exact, logicalScope, cancellationToken);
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
                call.TurnId, call.TurnAttemptId, call.StartedAt, entry.Timestamp, call.Succeeded, RuntimeRunUsageMetrics.Counts(call.Usage))
            { Sequence = entry.Sequence, ReceivedToolCallIds = call.ReceivedToolCallIds };
        }).ToArray();
        var toolEvents = events.Where(entry => entry.ToolCall is not null || entry.Kind is RuntimeRunEventKind.ToolCallStarted
            or RuntimeRunEventKind.ToolCallGovernanceEvaluated or RuntimeRunEventKind.ToolCallAcquisitionStarted
            or RuntimeRunEventKind.ToolCallCompleted or RuntimeRunEventKind.ToolCallFailed).ToArray();
        var tools = run.Status.ToolCalls.Select(call => ReadRuntimeTool(call, sequence: 0))
            .Concat(toolEvents.Where(entry => entry.ToolCall is not null).Select(entry => ReadRuntimeTool(entry.ToolCall!, entry.Sequence, entry.Kind)))
            .ToArray();
        var agent = run.Properties.Agent;
        var definition = new ExecutedDefinition(agent.ResourceId, agent.Version.ToString(CultureInfo.InvariantCulture), agent.Namespace.Value,
            agent.RevisionUid, agent.DefinitionHash, ResourceUid: agent.ResourceUid);
        var facts = events.Where(entry => entry.Kind == RuntimeRunEventKind.ExecutionDependencyObserved)
            .Select(entry => entry.CausalEvidence).OfType<ExecutionCausalEvidence>().ToArray();
        var metrics = Build(reference, scope, definition, run.Status.State.ToString(), stable && run.Status.State.IsTerminal(), run.Status.CreatedAt,
            run.Status.StartedAt, run.Status.CompletedAt, fullyRead && stable, direct, observations,
            ExecutionToolEvidence.Project(tools, observations, assignment?.Value, run.Id,
                fullyRead && stable && run.Status.State.IsTerminal() && toolEvents.All(entry => entry.ToolCall is not null)
                && ConsistentDeferredResults(events, assignment?.Value, tools)
                && Contiguous(events.Select(entry => entry.Sequence)), flow: null, facts));
        var legacyAcquisitions = events.Where(entry => entry.Kind == RuntimeRunEventKind.ToolCallAcquisitionStarted)
            .Select(entry => entry.ToolCall?.InvocationId).OfType<string>();
        return UsageNode(metrics, RecordedScope(run.ExecutionScopeRef, run.Scope.PrincipalId, run.Scope.TenantId, run.Scope.WorkspaceId),
            null, facts, legacyAcquisitions, tools.Select(tool => tool.InvocationId)) with
        { DeferredToolRuns = DeferredToolRuns(assignment?.Value, run.Id) };
    }

    private async Task<ExecutionUsageNode?> ReadFlowAsync(ExecutionRunReference reference, ResourceScopeRef scope,
        CancellationToken token)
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
        var observations = calls.Select(item =>
        {
            var call = item.Call;
            return new ExecutionModelObservation(call.Id, call.Model, call.Provider, call.ModelProfile, call.AgentName,
                call.AgentRevisionUid, call.ParticipantId, item.StepName, call.StepExecutionId, call.TurnId, call.TurnAttemptId,
                call.StartedAt, item.CompletedAt, call.Succeeded, call.Usage.ToTokenCounts())
            { Sequence = item.Sequence, ReceivedToolCallIds = call.ReceivedToolCallIds };
        }).ToArray();
        var toolEvents = events.Where(entry => entry.Type is FlowRunEventType.ToolCallStarted or FlowRunEventType.ToolCallCompleted
            or FlowRunEventType.ToolCallFailed or FlowRunEventType.ToolCallGovernanceEvaluated or FlowRunEventType.ToolCallAcquisitionStarted).ToArray();
        var tools = toolEvents.Select(ReadFlowTool).OfType<ExecutionToolAttempt>().ToArray();
        var direct = FlowRunUsageMetrics.Project(run, events, calls, fullyRead && stable,
            calls.Length == 0 ? VerifiedPublicationSteps(run, tools) : null);
        var assignment = await assignments.GetByTargetExactAsync(reference.Scope, RuntimeAssignmentTargetKind.FlowRun,
            run.RootFlowRunId ?? run.Id, token);
        var definition = new ExecutedDefinition(run.FlowId.ToString(), run.FlowVersion, run.FlowId.Namespace.Value, null,
            run.DefinitionHash, run.DefinitionSnapshotId, run.DraftRevision);
        var facts = events.Where(entry => entry.Type == FlowRunEventType.ExecutionDependencyObserved)
            .Select(entry => entry.CausalEvidence).OfType<ExecutionCausalEvidence>().ToArray();
        var metrics = Build(reference, scope, definition, run.Status.ToString(), stable && run.Status.IsTerminal(), run.CreatedAt,
            run.StartedAt, run.CompletedAt, fullyRead && stable, direct, observations,
            ExecutionToolEvidence.Project(tools, observations, assignment?.Value, run.Id,
                fullyRead && stable && run.Status.IsTerminal() && tools.Length == toolEvents.Length
                && Contiguous(events.Select(entry => entry.Sequence)) && ConsistentStepJournal(run, events), run, facts));
        var legacyAcquisitions = events.Where(entry => entry.Type == FlowRunEventType.ToolCallAcquisitionStarted)
            .Select(entry => ReadFlowTool(entry)?.InvocationId).OfType<string>();
        return UsageNode(metrics, RecordedScope(run.ExecutionScopeRef, run.Scope.PrincipalId, run.Scope.TenantId, run.Scope.WorkspaceId),
            run, facts, legacyAcquisitions, tools.Select(tool => tool.InvocationId)) with
        { DeferredToolRuns = DeferredToolRuns(assignment?.Value, run.Id) };
    }

    private static bool ConsistentDeferredResults(IReadOnlyList<RuntimeRunEvent> events, RuntimeWorkerAssignment? assignment,
        IReadOnlyList<ExecutionToolAttempt> tools)
    {
        // The Agent journal retains the work ID as the result EventId even after
        // the assignment replaces its batch. The current batch is checked by dispatch.
        var current = assignment?.DeferredBatch;
        var recorded = tools.Where(tool => tool.Fact == ToolFact.Started
                && tool.InvocationId?.StartsWith("awp-deferred:", StringComparison.Ordinal) == true)
            .Select(tool => (tool.CallId, tool.ToolId)).ToHashSet();
        var batches = events.Where(entry => entry.DeferredTool is not null)
            .Select(entry => (entry.EventId, Result: entry.DeferredTool!)).Distinct().ToLookup(entry => entry.Result.BatchId);
        foreach (var batch in batches)
        {
            var retained = current?.Id == batch.Key ? current : null;
            var expected = retained?.Calls.Count ?? batch.First().Result.CallCount;
            if (expected is < 1 or > RuntimeDeferredToolProtocol.MaximumCalls) return false;
            var positions = new HashSet<int>();
            var workIds = new HashSet<Guid>();
            foreach (var (workId, result) in batch)
            {
                if (result.CallCount != expected || result.ErrorCode == "deferred_tool_outcome_uncertain") return false;
                if (result.CallNumber is not { } position) continue;
                if (position < 1 || position > expected || !positions.Add(position) || !workIds.Add(workId)) return false;
                var work = retained?.Calls[position - 1];
                if (work is not null && (work.Id != workId || work.ToolId != result.ToolId)) return false;
                if (result.ErrorCode is "deferred_tool_approval_denied" or "deferred_tool_approval_expired"
                    or "deferred_tool_run_timeout" or "deferred_tool_total_timeout") continue;
                if (work?.ExecutionId is null && (result.ToolId is null || !recorded.Contains((workId.ToString("D"), result.ToolId))))
                    return false;
            }
            // Only a retained batch can still distinguish undispatched work from missing results.
            if (retained is null && positions.Count != expected) return false;
        }
        var known = batches.Count + (current is not null && !batches.Contains(current.Id) ? 1 : 0);
        return assignment is null || assignment.Attempts.Count(attempt => attempt.State == RuntimeAssignmentAttemptState.Suspended) <= known;
    }

    private static bool ConsistentStepJournal(FlowRun run, IReadOnlyList<FlowRunEvent> events)
    {
        if (run.Steps.Any(step => step.Status is FlowStepRunStatus.NotStarted or FlowStepRunStatus.Skipped
            && (step.StartedAt is not null || step.Attempt > 0))) return false;
        var reached = run.Steps.Where(step => step.Status is not (FlowStepRunStatus.NotStarted or FlowStepRunStatus.Skipped))
            .Select(step => step.StepName).ToHashSet(StringComparer.Ordinal);
        return events.Where(entry => entry.Type is FlowRunEventType.StepRunStarted or FlowRunEventType.StepRunCompleted
            or FlowRunEventType.StepRunFailed or FlowRunEventType.StepProgressChanged or FlowRunEventType.StepOutputDelta
            or FlowRunEventType.ParticipantTurnStarted or FlowRunEventType.ParticipantTurnCompleted
            or FlowRunEventType.ModelCallCompleted).All(entry => entry.StepId is not null && reached.Contains(entry.StepId));
    }

    private static HashSet<string>? VerifiedPublicationSteps(FlowRun run, IReadOnlyList<ExecutionToolAttempt> tools)
    {
        if (run.DefinitionSnapshot.Graph is not { } graph || tools.Count == 0) return null;
        // Only the pinned built-in publication operations are known here. An arbitrary
        // Tool, an unresolved route or an absent journal entry supplies no such proof.
        var completed = tools.Where(tool => tool.Terminal && tool.Outcome == "succeeded")
            .Select(tool => (tool.StepName, tool.ToolId)).ToHashSet();
        return graph.Steps.OfType<ToolFlowStepDefinition>()
            .Where(step => step.Tool.ScopeRef == ResourceScopeRef.Instance
                && step.Tool.ResolveNamespace(run.FlowId.Namespace) == ResourceNamespace.Default
                && step.Tool.ResourceId is "agentstration.data-source.publication.prepare"
                    or "agentstration.data-source.publication.seal" or "agentstration.data-source.publication.register"
                && completed.Contains((step.Name, step.Tool.ResourceId)))
            .Select(step => step.Name).ToHashSet(StringComparer.Ordinal);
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

    // Both stores allocate one-based, consecutive sequences per scoped Run. Reaching
    // the last page does not exclude holes in a historical journal.
    private static bool Contiguous(IEnumerable<long> sequences) =>
        !sequences.Where((sequence, index) => sequence != index + 1L).Any();

    private static ExecutionToolAttempt ReadRuntimeTool(RuntimeToolCall call, long sequence, RuntimeRunEventKind? kind = null) =>
        new(call.ToolId, null, call.Name, call.Id, call.InvocationId, null, call.CompletedAt ?? call.StartedAt,
            call.State.IsTerminal() && call.CompletedAt is not null, sequence, call.State.ToString().ToLowerInvariant(), call.EstimatedResultTokens)
        {
            AttemptNumber = call.Attempt,
            StartedAt = call.StartedAt,
            Fact = kind switch
            {
                null => ToolFact.Snapshot,
                RuntimeRunEventKind.ToolCallStarted when call.State == RuntimeRunState.Running && call.CompletedAt is null => ToolFact.Started,
                RuntimeRunEventKind.ToolCallGovernanceEvaluated or RuntimeRunEventKind.ToolCallAcquisitionStarted
                    when call.State == RuntimeRunState.Running && call.CompletedAt is null => ToolFact.Intermediate,
                RuntimeRunEventKind.ToolCallCompleted when call.State == RuntimeRunState.Succeeded => ToolFact.Finished,
                RuntimeRunEventKind.ToolCallFailed when call.State is RuntimeRunState.Failed or RuntimeRunState.Cancelled
                    or RuntimeRunState.TimedOut => ToolFact.Finished,
                _ => ToolFact.Invalid
            }
        };

    private static ExecutionToolAttempt? ReadFlowTool(FlowRunEvent entry)
    {
        if (entry.Payload is not { ValueKind: JsonValueKind.Object } payload) return null;
        var call = Text("ToolCallId");
        var invocation = Text("InvocationId");
        if (call is null || invocation is null) return null;
        var estimate = payload.TryGetProperty("EstimatedResultTokens", out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var count) && count >= 0 ? count : (int?)null;
        var terminal = entry.Type is FlowRunEventType.ToolCallCompleted or FlowRunEventType.ToolCallFailed;
        var outcome = Text("Outcome") ?? (entry.Type == FlowRunEventType.ToolCallCompleted ? "succeeded"
            : entry.Type == FlowRunEventType.ToolCallFailed ? "failed" : "running");
        return new(Text("ToolId") ?? "", Text("ToolNamespace"), Text("ToolName") ?? "", call, invocation, entry.StepId,
            entry.Timestamp, terminal, entry.Sequence, outcome, estimate)
        {
            StepExecutionId = entry.StepExecutionId ?? (Guid.TryParse(Text("FlowStepId"), out var step) ? step : null),
            Fact = entry.Type switch
            {
                FlowRunEventType.ToolCallStarted when outcome == "running" => ToolFact.Started,
                FlowRunEventType.ToolCallGovernanceEvaluated or FlowRunEventType.ToolCallAcquisitionStarted => ToolFact.Intermediate,
                FlowRunEventType.ToolCallCompleted when outcome == "succeeded" => ToolFact.Finished,
                FlowRunEventType.ToolCallFailed when outcome is "failed" or "denied" or "cancelled" => ToolFact.Finished,
                _ => ToolFact.Invalid
            }
        };

        string? Text(string name) => payload.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
    }

    private static UnauthorizedAccessException ScopeDenied() => new("The requested execution scope is not authorized.");
}
