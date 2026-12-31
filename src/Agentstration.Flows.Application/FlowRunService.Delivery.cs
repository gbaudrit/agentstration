using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public interface IFlowRunPayloadAccess
{
    Task<bool> CanReadAsync(ResourceAddress owner, string flowRunId, FlowRunScope reader, CancellationToken cancellationToken);
}

public interface IFlowRunOutputPresentation
{
    IReadOnlyList<string>? FullResponseProcessorIds => null;
    Task<FlowRun> PresentAsync(FlowRun run, FlowRunScope reader, CancellationToken cancellationToken);
    Task<IReadOnlyList<FlowRunEvent>> PresentEventsAsync(FlowRun run, FlowRunScope reader,
        IReadOnlyList<FlowRunEvent> events, long afterSequence, CancellationToken cancellationToken);
    Task DeleteAsync(FlowRun run, CancellationToken cancellationToken);
}

public sealed partial class FlowRunService
{
    public async Task<FlowRun> PresentAsync(FlowRun run, FlowRunScope reader, CancellationToken cancellationToken)
    {
        if (await CanPresentPayloadAsync(run, reader, cancellationToken))
            return outputPresentation is null ? run : await outputPresentation.PresentAsync(run, reader, cancellationToken);
        return run with
        {
            PayloadRedacted = true,
            Input = JsonSerializer.SerializeToElement<object?>(null),
            Output = null,
            OutputOutcome = null,
            RuntimeState = null,
            SecretInputs = [],
            ProcessOrigin = run.ProcessOrigin is { } origin ? origin with { Descriptor = null } : null,
            Error = SafeError(run.Error),
            Steps = run.Steps.Select(step => step with
            {
                DeclaredInput = null,
                ResolvedInput = null,
                Output = null,
                Logs = [],
                Artifacts = [],
                Process = step.Process is { } process
                    ? process with { Units = process.Units.Select(unit => unit with { Descriptor = null }).ToArray() } : null,
                Error = SafeError(step.Error)
            }).ToArray()
        };
    }

    public async Task<bool> CanPresentPayloadAsync(FlowRun run, FlowRunScope reader, CancellationToken cancellationToken)
    {
        if (run.Scope.ScopeRef != reader.ScopeRef || run.Scope.AccessScopeRef != reader.AccessScopeRef) return false;
        var current = run;
        for (var depth = 0; depth <= executionOptions.MaximumNestingDepth; depth++)
        {
            if (current.ProtectedPayloadOwner is { } owner)
                return payloadAccess is not null && await payloadAccess.CanReadAsync(owner,
                    current.ProtectedPayloadFlowRunId ?? current.Id, reader, cancellationToken);
            if (IsUnattributedProjection(current)) return false;
            if (current.ParentFlowRunId is not { } parent) return true;
            var stored = await repository.GetRunExactAsync(reader.ScopeRef, parent, cancellationToken);
            if (stored is null) return false;
            current = stored.Value;
        }
        return false;
    }

    public static async Task<bool> IsProtectedEventAsync(IFlowRepository repository, FlowRunEvent item, CancellationToken cancellationToken)
    {
        var stored = await repository.GetRunExactAsync(item.ScopeRef, item.RunId, cancellationToken);
        return stored is null || await HasProtectedPayloadsAsync(repository, stored.Value, cancellationToken);
    }

    public static async Task<bool> CanCaptureToolPayloadsAsync(IFlowRepository repository, FlowRun run, CancellationToken cancellationToken) =>
        !run.TransientPayloads && run.SecretInputs.Count == 0 &&
        !await HasProtectedPayloadsAsync(repository, run, cancellationToken);

    public static async Task<bool> HasProtectedPayloadsAsync(IFlowRepository repository, FlowRun run, CancellationToken cancellationToken)
    {
        for (var depth = 0; depth <= 64; depth++)
        {
            if (run.ProtectedPayloadOwner is not null || IsUnattributedProjection(run)) return true;
            if (run.ParentFlowRunId is not { } parent) return false;
            var stored = await repository.GetRunExactAsync(run.ExecutionScopeRef, parent, cancellationToken);
            if (stored is null) return true;
            run = stored.Value;
        }
        return true;
    }

    public async Task<IReadOnlyList<FlowRunEvent>> PresentEventsAsync(FlowRunScope scope, string runId, long afterSequence,
        CancellationToken cancellationToken)
    {
        var run = await RequiredAsync(runId, scope, cancellationToken);
        var events = await repository.ListRunEventsExactAsync(scope.ScopeRef, runId,
            outputPresentation is null ? afterSequence : 0, cancellationToken);
        if (!await CanPresentPayloadAsync(run.Value, scope, cancellationToken))
            return events.Where(item => item.Sequence > afterSequence).Select(item => item with { Payload = null }).ToArray();
        return outputPresentation is null ? events
            : await outputPresentation.PresentEventsAsync(run.Value, scope, events, afterSequence, cancellationToken);
    }

    private static bool IsUnattributedProjection(FlowRun run) =>
        run.WorkItemResourceId?.StartsWith("knowledge-projection:", StringComparison.Ordinal) == true;

    private static FlowRunError? SafeError(FlowRunError? error) => error is null ? null : new(error.Code, "");
}
