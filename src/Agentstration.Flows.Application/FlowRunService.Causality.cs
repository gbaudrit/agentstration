using System.Globalization;
using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public sealed partial class FlowRunService
{
    public async Task<FlowRunCausalityPage> GetCausalityAsync(
        string runId,
        int skip,
        int take,
        FlowRunScope scope,
        CancellationToken cancellationToken)
    {
        if (skip < 0) throw new FlowValidationException("flow_run_causality_skip_invalid", "Causality pagination offset cannot be negative.");
        if (take is < 1 or > 100) throw new FlowValidationException("flow_run_causality_take_invalid", "Causality page size must be between 1 and 100.");

        var requested = await RequiredAsync(runId, scope, cancellationToken);
        var rootId = requested.Value.RootFlowRunId ?? requested.Value.Id;
        var root = string.Equals(rootId, requested.Value.Id, StringComparison.Ordinal)
            ? requested
            : await RequiredAsync(rootId, scope, cancellationToken);
        if (root.Value.CausalParentStepName is { } owner && root.Value.ParentFlowRunId is { } parentId)
        {
            var parent = await GetAsync(parentId, scope, cancellationToken);
            if (parent?.Value.AuthorityCoordinated == true && SameCoordinationScope(parent.Value.Scope, root.Value.Scope)
                && parent.Value.Steps.Any(step => step.StepName == owner && step.ChildFlowRunIds.Contains(root.Value.Id)))
                root = parent;
        }
        var flattened = await FlattenCausalityAsync(root.Value, scope, cancellationToken);
        var page = flattened.Skip(skip).Take(take).ToArray();
        return new FlowRunCausalityPage(
            new FlowRunCausalityOrigin(
                root.Value.Id,
                root.Value.InvocationOrigin,
                root.Value.Trigger,
                root.Value.CallerId,
                root.Value.CausationId,
                root.Value.CorrelationId,
                root.Value.WorkItemResourceId),
            page,
            flattened.Count,
            skip + page.Length < flattened.Count);
    }

    private async Task<IReadOnlyList<FlowRunCausalityNode>> FlattenCausalityAsync(
        FlowRun root,
        FlowRunScope scope,
        CancellationToken cancellationToken)
    {
        var result = new List<FlowRunCausalityNode>();
        var queue = new Queue<(FlowRun Run, string? ParentStepName, int Depth)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        queue.Enqueue((root, null, 0));

        while (queue.TryDequeue(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(current.Run.Id)) continue;
            var events = await PresentEventsAsync(scope, current.Run.Id, 0, cancellationToken);
            var visible = await PresentAsync(current.Run, scope, cancellationToken);
            result.Add(ProjectCausalityNode(visible, current.ParentStepName, events) with { NestingDepth = current.Depth });

            foreach (var step in current.Run.Steps)
            {
                foreach (var childRunId in FlowRunRelationships.AttachedChildren(step))
                {
                    var child = await GetAsync(childRunId, scope, cancellationToken);
                    if (child is null || !FlowRunRelationships.IsAttachedChild(current.Run, step.StepName, child.Value))
                        continue;
                    queue.Enqueue((child.Value, step.StepName, current.Depth + 1));
                }
            }
        }

        return result;
    }

    private static FlowRunCausalityNode ProjectCausalityNode(
        FlowRun run,
        string? parentStepName,
        IReadOnlyList<FlowRunEvent> events)
    {
        var agents = run.Steps
            .Where(step => !string.IsNullOrWhiteSpace(step.AgentResourceId))
            .Select(step => new FlowRunAgentExecution(
                step.StepName,
                step.Status,
                step.AgentResourceId!,
                step.AgentVersion,
                step.ModelProfileResourceId,
                step.Provider,
                step.StartedAt,
                step.CompletedAt,
                step.Error?.Code)
            {
                AgentAddress = ProjectAgentAddress(run, step.StepName, step.AgentResourceId!)
            })
            .ToArray();
        return new FlowRunCausalityNode(
            run.Id,
            run.FlowId,
            run.FlowVersion,
            run.ResolvedFromActiveReference,
            run.DefinitionState,
            run.Status,
            run.ParentFlowRunId,
            run.ProcessOrigin?.OwnerStepName ?? parentStepName,
            run.NestingDepth,
            run.CreatedAt,
            run.StartedAt,
            run.CompletedAt,
            run.Error?.Code,
            agents,
            ProjectToolCalls(events))
        {
            ProcessOrigin = run.ProcessOrigin,
            ErrorOrigin = run.Error?.Origin,
            TokenUsage = run.TokenUsage,
            OutputCorrectionCalls = ProjectOutputCorrectionCalls(events),
            ActiveStepName = run.Steps.FirstOrDefault(step => step.Status == FlowStepRunStatus.Running)?.StepName,
            Processes = run.Steps.Where(step => step.Process is not null).ToDictionary(step => step.StepName, step => step.Process!, StringComparer.Ordinal)
        };
    }

    private static ScopedResourceAddress? ProjectAgentAddress(FlowRun run, string stepName, string agentId)
    {
        if (run.RuntimeBindings.FirstOrDefault(binding => binding.ParticipantId == stepName
            && binding.AgentResourceId == agentId && binding.AgentScopeRef is not null) is { AgentScopeRef: { } scope } pinned)
            return ScopedResourceAddress.Create(scope, pinned.AgentNamespace, "Agent", agentId);

        var snapshot = run.DefinitionSnapshot;
        if (snapshot.Graph is { } graph)
        {
            var reference = graph.Steps.OfType<AgentFlowStepDefinition>().FirstOrDefault(step => step.Name == stepName)?.Agent;
            return reference is { ScopeRef: { } scopeRef } && reference.ResourceId == agentId
                ? ScopedResourceAddress.Create(scopeRef, reference.Namespace ?? snapshot.FlowId.Namespace, "Agent", agentId)
                : null;
        }

        IEnumerable<FlowTargetReference?> targets = snapshot.Definition switch
        {
            DirectFlowDefinition direct => [direct.Target],
            RoutingFlowDefinition routing => routing.Destinations.Append(routing.Fallback),
            OrchestrationFlowDefinition orchestration => orchestration.Participants,
            _ => []
        };
        var addresses = targets.OfType<FlowTargetReference>()
            .Where(target => target.Kind == FlowTargetKind.Agent && target.Id == agentId && target.ScopeRef is not null)
            .Select(target => ScopedResourceAddress.Create(target.ScopeRef!.Value, target.Namespace ?? snapshot.FlowId.Namespace, "Agent", target.Id))
            .Distinct()
            .Take(2)
            .ToArray();
        return addresses is [var address] ? address : null;
    }

    private static IReadOnlyList<FlowRunOutputCorrectionCall> ProjectOutputCorrectionCalls(IReadOnlyList<FlowRunEvent> events) =>
        events.Where(entry => entry.StepId is not null)
            .Select(entry => (Entry: entry, Call: FlowModelCall.Read(entry)))
            .Where(item => item.Call is { IsOutputCorrection: true })
            .OrderBy(item => item.Entry.Sequence)
            .DistinctBy(item => item.Call!.Id)
            .Select(item => new FlowRunOutputCorrectionCall(
                item.Call!.Id, item.Entry.StepId!, item.Call.StartedAt, item.Entry.Timestamp, item.Call.Succeeded)
            {
                HasPrompt = item.Call.HasPrompt
            })
            .ToArray();

    private static IReadOnlyList<FlowRunToolCall> ProjectToolCalls(IReadOnlyList<FlowRunEvent> events)
    {
        var toolEvents = events
            .Where(value => value.Type is FlowRunEventType.ToolCallStarted
                or FlowRunEventType.ToolCallGovernanceEvaluated
                or FlowRunEventType.ToolCallAcquisitionStarted
                or FlowRunEventType.ToolCallCompleted
                or FlowRunEventType.ToolCallFailed)
            .Select(value => new ToolEvent(value, Property(value.Payload, "ToolCallId"), Property(value.Payload, "InvocationId")))
            .Where(value => !string.IsNullOrWhiteSpace(value.ToolCallId) && !string.IsNullOrWhiteSpace(value.InvocationId))
            .ToArray();

        return toolEvents
            .GroupBy(value => value.ToolCallId!, StringComparer.Ordinal)
            .Select(group =>
            {
                var first = group.OrderBy(value => value.Event.Sequence).First();
                var last = group.OrderBy(value => value.Event.Sequence).Last();
                var attempts = group
                    .GroupBy(value => value.InvocationId!, StringComparer.Ordinal)
                    .Select((attempt, index) => ProjectAttempt(attempt, index + 1))
                    .OrderBy(value => value.Attempt)
                    .ThenBy(value => value.StartedAt)
                    .ToArray();
                return new FlowRunToolCall(
                    group.Key,
                    first.Event.StepId ?? Property(first.Event.Payload, "FlowStepId"),
                    Property(first.Event.Payload, "ToolId"),
                    Property(first.Event.Payload, "ToolNamespace"),
                    Property(first.Event.Payload, "ToolName"),
                    Property(first.Event.Payload, "ProviderId"),
                    Property(first.Event.Payload, "ProviderNamespace"),
                    Property(first.Event.Payload, "ExternalToolId"),
                    Property(last.Event.Payload, "Outcome") ?? ToolStatus(last.Event.Type),
                    Property(first.Event.Payload, "CorrelationId"),
                    attempts)
                {
                    AgentName = Property(first.Event.Payload, "AgentName") ?? Property(first.Event.Payload, "AgentId")
                };
            })
            .OrderBy(value => value.Attempts.FirstOrDefault()?.StartedAt)
            .ThenBy(value => value.LogicalCallId, StringComparer.Ordinal)
            .ToArray();
    }

    private static FlowRunToolAttempt ProjectAttempt(IGrouping<string, ToolEvent> group, int ordinal)
    {
        var ordered = group.OrderBy(value => value.Event.Sequence).ToArray();
        var first = ordered[0];
        var last = ordered[^1];
        var completed = ordered.FirstOrDefault(value => value.Event.Type is FlowRunEventType.ToolCallCompleted or FlowRunEventType.ToolCallFailed);
        var acquisition = ordered.LastOrDefault(value => value.Event.Type == FlowRunEventType.ToolCallAcquisitionStarted);
        var attempt = ParseAttempt(group.Key) ?? ordinal;
        return new FlowRunToolAttempt(
            group.Key,
            attempt,
            Property(last.Event.Payload, "Outcome") ?? ToolStatus(last.Event.Type),
            first.Event.Timestamp,
            completed?.Event.Timestamp,
            Number(completed?.Event.Payload, "DurationMilliseconds"),
            Property(completed?.Event.Payload, "ErrorCode"),
            Property(completed?.Event.Payload, "FailureKind"),
            ordered.Where(value => value.Event.Type == FlowRunEventType.ToolCallGovernanceEvaluated)
                .Sum(value => ArrayLength(value.Event.Payload, "Governance")))
        {
            EstimatedResultTokens = PropertyValue(completed?.Event.Payload, "EstimatedResultTokens") is { ValueKind: JsonValueKind.Number } usage
                && usage.TryGetInt32(out var count) ? count : null,
            HasResponse = PropertyValue(completed?.Event.Payload, "HasResponse") is { ValueKind: JsonValueKind.True },
            AcquisitionId = Property(acquisition?.Event.Payload, "AcquisitionId"),
            AcquisitionFlowRunId = Property(acquisition?.Event.Payload, "AcquisitionFlowRunId")
        };
    }

    private static string ToolStatus(FlowRunEventType type) => type switch
    {
        FlowRunEventType.ToolCallStarted => "running",
        FlowRunEventType.ToolCallGovernanceEvaluated => "governed",
        FlowRunEventType.ToolCallAcquisitionStarted => "running",
        FlowRunEventType.ToolCallCompleted => "succeeded",
        FlowRunEventType.ToolCallFailed => "failed",
        _ => "unknown"
    };

    private static int? ParseAttempt(string invocationId)
    {
        const string marker = ":attempt:";
        var index = invocationId.LastIndexOf(marker, StringComparison.Ordinal);
        return index >= 0 && int.TryParse(invocationId[(index + marker.Length)..], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static string? Property(JsonElement? payload, string name) =>
        payload is { ValueKind: JsonValueKind.Object } value
        && value.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static JsonElement? PropertyValue(JsonElement? payload, string name) =>
        payload is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var property) ? property : null;

    private static double? Number(JsonElement? payload, string name) =>
        payload is { ValueKind: JsonValueKind.Object } value
        && value.TryGetProperty(name, out var property)
        && property.TryGetDouble(out var result)
            ? result
            : null;

    private static int ArrayLength(JsonElement? payload, string name) =>
        payload is { ValueKind: JsonValueKind.Object } value
        && value.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.Array
            ? property.GetArrayLength()
            : 0;

    private sealed record ToolEvent(FlowRunEvent Event, string? ToolCallId, string? InvocationId);
}
