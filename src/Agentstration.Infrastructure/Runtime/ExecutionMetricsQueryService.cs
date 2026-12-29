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
    ICurrentRequestContext requestContext) : IFlowRunModelEvidence
{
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
        var assignment = await assignments.ReadAssignmentMetricsExactAsync(reference.Scope, RuntimeAssignmentTargetKind.RuntimeRun, reference.RunId, token);
        var (events, fullyRead) = await runtime.ReadMetricsExactAsync(reference.Scope, reference.RunId, token);
        var latest = await runtime.GetExactAsync(reference.Scope, reference.RunId, token);
        if (latest is null) return null;
        var stable = latest.ETag == stored.ETag;
        var calls = RuntimeRunUsageMetrics.ReadModelCalls(events, out var consistent);
        var direct = RuntimeRunUsageMetrics.ProjectMetrics(calls.Select(entry => entry.ModelCall!), assignment, run.Status,
            fullyRead && stable && consistent);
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
            ExecutionToolEvidence.Project(tools, observations, assignment, run.Id,
                fullyRead && stable && run.Status.State.IsTerminal() && toolEvents.All(entry => entry.ToolCall is not null)
                && ConsistentDeferredResults(events, assignment, tools), flow: null, facts));
        var legacyAcquisitions = events.Where(entry => entry.Kind == RuntimeRunEventKind.ToolCallAcquisitionStarted)
            .Select(entry => entry.ToolCall?.InvocationId).OfType<string>();
        return UsageNode(metrics, RecordedScope(run.ExecutionScopeRef, run.Scope.PrincipalId, run.Scope.TenantId, run.Scope.WorkspaceId),
            null, facts, legacyAcquisitions, tools.Select(tool => tool.InvocationId)) with
        { DeferredToolRuns = DeferredToolRuns(assignment, run.Id) };
    }

    private async Task<ExecutionUsageNode?> ReadFlowAsync(ExecutionRunReference reference, ResourceScopeRef scope,
        CancellationToken token)
    {
        var stored = await flows.GetRunExactAsync(reference.Scope, reference.RunId, token);
        if (stored is null || stored.Value.Scope.AccessScopeRef != scope) return null;
        var run = stored.Value;
        var (events, fullyRead) = await flows.ReadMetricsExactAsync(reference.Scope, reference.RunId, token);
        var latest = await flows.GetRunExactAsync(reference.Scope, reference.RunId, token);
        if (latest is null) return null;
        var stable = latest.ETag == stored.ETag;
        var projection = await ProjectFlowAsync(run, events, fullyRead && stable, token);
        var definition = new ExecutedDefinition(run.FlowId.ToString(), run.FlowVersion, run.FlowId.Namespace.Value, null,
            run.DefinitionHash, run.DefinitionSnapshotId, run.DraftRevision);
        var metrics = Build(reference, scope, definition, run.Status.ToString(), stable && run.Status.IsTerminal(), run.CreatedAt,
            run.StartedAt, run.CompletedAt, fullyRead && stable, projection.Direct, projection.Observations, projection.Tools);
        var legacyAcquisitions = events.Where(entry => entry.Type == FlowRunEventType.ToolCallAcquisitionStarted)
            .Select(entry => ReadFlowTool(entry)?.InvocationId).OfType<string>();
        return UsageNode(metrics, RecordedScope(run.ExecutionScopeRef, run.Scope.PrincipalId, run.Scope.TenantId, run.Scope.WorkspaceId),
            run, projection.Facts, legacyAcquisitions, projection.Attempts.Select(tool => tool.InvocationId)) with
        { DeferredToolRuns = DeferredToolRuns(projection.Assignment, run.Id) };
    }

    // Finalization has a terminal snapshot before it is saved. Use the same scoped
    // worker and Tool evidence as a later comparison, without re-reading the Run.
    async Task<bool> IFlowRunModelEvidence.ProvesNoCallsAsync(FlowRun run, IReadOnlyList<FlowRunEvent> events, CancellationToken token)
    {
        var direct = (await ProjectFlowAsync(run, events, true, token)).Direct;
        return direct.ModelCallCoverage == ExecutionMetricCoverage.Complete && direct.ObservedModelCalls == 0;
    }

    private sealed record FlowProjection(ExecutionTokenMetrics Direct, ExecutionToolMetrics Tools, ExecutionCausalEvidence[] Facts,
        RuntimeAssignmentMetrics? Assignment, ExecutionModelObservation[] Observations, ExecutionToolAttempt[] Attempts);

    private async Task<FlowProjection> ProjectFlowAsync(FlowRun run, IReadOnlyList<FlowRunEvent> events, bool complete,
        CancellationToken token)
    {
        var calls = FlowRunUsageMetrics.ReadModelCalls(events, out var consistent);
        var observations = calls.Select(item =>
        {
            var call = item.Call;
            return new ExecutionModelObservation(call.Id, call.Model, call.Provider, call.ModelProfile, call.AgentName,
                call.AgentRevisionUid, call.ParticipantId, item.StepName, call.StepExecutionId, call.TurnId, call.TurnAttemptId,
                call.StartedAt, item.CompletedAt, call.Succeeded, call.Usage.ToTokenCounts())
            { Sequence = item.Sequence, ReceivedToolCallIds = call.ReceivedToolCallIds };
        }).ToArray();
        var assignment = await assignments.ReadAssignmentMetricsExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun,
            run.RootFlowRunId ?? run.Id, token);
        var steps = assignment?.StepExecutions.Where(step => step.FlowRunId == run.Id).ToArray() ?? [];
        events = FlowRunUsageMetrics.ResolveRelaySteps(events, steps.Select(step => (step.Id, step.StepDefinitionId)));
        var toolEvents = events.Where(entry => FlowRunUsageMetrics.IsToolActivity(entry.Type)).ToArray();
        var tools = toolEvents.Select(ReadFlowTool).OfType<ExecutionToolAttempt>().ToArray();
        var workerConsistent = ConsistentFlowActivity(run, assignment, steps, tools, observations);
        var facts = events.Where(entry => entry.Type == FlowRunEventType.ExecutionDependencyObserved)
            .Select(entry => entry.CausalEvidence).OfType<ExecutionCausalEvidence>().ToArray();
        var toolMetrics = ExecutionToolEvidence.Project(tools, observations, assignment, run.Id,
            complete && run.Status.IsTerminal() && tools.Length == toolEvents.Length
            && workerConsistent && FlowRunUsageMetrics.ConsistentStepJournal(run, events), run, facts);
        var direct = FlowRunUsageMetrics.Project(run, events, calls, complete && consistent && workerConsistent,
            calls.Length == 0 ? VerifiedNonModelSteps(run, toolMetrics) : null);
        return new(direct, toolMetrics, facts, assignment, observations, tools);
    }

    // A worker can persist step and Turn coordinates before their Flow events.
    // Only the current Run's activity can contradict its inactive steps.
    private static bool ConsistentFlowActivity(FlowRun run, RuntimeAssignmentMetrics? assignment,
        RuntimeAssignmentMetrics.Step[] steps, ExecutionToolAttempt[] tools, ExecutionModelObservation[] models)
    {
        if (assignment is null) return true;
        var reached = run.Steps.Where(step => step.Status is not (FlowStepRunStatus.Skipped or FlowStepRunStatus.NotStarted))
            .Select(step => step.StepName).ToHashSet(StringComparer.Ordinal);
        var names = new Dictionary<Guid, string>();
        foreach (var step in steps)
            if (!reached.Contains(step.StepDefinitionId) || !names.TryAdd(step.Id, step.StepDefinitionId)) return false;

        var turns = new Dictionary<Guid, Guid?>();
        var observedTurns = models.Select(model => model.TurnId).ToHashSet();
        foreach (var turn in assignment.Turns)
        {
            if (turn.RunId != run.Id)
            {
                // A shared assignment can have sibling Turns, but a local
                // observation cannot cite one even when its step ID is local.
                if (observedTurns.Contains(turn.Id)) return false;
                continue;
            }
            if (!turns.TryAdd(turn.Id, turn.StepExecutionId)) return false;
            if (turn.StepExecutionId is { } id ? !names.ContainsKey(id) : !observedTurns.Contains(turn.Id)) return false;
        }

        // Context preparation belongs to its Run before any Turn is opened.
        // Ordinary work inherits the exact step of the Turn which suspended.
        foreach (var work in assignment.DeferredBatch?.Calls ?? [])
        {
            if (work.PreparationRunId is { } owner)
            {
                if (owner == run.Id && (work.StepExecutionId is { } id ? !names.ContainsKey(id) : reached.Count == 0)) return false;
            }
            else if (turns.TryGetValue(work.TurnId, out var step) && step != work.StepExecutionId) return false;
        }

        var foreignSteps = assignment.StepExecutions.Where(step => step.FlowRunId != run.Id).Select(step => step.Id).ToHashSet();
        bool MatchesStep(Guid? id, string? name) => id is null
            || (!foreignSteps.Contains(id.Value) && (!names.TryGetValue(id.Value, out var assigned) || assigned == name));
        return tools.All(tool => MatchesStep(tool.StepExecutionId, tool.StepName))
            && models.All(model => MatchesStep(model.StepExecutionId, model.StepName)
                && (model.TurnId is not { } turn || !turns.TryGetValue(turn, out var step) || step is null || step == model.StepExecutionId));
    }

    private static bool ConsistentDeferredResults(IReadOnlyList<RuntimeRunEvent> events, RuntimeAssignmentMetrics? assignment,
        IReadOnlyList<ExecutionToolAttempt> tools)
    {
        // The Agent journal retains the work ID as the result EventId even after
        // the assignment replaces its batch. The current batch is checked by dispatch.
        var current = assignment?.DeferredBatch;
        var recorded = tools.Where(tool => tool.Fact == ToolFact.Started
                && tool.InvocationId?.StartsWith("awp-deferred:", StringComparison.Ordinal) == true)
            .ToLookup(tool => tool.InvocationId, StringComparer.Ordinal);
        // A work ID is unique to its dispatch. Provider call IDs can be reused across batches.
        var byWork = recorded.SelectMany(group => group).ToLookup(tool => tool.CallId, StringComparer.Ordinal);
        if (current is not null && current.Calls.Any(work => byWork[work.Id.ToString("D")].Any(start =>
            work.ExecutionId is null || start.InvocationId != $"awp-deferred:{work.ExecutionId:D}"))) return false;
        var batches = events.Where(entry => entry.DeferredTool is not null)
            .Select(entry => (entry.EventId, Result: entry.DeferredTool!)).Distinct().ToLookup(entry => entry.Result.BatchId);
        if (current is not null && !batches.Contains(current.Id) && current.Calls.Any(call => call.ExecutionId is not null))
            return false;
        foreach (var batch in batches)
        {
            var retained = current?.Id == batch.Key ? current : null;
            var expected = retained?.Calls.Count ?? batch.First().Result.CallCount;
            if (expected is < 1 or > RuntimeDeferredToolProtocol.MaximumCalls) return false;
            // The suspension marker uses the batch ID. A later resumption marker
            // has a different event ID and assignment attempt.
            var suspension = batch.FirstOrDefault(entry => entry.EventId == batch.Key).Result;
            var positions = new HashSet<int>();
            var workIds = new HashSet<Guid>();
            foreach (var (workId, result) in batch)
            {
                if (result.CallCount != expected || result.ErrorCode == "deferred_tool_outcome_uncertain") return false;
                if (result.CallNumber is not { } position)
                {
                    if (result.ExecutionId is not null || result.ModelToolCallId is not null
                        || result.ToolId is not null || result.ErrorCode is not null) return false;
                    continue;
                }
                if (suspension is not null && suspension.AssignmentAttempt != result.AssignmentAttempt) return false;
                if (position < 1 || position > expected || !positions.Add(position) || !workIds.Add(workId)) return false;
                var work = retained?.Calls[position - 1];
                if (work is not null && (work.Id != workId || work.ToolId != result.ToolId
                    || work.ExecutionId != result.ExecutionId || work.OutcomeCode != result.ErrorCode
                    || (work.ExecutionId is not null || result.ModelToolCallId is not null)
                        && work.ModelToolCallId != result.ModelToolCallId)) return false;
                if (ExecutionToolEvidence.PrecludesDispatch(result.ErrorCode))
                {
                    if (result.ExecutionId is not null || byWork.Contains(workId.ToString("D"))) return false;
                    continue;
                }
                if (result.ToolId is null) return false;
                if (result.ExecutionId is { } execution)
                {
                    if (!recorded[$"awp-deferred:{execution:D}"].Any(entry =>
                        ExecutionToolEvidence.MatchesIdentity(workId, result.ToolId, result.ModelToolCallId, entry))) return false;
                }
                else if (work is not null || !byWork[workId.ToString("D")].Any(entry => entry.ToolId == result.ToolId))
                    return false;
            }
            // Only a retained batch can still distinguish undispatched work from missing results.
            if (positions.Count != expected && (retained is null
                || retained.Calls.Any(call => call.ExecutionId is not null && !workIds.Contains(call.Id)))) return false;
        }
        var known = batches.Count + (current is not null && !batches.Contains(current.Id) ? 1 : 0);
        return assignment is null || assignment.Suspensions <= known;
    }

    private static HashSet<string>? VerifiedNonModelSteps(FlowRun run, ExecutionToolMetrics tools)
    {
        // Reuse the reconciled direct attempts. A successful last event alone
        // does not establish the namespace, earlier retries or relay ownership.
        if (run.DefinitionSnapshot.Graph is not { } graph || tools.Coverage != ExecutionMetricCoverage.Complete) return null;
        // These platform operations do not dispatch models or relay other Tools.
        // Provider-internal consumption remains a separate unknown (ADR-0327).
        var attempts = tools.Attempts.ToLookup(tool => tool.StepName);
        return graph.Steps.OfType<ToolFlowStepDefinition>()
            .Where(step => step.Tool.ScopeRef == ResourceScopeRef.Instance
                && step.Tool.ResolveNamespace(run.FlowId.Namespace) == ResourceNamespace.Default
                && step.Tool.ResourceId is "agentstration.data-source.publication.prepare"
                    or "agentstration.data-source.publication.seal" or "agentstration.data-source.publication.register"
                    or "agentstration.connected-service.operations.acquire"
                && attempts[step.Name].LastOrDefault()?.Outcome == "succeeded"
                && attempts[step.Name].All(tool => tool.CallId == $"flow:{run.Id}:step:{step.Name}"
                    && tool.ToolId == step.Tool.ResourceId && tool.ToolNamespace == ResourceNamespace.DefaultValue))
            .Select(step => step.Name).ToHashSet(StringComparer.Ordinal);
    }

    private static DeferredToolRunCandidate[] DeferredToolRuns(RuntimeAssignmentMetrics? assignment, string runId)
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

    private static ExecutionToolAttempt ReadRuntimeTool(RuntimeToolCall call, long sequence, RuntimeRunEventKind? kind = null) =>
        new(call.ToolId, null, call.Name, call.Id, call.InvocationId, null, call.CompletedAt ?? call.StartedAt,
            call.State.IsTerminal() && call.CompletedAt is not null, sequence, call.State.ToString().ToLowerInvariant(), call.EstimatedResultTokens)
        {
            ModelToolCallId = call.ModelToolCallId,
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
            ModelToolCallId = Guid.TryParse(Text("ModelToolCallId"), out var modelCall) ? modelCall : null,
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
