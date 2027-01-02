using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Console;

namespace Agentstration.Web.Components;

public sealed record InspectionToolCall(
    string CallId, string InvocationId, string Name, string? Agent, string? Step,
    string Status, DateTimeOffset StartedAt, double? DurationMilliseconds,
    int? EstimatedResultTokens, bool HasResponse, string? Arguments, string? Error, int Attempt = 1,
    string? Provider = null, string? ToolResource = null)
{
    public DateTimeOffset? CompletedAt { get; init; }
    public string? AcquisitionId { get; init; }
    public string? AcquisitionFlowRunId { get; init; }
    public IReadOnlyList<InspectionToolCall> RelayCalls { get; init; } = [];
}

internal sealed record InspectionModelCausality(RuntimeModelCall Call, InspectionToolCall[] Requested, InspectionToolCall[] Received);

public readonly record struct InspectionTokens(long? Input, long? Output, long? Total)
{
    public bool HasCounts => Input is not null || Output is not null || Total is not null;
    public bool IsComplete => Input is not null && Output is not null && Total is not null;

    public static InspectionTokens Sum(IEnumerable<InspectionTokens> counts) =>
        counts.Aggregate(default(InspectionTokens), (current, value) =>
            new(Add(current.Input, value.Input), Add(current.Output, value.Output), Add(current.Total, value.Total)));

    private static long? Add(long? left, long? right) => left is null ? right : right is null ? left : left.Value + right.Value;
}

public sealed record InspectionTokenRow(
    string Key, string Label, DateTimeOffset At, InspectionTokens Tokens = default,
    string? Agent = null, string? Status = null, string? Link = null,
    IReadOnlyList<InspectionToolCall>? ToolAttempts = null, IReadOnlyList<InspectionTokenRow>? Children = null,
    bool LocalizeLabel = false, bool ExpectsUsage = false, string? Model = null, Guid? ModelToolInput = null, Guid? ModelPrompt = null)
{
    public long? Cumulative { get; init; }
    public ModelOutputSelection? OutputFormat { get; init; }
}

public static class ExecutionInspectionProjection
{
    internal static IEnumerable<InspectionToolCall[]> GroupToolAttempts(IEnumerable<InspectionToolCall> calls) =>
        calls.OrderBy(call => call.StartedAt).ThenBy(call => call.Attempt)
            .GroupBy(call => (call.CallId, call.Step, call.Agent))
            .Select(group => group.ToArray());

    public static IReadOnlyList<InspectionToolCall> RuntimeTools(RuntimeRun run, IReadOnlyList<RuntimeRunEvent> events)
    {
        var attempts = RuntimeAttempts(run, events).Select(tool => InspectRuntimeTool(run, tool)).ToArray();
        var identities = attempts.Select(attempt => (attempt.CallId, attempt.InvocationId)).ToHashSet();
        var links = attempts.Select(attempt => (Attempt: attempt, Parent: RelayParent(attempt))).ToArray();
        var children = links.ToLookup(link => link.Parent, link => link.Attempt);

        return links.Where(link => link.Parent is not { } parent || !identities.Contains(parent))
            .Select(link => AttachChildren(link.Attempt)).ToArray();

        InspectionToolCall AttachChildren(InspectionToolCall attempt)
        {
            var nested = children[(attempt.CallId, attempt.InvocationId)].Select(AttachChildren).ToArray();
            return nested.Length == 0 ? attempt : attempt with { RelayCalls = nested };
        }
    }

    private static (string CallId, string InvocationId)? RelayParent(InspectionToolCall attempt)
    {
        // The relay executor appends the same publication suffix to both identifiers.
        const string marker = ":relay:";
        var index = attempt.InvocationId.LastIndexOf(marker, StringComparison.Ordinal);
        if (index <= 0 || !Guid.TryParseExact(attempt.InvocationId.AsSpan(index + marker.Length), "N", out _))
            return null;

        var suffix = attempt.InvocationId.AsSpan(index);
        if (attempt.CallId.Length <= suffix.Length || !attempt.CallId.AsSpan().EndsWith(suffix, StringComparison.Ordinal))
            return null;

        return (attempt.CallId[..^suffix.Length], attempt.InvocationId[..index]);
    }

    internal static ExecutionTimingSpan ToolTiming(InspectionToolCall attempt, string? label = null) =>
        new(attempt.InvocationId, label ?? attempt.Name, attempt.StartedAt, attempt.CompletedAt,
            attempt.DurationMilliseconds, attempt.Status, attempt.RelayCalls.Select(child => ToolTiming(child)).ToArray());

    private static IEnumerable<RuntimeToolCall> RuntimeAttempts(RuntimeRun run, IReadOnlyList<RuntimeRunEvent> events) =>
        run.Status.ToolCalls.Concat(events.Select(value => value.ToolCall).OfType<RuntimeToolCall>())
            .GroupBy(tool => (tool.Id, tool.InvocationId)).Select(group => group.Last())
            .OrderBy(tool => tool.StartedAt);

    private static InspectionToolCall InspectRuntimeTool(RuntimeRun run, RuntimeToolCall tool) =>
        new(tool.Id, tool.InvocationId, tool.Name, tool.AgentName ?? run.Properties.Agent.ResourceId, null,
            tool.State.ToString(), tool.StartedAt, tool.DurationMilliseconds, tool.EstimatedResultTokens, tool.HasResponse,
            tool.Arguments, tool.Error, tool.Attempt, tool.ProviderId, tool.ToolId)
        { CompletedAt = tool.CompletedAt, AcquisitionId = tool.AcquisitionId, AcquisitionFlowRunId = tool.AcquisitionFlowRunId };

    internal static (InspectionModelCausality[] Calls, InspectionToolCall[] Unlinked) RuntimeCausality(
        RuntimeRun run, IReadOnlyList<RuntimeRunEvent> events)
    {
        var ordered = events.OrderBy(entry => entry.Sequence).ThenBy(entry => entry.Timestamp).ToArray();
        var models = ordered.Where(entry => entry.ModelCall is not null).DistinctBy(entry => entry.ModelCall!.Id).ToArray();
        var toolEvents = ordered.Where(entry => entry.ToolCall is not null)
            .ToLookup(entry => (entry.ToolCall!.Id, entry.ToolCall.InvocationId));
        var attempts = RuntimeAttempts(run, ordered).Select(tool =>
        {
            var lifecycle = toolEvents[(tool.Id, tool.InvocationId)];
            var start = lifecycle.FirstOrDefault(entry => entry.Kind == RuntimeRunEventKind.ToolCallStarted)?.Sequence;
            var end = lifecycle.LastOrDefault(entry => entry.Kind is RuntimeRunEventKind.ToolCallCompleted or RuntimeRunEventKind.ToolCallFailed);
            var modelCallId = tool.ModelToolCallId ?? (Guid.TryParse(tool.Id, out var id) ? (Guid?)id : null);
            return (Tool: tool, CallId: modelCallId, Start: start,
                CompletedAt: tool.CompletedAt ?? end?.Timestamp ?? tool.StartedAt, CompletedSequence: end?.Sequence ?? start);
        }).OrderBy(attempt => attempt.Tool.StartedAt).ThenBy(attempt => attempt.Start).ToArray();
        var linked = new HashSet<(string CallId, string InvocationId)>();
        var calls = new List<InspectionModelCausality>(models.Length);
        for (var index = 0; index < models.Length; index++)
        {
            var entry = models[index];
            var call = entry.ModelCall!;
            var next = models.ElementAtOrDefault(index + 1);
            // A provider can reuse a call ID in a later round. Assign attempts using the
            // recorded invocation start and the boundaries of this model response.
            var requested = attempts.Where(attempt => attempt.CallId is { } id && call.RequestedToolCallIds.Contains(id)
                && (attempt.Start is > 0 && entry.Sequence > 0
                    ? attempt.Start > entry.Sequence && (next is null || attempt.Start < next.Sequence)
                    : attempt.Tool.StartedAt >= entry.Timestamp && (next is null || attempt.Tool.StartedAt < next.ModelCall!.StartedAt)))
                .Select(attempt => InspectRuntimeTool(run, attempt.Tool)).ToArray();

            var received = attempts.Where(attempt => attempt.CallId is { } id && call.ReceivedToolCallIds.Contains(id)
                && attempt.Tool.State.IsTerminal()
                && attempt.CompletedAt <= call.StartedAt
                && (attempt.CompletedSequence is not { } sequence || entry.Sequence == 0 || sequence < entry.Sequence))
                .GroupBy(attempt => attempt.CallId)
                .Select(group => InspectRuntimeTool(run, group.MaxBy(attempt => (attempt.CompletedAt, attempt.CompletedSequence)).Tool))
                .ToArray();

            foreach (var tool in requested.Concat(received)) linked.Add((tool.CallId, tool.InvocationId));
            calls.Add(new(call, requested, received));
        }

        var unlinked = attempts.Where(attempt => !linked.Contains((attempt.Tool.Id, attempt.Tool.InvocationId)))
            .Select(attempt => InspectRuntimeTool(run, attempt.Tool)).ToArray();
        return (calls.OrderBy(model => model.Call.StartedAt).ToArray(), unlinked);
    }

    public static IReadOnlyList<InspectionToolCall> FlowTools(IReadOnlyList<FlowRunEvent> events) =>
        events.Where(entry => entry.Type is FlowRunEventType.ToolCallStarted or FlowRunEventType.ToolCallGovernanceEvaluated
                or FlowRunEventType.ToolCallAcquisitionStarted
                or FlowRunEventType.ToolCallCompleted or FlowRunEventType.ToolCallFailed)
            .Select(entry => (Entry: entry, Call: ReadString(entry.Payload, "ToolCallId"),
                Invocation: ReadString(entry.Payload, "InvocationId")))
            .Where(item => item.Call is not null && item.Invocation is not null)
            .GroupBy(item => item.Call!, StringComparer.Ordinal)
            .SelectMany(call => call.GroupBy(item => item.Invocation!, StringComparer.Ordinal)
                .Select((attempt, index) =>
                {
                    var ordered = attempt.OrderBy(item => item.Entry.Sequence).Select(item => item.Entry).ToArray();
                    var first = ordered[0];
                    var latest = ordered[^1];
                    var payload = latest.Payload;
                    var acquisition = ordered.LastOrDefault(entry => entry.Type == FlowRunEventType.ToolCallAcquisitionStarted);
                    return new InspectionToolCall(call.Key, attempt.Key,
                        ReadString(payload, "ToolName") ?? ReadString(first.Payload, "ToolName") ?? call.Key,
                        ReadString(first.Payload, "AgentName") ?? ReadString(first.Payload, "AgentId"),
                        first.StepId, ReadString(payload, "Outcome") ?? "running", first.Timestamp,
                        ReadDouble(payload, "DurationMilliseconds"),
                        (int?)ReadDouble(payload, "EstimatedResultTokens"),
                        Property(payload, "HasResponse") is { ValueKind: JsonValueKind.True },
                        ReadString(payload, "Arguments") ?? ReadString(first.Payload, "Arguments"),
                        ReadString(payload, "Error"), index + 1, ReadString(first.Payload, "ProviderId"),
                        QualifiedTool(ReadString(first.Payload, "ToolId"), ReadString(first.Payload, "ToolNamespace")))
                    {
                        AcquisitionId = ReadString(acquisition?.Payload, "AcquisitionId"),
                        AcquisitionFlowRunId = ReadString(acquisition?.Payload, "AcquisitionFlowRunId")
                    };
                })).OrderBy(item => item.StartedAt).ToArray();

    public static IReadOnlyList<InspectionToolCall> CausalTools(FlowRunCausalityNode node) =>
        node.ToolCalls.SelectMany(tool => tool.Attempts.Select(attempt => new InspectionToolCall(
            tool.LogicalCallId, attempt.InvocationId, tool.ToolName ?? tool.ToolId ?? tool.LogicalCallId,
            tool.AgentName ?? node.AgentExecutions.FirstOrDefault(agent => agent.StepName == tool.StepName)?.AgentResourceId,
            tool.StepName, attempt.Status, attempt.StartedAt, attempt.DurationMilliseconds,
            attempt.EstimatedResultTokens, attempt.HasResponse, null, attempt.ErrorCode, attempt.Attempt, tool.ProviderId,
            QualifiedTool(tool.ToolId, tool.ToolNamespace))
        { AcquisitionId = attempt.AcquisitionId, AcquisitionFlowRunId = attempt.AcquisitionFlowRunId }))
            .OrderBy(tool => tool.StartedAt).ToArray();

    public static IReadOnlyList<InspectionTokenRow> RuntimeRows(RuntimeRun run, IReadOnlyList<RuntimeRunEvent> events,
        IReadOnlyList<InspectionToolCall> tools)
    {
        var rows = events.Where(entry => entry.ModelCall is not null).DistinctBy(entry => entry.ModelCall!.Id)
            .Select(entry =>
            {
                var call = entry.ModelCall!;
                return ModelRow(call.Id, entry.Timestamp, call.AgentName, call.RequestedTools, call.ReceivedToolResults,
                    call.Succeeded, new(call.Usage.InputTokens, call.Usage.OutputTokens, call.Usage.TotalTokens), call.Model, call.HasToolInput, call.HasPrompt,
                    call.IsOutputCorrection)
                    with
                { OutputFormat = call.OutputFormat };
            }).Concat(GroupToolAttempts(tools).Select(ToolRow)).ToList();
        rows.Add(new("start", "RunStarted", run.Status.StartedAt ?? run.Status.CreatedAt, LocalizeLabel: true));
        if (run.Status.CompletedAt is { } completed)
            rows.Add(new("end", "RunEnded", completed, Status: run.Status.State.ToString(), LocalizeLabel: true));
        return WithCumulative(rows.OrderBy(row => row.At).ToArray());
    }

    public static IReadOnlyList<InspectionTokenRow> FlowRows(FlowRun run, IReadOnlyList<FlowRunEvent> events,
        IReadOnlyList<InspectionToolCall> tools, IReadOnlyList<FlowRunCausalityNode> children,
        Func<string, string> stepLink, Func<string, string> childLink)
    {
        var calls = events.Select(entry => (Entry: entry, Call: FlowModelCall.Read(entry)))
            .Where(item => item.Call is not null).DistinctBy(item => item.Call!.Id)
            .Select(item =>
            {
                var call = item.Call!;
                var row = ModelRow(call.Id, item.Entry.Timestamp, call.AgentName,
                    call.RequestedTools, call.ReceivedToolResults, call.Succeeded,
                    new(call.Usage.InputTokens, call.Usage.OutputTokens, call.Usage.TotalTokens), call.Model, call.HasToolInput, call.HasPrompt,
                    call.IsOutputCorrection);
                return (Step: item.Entry.StepId ?? string.Empty, Row: row with
                {
                    OutputFormat = call.OutputFormat is { ValueKind: JsonValueKind.Object } evidence
                        ? evidence.Deserialize<ModelOutputSelection>(ActivityJson) : null
                });
            });
        var details = calls.Concat(GroupToolAttempts(tools).Select(attempts => (attempts[0].Step ?? string.Empty, ToolRow(attempts))))
            .Concat(children.Where(child => child.ParentFlowRunId == run.Id).DistinctBy(child => child.FlowRunId).Select(child =>
            {
                var total = child.TokenUsage?.Inclusive;
                return (child.ParentStepName ?? string.Empty, new InspectionTokenRow(
                    $"child-{child.FlowRunId}", child.FlowId.Value, child.CompletedAt ?? child.CreatedAt,
                    new(total?.InputTokens, total?.OutputTokens, total?.TotalTokens),
                    Status: child.Status.ToString(), Link: childLink(child.FlowRunId)));
            })).ToLookup(item => item.Item1, item => item.Item2, StringComparer.Ordinal);

        var rows = run.Steps.Select(step =>
        {
            var stepDetails = details[step.StepName].OrderBy(row => row.At).ToArray();
            var hasModelCalls = stepDetails.Any(row => row.ExpectsUsage);
            var saved = hasModelCalls ? default : new InspectionTokens(step.Usage?.InputTokens, step.Usage?.OutputTokens, step.Usage?.TotalTokens);
            if (saved.HasCounts && stepDetails.Length > 0)
                stepDetails = [new($"saved-{step.StepName}", "SavedStepUsage",
                    step.CompletedAt ?? step.StartedAt ?? run.CreatedAt, saved, LocalizeLabel: true), .. stepDetails];
            return new InspectionTokenRow($"step-{step.StepName}", FlowRunInspection.StepLabel(run, step.StepName),
                step.StartedAt ?? step.CompletedAt ?? DateTimeOffset.MaxValue,
                stepDetails.Length == 0 ? saved : InspectionTokens.Sum(stepDetails.Select(row => row.Tokens)),
                step.AgentResourceId ?? stepDetails.FirstOrDefault(row => row.ExpectsUsage)?.Agent,
                step.Status.ToString(), stepLink(step.StepName), Children: stepDetails);
        }).ToList();
        var known = run.Steps.Select(step => step.StepName).ToHashSet(StringComparer.Ordinal);
        foreach (var group in details.Where(group => !known.Contains(group.Key)))
        {
            var values = group.OrderBy(row => row.At).ToArray();
            rows.Add(new($"extra-{group.Key}", group.Key.Length == 0 ? "Unassigned" : group.Key, values[0].At,
                InspectionTokens.Sum(values.Select(row => row.Tokens)), Children: values, LocalizeLabel: group.Key.Length == 0));
        }

        return WithCumulative(rows.OrderBy(row => row.At).ToArray());
    }

    private static IReadOnlyList<InspectionTokenRow> WithCumulative(IReadOnlyList<InspectionTokenRow> rows)
    {
        var measured = rows.SelectMany(row => row.Children is { Count: > 0 } children ? children : [row])
            .Where(row => row.Tokens.Total is not null).OrderBy(row => row.At);
        var cumulative = new Dictionary<string, long>(StringComparer.Ordinal);
        long total = 0;
        foreach (var row in measured)
        {
            total += row.Tokens.Total!.Value;
            cumulative[row.Key] = total;
        }
        return rows.Select(row =>
        {
            if (row.Children is not { Count: > 0 } children)
                return row with { Cumulative = cumulative.TryGetValue(row.Key, out var value) ? value : null };
            var updated = children.Select(child => child with
            { Cumulative = cumulative.TryGetValue(child.Key, out var value) ? value : null }).ToArray();
            return row with { Children = updated, Cumulative = updated.Max(child => child.Cumulative) };
        }).ToArray();
    }

    public static IReadOnlyList<FlowRunEvent> RuntimeActivity(RuntimeRun run, IReadOnlyList<RuntimeRunEvent> events) => events
        .Select(entry => RuntimeActivityEvent(run, entry)).OfType<FlowRunEvent>().ToArray();

    private static readonly JsonSerializerOptions ActivityJson = new(JsonSerializerDefaults.Web);

    private static FlowRunEvent? RuntimeActivityEvent(RuntimeRun run, RuntimeRunEvent entry)
    {
        var type = entry.Kind switch
        {
            _ when entry.DeferredTool is not null => entry.State switch
            {
                RuntimeRunState.WaitingForTool => FlowRunEventType.StepProgressChanged,
                RuntimeRunState.Running => FlowRunEventType.FlowRunResumed,
                _ => entry.DeferredTool.ErrorCode is null ? FlowRunEventType.ToolCallCompleted : FlowRunEventType.ToolCallFailed
            },
            RuntimeRunEventKind.RunCreated => FlowRunEventType.FlowRunCreated,
            RuntimeRunEventKind.StatusChanged when entry.State == RuntimeRunState.Running => FlowRunEventType.FlowRunStarted,
            RuntimeRunEventKind.StepStarted => FlowRunEventType.StepRunStarted,
            RuntimeRunEventKind.StepCompleted => FlowRunEventType.StepRunCompleted,
            RuntimeRunEventKind.ResponseDelta => FlowRunEventType.StepOutputDelta,
            RuntimeRunEventKind.ToolCallStarted when entry.ToolCall is not null => FlowRunEventType.ToolCallStarted,
            RuntimeRunEventKind.ToolCallGovernanceEvaluated when entry.ToolCall is not null => FlowRunEventType.ToolCallGovernanceEvaluated,
            RuntimeRunEventKind.ToolCallCompleted when entry.ToolCall is not null => FlowRunEventType.ToolCallCompleted,
            RuntimeRunEventKind.ToolCallFailed when entry.ToolCall is not null => FlowRunEventType.ToolCallFailed,
            RuntimeRunEventKind.ModelCallCompleted => FlowRunEventType.ModelCallCompleted,
            RuntimeRunEventKind.RunCompleted when entry.State == RuntimeRunState.Failed => FlowRunEventType.FlowRunFailed,
            RuntimeRunEventKind.RunCompleted when entry.State == RuntimeRunState.Cancelled => FlowRunEventType.FlowRunCancelled,
            RuntimeRunEventKind.RunCompleted when entry.State == RuntimeRunState.TimedOut => FlowRunEventType.FlowRunTimedOut,
            RuntimeRunEventKind.RunCompleted => FlowRunEventType.FlowRunCompleted,
            _ => (FlowRunEventType?)null
        };
        if (type is null) return null;
        JsonElement? payload = null;
        if (entry.ModelCall is { } model) payload = JsonSerializer.SerializeToElement(model, ActivityJson);
        else if (entry.ToolCall is { } tool) payload = JsonSerializer.SerializeToElement(new { ToolName = tool.Name, tool.AgentName });
        else if (type == FlowRunEventType.FlowRunFailed && run.Status.ErrorCode is { Length: > 0 } code)
            payload = JsonSerializer.SerializeToElement(new { errorCode = code, message = run.Status.Error ?? entry.Content }, ActivityJson);
        else if ((entry.Content ?? (entry.Kind == RuntimeRunEventKind.RunCompleted ? run.Status.Error : null)) is { } content)
            payload = JsonSerializer.SerializeToElement(content);
        return new FlowRunEvent(entry.ScopeRef, entry.RunId, entry.Sequence, type.Value, run.Properties.Agent.ResourceId, payload, entry.Timestamp);
    }

    private static InspectionTokenRow ToolRow(InspectionToolCall[] attempts)
    {
        var first = attempts[0];
        return new($"tool-{first.CallId}:{first.InvocationId}", first.Name, first.StartedAt, ToolAttempts: attempts);
    }

    private static InspectionTokenRow ModelRow(Guid id, DateTimeOffset completedAt, string agent, bool requested, bool received,
        bool succeeded, InspectionTokens counts, string? model, bool hasToolInput, bool hasPrompt, bool isOutputCorrection) =>
        new($"model-{id}", (isOutputCorrection, requested, received) switch
        {
            (true, _, _) => "ModelCorrectionRequest",
            (false, true, true) => "ModelAfterAndRequestsTool",
            (false, true, false) => "ModelRequestsTool",
            (false, false, true) => "ModelAfterTool",
            _ => "ModelCall"
        }, completedAt, counts, agent, succeeded ? "Succeeded" : "Failed", LocalizeLabel: true, ExpectsUsage: true, Model: model, ModelToolInput: hasToolInput ? id : null, ModelPrompt: hasPrompt ? id : null);

    private static JsonElement? Property(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } payload && payload.TryGetProperty(name, out var value) ? value : null;

    private static string? QualifiedTool(string? tool, string? space) =>
        string.IsNullOrEmpty(space) || tool is null ? tool : $"{space}/{tool}";

    private static string? ReadString(JsonElement? element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static double? ReadDouble(JsonElement? element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;
}
