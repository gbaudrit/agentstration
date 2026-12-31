using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed class ToolExecutionPipeline : IToolExecutionPipeline
{
    private readonly IToolInvoker invoker;
    private readonly IReadOnlyList<IToolExecutionHook> localHooks;
    private readonly IToolExecutionHookResolver hookResolver;
    private readonly IReadOnlyList<IToolExecutionEventSink> eventSinks;
    private readonly TimeProvider timeProvider;
    private readonly ToolExecutionCaptureOptions captureOptions;

    public ToolExecutionPipeline(IToolInvoker invoker)
        : this(invoker, [], EmptyToolExecutionHookResolver.Instance, [], TimeProvider.System) { }

    public ToolExecutionPipeline(
        IToolInvoker invoker,
        IEnumerable<IToolExecutionEventSink> eventSinks,
        TimeProvider timeProvider)
        : this(invoker, [], EmptyToolExecutionHookResolver.Instance, eventSinks, timeProvider) { }

    public ToolExecutionPipeline(
        IToolInvoker invoker,
        IEnumerable<IToolExecutionHook> hooks,
        IEnumerable<IToolExecutionEventSink> eventSinks,
        TimeProvider timeProvider)
        : this(invoker, hooks, EmptyToolExecutionHookResolver.Instance, eventSinks, timeProvider) { }

    public ToolExecutionPipeline(
        IToolInvoker invoker,
        IEnumerable<IToolExecutionHook> hooks,
        IToolExecutionHookResolver hookResolver,
        IEnumerable<IToolExecutionEventSink> eventSinks,
        TimeProvider timeProvider,
        ToolExecutionCaptureOptions? captureOptions = null)
    {
        this.invoker = invoker;
        localHooks = OrderHooks(hooks);
        this.hookResolver = hookResolver;
        this.eventSinks = eventSinks.ToArray();
        this.timeProvider = timeProvider;
        this.captureOptions = captureOptions ?? new();
        this.captureOptions.Validate();
    }

    public async ValueTask<JsonElement?> ExecuteAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default) =>
        (await ExecuteDetailedAsync(context, cancellationToken)).Output;

    public async ValueTask<ToolInvocationResult> ExecuteDetailedAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.ToolCallId);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.InvocationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.ToolId);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.ToolName);
        var mayInspect = !context.TransientPayloads && !context.HasSensitiveArguments
            && context.OwnerKind is ToolExecutionOwnerKind.RuntimeRun or ToolExecutionOwnerKind.FlowRun;
        var retainResponse = mayInspect && (context.PersistResponse ?? captureOptions.PersistResponses);
        using var captureReads = retainResponse && !RuntimeDocumentReadCapture.IsActive ? RuntimeDocumentReadCapture.Begin() : null;
        var observationStart = RuntimeDocumentReadCapture.StartToolCapture(context);
        var startedAt = timeProvider.GetUtcNow();
        await PublishAsync(new ToolExecutionStarted(context, startedAt), cancellationToken);
        ToolInvocationResult result;
        DateTimeOffset? completionTimestamp = null;
        var enteredHooks = new List<IToolExecutionHook>();
        var evaluations = new List<ToolExecutionHookEvaluation>();
        var terminalHooksInvoked = false;
        var dispatchFailed = false;
        try
        {
            IReadOnlyList<IToolExecutionHook> hooks;
            try
            {
                var resolvedHooks = await hookResolver.ResolveAsync(context, cancellationToken)
                    ?? throw new InvalidOperationException("The Tool execution hook resolver returned no collection.");
                hooks = OrderHooks(localHooks.Concat(resolvedHooks));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new ToolExecutionHookException("hook-resolver", "resolve", exception);
            }
            enteredHooks.Capacity = hooks.Count;
            foreach (var hook in hooks)
            {
                enteredHooks.Add(hook);
                ToolExecutionHookDecision decision;
                try
                {
                    decision = await hook.BeforeInvokeAsync(context, cancellationToken)
                        ?? throw new InvalidOperationException("A Tool execution hook returned no decision.");
                }
                catch (Exception exception) when (exception is not ToolExecutionDeniedException and not OperationCanceledException)
                {
                    evaluations.Add(new ToolExecutionHookEvaluation(
                        hook.Identity,
                        ToolExecutionHookEvaluationKind.Failed,
                        "tool_execution_hook_failed"));
                    await PublishGovernanceAsync(context, evaluations, CancellationToken.None);
                    throw new ToolExecutionHookException(hook.Id, "before-invoke", exception);
                }
                catch (OperationCanceledException)
                {
                    evaluations.Add(new ToolExecutionHookEvaluation(
                        hook.Identity,
                        ToolExecutionHookEvaluationKind.Failed,
                        "tool_execution_cancelled"));
                    await PublishGovernanceAsync(context, evaluations, CancellationToken.None);
                    throw;
                }
                if (decision.Kind == ToolExecutionHookDecisionKind.Deny)
                {
                    evaluations.Add(new ToolExecutionHookEvaluation(
                        hook.Identity,
                        ToolExecutionHookEvaluationKind.Denied,
                        decision.Code ?? "tool_execution_denied"));
                    await PublishGovernanceAsync(context, evaluations, cancellationToken);
                    throw new ToolExecutionDeniedException(
                        hook.Id,
                        decision.Code ?? "tool_execution_denied",
                        decision.Message ?? $"Tool execution was denied by hook '{hook.Id}'.");
                }
                if (decision.Kind != ToolExecutionHookDecisionKind.Allow)
                {
                    evaluations.Add(new ToolExecutionHookEvaluation(
                        hook.Identity,
                        ToolExecutionHookEvaluationKind.Failed,
                        "tool_execution_hook_failed"));
                    await PublishGovernanceAsync(context, evaluations, cancellationToken);
                    throw new ToolExecutionHookException(
                        hook.Id,
                        "before-invoke",
                        new InvalidOperationException($"Unsupported Tool execution hook decision '{decision.Kind}'."));
                }
                evaluations.Add(new ToolExecutionHookEvaluation(
                    hook.Identity,
                    ToolExecutionHookEvaluationKind.Allowed));
            }
            await PublishGovernanceAsync(context, evaluations, cancellationToken);
            EnsureAuthorityAttemptActive();
            if (context.DispatchGate is { } gate)
            {
                await invoker.ValidateAsync(context, cancellationToken);
                result = await gate.DispatchAsync(async token =>
                {
                    try
                    {
                        EnsureAuthorityAttemptActive();
                        var invoked = await invoker.InvokeDetailedAsync(context, token);
                        EnsureAuthorityAttemptActive();
                        return invoked;
                    }
                    catch (Exception exception)
                    {
                        // A dispatch gate may recover with a separately governed physical attempt.
                        // Close this attempt before handing its failure back to the gate.
                        dispatchFailed = true;
                        await ReportFailureAsync(exception);
                        throw;
                    }
                }, cancellationToken);
                if (dispatchFailed) return result;
            }
            else result = await invoker.InvokeDetailedAsync(context, cancellationToken);
            var succeededAt = timeProvider.GetUtcNow();
            EnsureAuthorityAttemptActive(succeededAt);
            terminalHooksInvoked = true;
            completionTimestamp = succeededAt;
            await NotifyHooksAsync(
                enteredHooks,
                context,
                new ToolExecutionOutcome(ToolExecutionOutcomeKind.Succeeded, succeededAt, succeededAt - startedAt),
                cancellationToken);
        }
        catch (Exception exception)
        {
            if (!dispatchFailed) await ReportFailureAsync(exception);
            throw;
        }
        var completedAt = completionTimestamp ?? timeProvider.GetUtcNow();
        var completedEvent = new ToolExecutionCompleted(context, completedAt, completedAt - startedAt);
        if (mayInspect)
        {
            var content = result.Output?.GetRawText() ?? "null";
            var estimate = (int)((System.Text.Encoding.UTF8.GetByteCount(content) + 3L) / 4);
            completedEvent = completedEvent with { EstimatedResultTokens = estimate };
            if (retainResponse)
            {
                var query = result.Output is { } output
                    ? RuntimeDocumentReadCapture.CaptureQuerySource(output, observationStart) : default;
                completedEvent = completedEvent with
                {
                    Response = ToolResponseCapture.Bounded(content, captureOptions.MaximumResponseLength),
                    RequiresQuerySource = query.Required,
                    QuerySource = query.Source
                };
            }
        }
        await PublishAsync(completedEvent, cancellationToken);
        return result;

        async ValueTask ReportFailureAsync(Exception exception)
        {
            var failedAt = timeProvider.GetUtcNow();
            var failureMessage = context.HasSensitiveArguments ? "Sensitive Tool execution failed."
                : context.RedactFailureDetails ? "Tool execution failed." : exception.Message;
            var failure = Failure(exception);
            if (!terminalHooksInvoked)
            {
                try
                {
                    await NotifyHooksAsync(
                        enteredHooks,
                        context,
                        new ToolExecutionOutcome(
                            failure.Outcome,
                            failedAt,
                            failedAt - startedAt,
                            exception.GetType().FullName ?? exception.GetType().Name,
                            failure.Code,
                            failureMessage),
                        CancellationToken.None);
                }
                catch (Exception hookException)
                {
                    exception.Data["Agentstration.ToolExecutionTerminalHookError"] = hookException.Message;
                }
            }
            try
            {
                await PublishAsync(new ToolExecutionFailed(
                    context,
                    failedAt,
                    failedAt - startedAt,
                    exception.GetType().FullName ?? exception.GetType().Name,
                    failureMessage,
                    failure.Kind == ToolExecutionFailureKind.Cancelled)
                {
                    FailureKind = failure.Kind,
                    ErrorCode = failure.Code
                }, CancellationToken.None);
            }
            catch (Exception projectionException)
            {
                exception.Data["Agentstration.ToolExecutionProjectionError"] = projectionException.Message;
            }
        }

        void EnsureAuthorityAttemptActive(DateTimeOffset? timestamp = null)
        {
            if (!context.UsesAuthorityAttemptBudget || context.InvocationOwner is not { } owner) return;
            cancellationToken.ThrowIfCancellationRequested();
            if ((timestamp ?? timeProvider.GetUtcNow()) >= owner.ExpiresAt)
                throw new OperationCanceledException(cancellationToken);
        }
    }

    public async ValueTask ValidateAsync(ToolExecutionContext context, CancellationToken cancellationToken = default)
    {
        _ = await ValidateGovernanceAsync(context, cancellationToken);
        await invoker.ValidateAsync(context, cancellationToken);
    }

    public async ValueTask<ToolExecutionSimulation> SimulateAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var evaluations = await ValidateGovernanceAsync(context, cancellationToken);
        var result = await invoker.SimulateDetailedAsync(context, cancellationToken);
        return new ToolExecutionSimulation(evaluations, result.Output);
    }

    private async ValueTask<IReadOnlyList<ToolExecutionHookEvaluation>> ValidateGovernanceAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ValidateContext(context);
        var hooks = await ResolveHooksAsync(context, cancellationToken);
        var evaluations = new List<ToolExecutionHookEvaluation>(hooks.Count);
        foreach (var hook in hooks)
        {
            ToolExecutionHookDecision decision;
            try
            {
                decision = await hook.BeforeInvokeAsync(context, cancellationToken)
                    ?? throw new InvalidOperationException("A Tool execution hook returned no decision.");
            }
            catch (Exception exception) when (exception is not ToolExecutionDeniedException and not OperationCanceledException)
            {
                throw new ToolExecutionHookException(hook.Id, "simulate", exception);
            }
            if (decision.Kind == ToolExecutionHookDecisionKind.Deny)
            {
                evaluations.Add(new ToolExecutionHookEvaluation(
                    hook.Identity,
                    ToolExecutionHookEvaluationKind.Denied,
                    decision.Code ?? "tool_execution_denied"));
                throw new ToolExecutionDeniedException(
                    hook.Id,
                    decision.Code ?? "tool_execution_denied",
                    decision.Message ?? $"Tool execution was denied by hook '{hook.Id}'.");
            }
            if (decision.Kind != ToolExecutionHookDecisionKind.Allow)
                throw new ToolExecutionHookException(
                    hook.Id,
                    "simulate",
                    new InvalidOperationException($"Unsupported Tool execution hook decision '{decision.Kind}'."));
            evaluations.Add(new ToolExecutionHookEvaluation(hook.Identity, ToolExecutionHookEvaluationKind.Allowed));
        }
        return evaluations;
    }

    private static IReadOnlyList<IToolExecutionHook> OrderHooks(IEnumerable<IToolExecutionHook> hooks)
    {
        ArgumentNullException.ThrowIfNull(hooks);
        var ordered = hooks.OrderBy(hook => hook.Order).ThenBy(hook => hook.Id, StringComparer.Ordinal).ToArray();
        foreach (var hook in ordered)
            ArgumentException.ThrowIfNullOrWhiteSpace(hook.Id);
        var duplicate = ordered.GroupBy(hook => hook.Id, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Tool execution hook id '{duplicate.Key}' is registered more than once.");
        return ordered;
    }

    private async ValueTask<IReadOnlyList<IToolExecutionHook>> ResolveHooksAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var resolvedHooks = await hookResolver.ResolveAsync(context, cancellationToken)
                ?? throw new InvalidOperationException("The Tool execution hook resolver returned no collection.");
            return OrderHooks(localHooks.Concat(resolvedHooks));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new ToolExecutionHookException("hook-resolver", "resolve", exception);
        }
    }

    private static void ValidateContext(ToolExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.ToolCallId);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.InvocationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.ToolId);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.ToolName);
    }

    private static async ValueTask NotifyHooksAsync(
        IReadOnlyList<IToolExecutionHook> enteredHooks,
        ToolExecutionContext context,
        ToolExecutionOutcome outcome,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        for (var index = enteredHooks.Count - 1; index >= 0; index--)
        {
            var hook = enteredHooks[index];
            try
            {
                await hook.AfterInvokeAsync(context, outcome, cancellationToken);
            }
            catch (Exception exception)
            {
                failure ??= exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                    ? exception
                    : new ToolExecutionHookException(hook.Id, "after-invoke", exception);
            }
        }
        if (failure is not null) throw failure;
    }

    private static (ToolExecutionFailureKind Kind, ToolExecutionOutcomeKind Outcome, string? Code) Failure(Exception exception) => exception switch
    {
        OperationCanceledException => (ToolExecutionFailureKind.Cancelled, ToolExecutionOutcomeKind.Cancelled, null),
        ToolExecutionDeniedException denied => (ToolExecutionFailureKind.Denied, ToolExecutionOutcomeKind.Denied, denied.Code),
        ToolExecutionHookException => (ToolExecutionFailureKind.Hook, ToolExecutionOutcomeKind.Failed, "tool_execution_hook_failed"),
        IPublicToolDiagnostic { IsPublicDiagnostic: true } diagnostic => (ToolExecutionFailureKind.Provider, ToolExecutionOutcomeKind.Failed, diagnostic.Code),
        _ => (ToolExecutionFailureKind.Provider, ToolExecutionOutcomeKind.Failed, null)
    };

    private async ValueTask PublishAsync(ToolExecutionLifecycleEvent executionEvent, CancellationToken cancellationToken)
    {
        foreach (var sink in eventSinks)
            await sink.PublishAsync(executionEvent, cancellationToken);
    }

    private async ValueTask PublishGovernanceAsync(
        ToolExecutionContext context,
        IReadOnlyList<ToolExecutionHookEvaluation> evaluations,
        CancellationToken cancellationToken)
    {
        try
        {
            await PublishAsync(
                new ToolExecutionGovernanceEvaluated(context, timeProvider.GetUtcNow(), evaluations.ToArray()),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new ToolExecutionHookException("hook-governance", "project", exception);
        }
    }
}
