using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Runtime.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace Agentstration.Runtime.MicrosoftAgentFramework;

public sealed partial class AgentFrameworkFlowOrchestrationEngine
{
    public async IAsyncEnumerable<FlowExecutionEvent> ExecuteAsync(
        FlowOrchestrationExecutionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var references = request.Definition.Pattern is MagenticOrchestrationPattern magentic
            ? request.Definition.Participants.Concat([magentic.Manager]).ToArray()
            : request.Definition.Participants;
        var participants = await ResolveParticipantsAsync(references, request.RuntimeBindings, ToolScope(request), request.ContractContext,
            request.Definition.Pattern is SequentialOrchestrationPattern ? request.RunId : null, cancellationToken);
        var bindings = references.Select(reference => participants[reference.Id].Binding).ToArray();
        yield return new FlowRuntimeBindingsResolved(bindings);
        var built = await BuildWorkflowAsync(request.Definition, participants, cancellationToken);
        var actorsByExecutorId = MapExecutors(built.Workflow, participants, built.Manager);
        var terminationPhrase = (request.Definition.Pattern as HandoffOrchestrationPattern)?.TerminationPhrase;
        var states = request.Definition.Participants.ToDictionary(
            participant => participant.Id,
            participant => new ParticipantState(participants[participant.Id], terminationPhrase),
            StringComparer.Ordinal);
        var nextTurn = 0;
        string? lastTurnParticipantId = null;
        var serializedTurns = request.Definition.Pattern is not ConcurrentOrchestrationPattern;
        List<ChatMessage>? finalMessages = null;
        var unsupportedOutputTypes = new HashSet<string>(StringComparer.Ordinal);

        CheckpointManager? checkpointManager = null;
        if (executionStates is not null)
            checkpointManager = CheckpointManager.CreateJson(new AgentFrameworkCheckpointStore(executionStates, request.WorkspaceId, timeProvider));
        await using var run = request.RuntimeState is null
            ? checkpointManager is null
                ? await InProcessExecution.RunStreamingAsync(
                    built.Workflow,
                    new List<ChatMessage> { new(ChatRole.User, Prompt(request.Input)) },
                    request.RunId,
                    cancellationToken)
                : await InProcessExecution.RunStreamingAsync(
                    built.Workflow,
                    new List<ChatMessage> { new(ChatRole.User, Prompt(request.Input)) },
                    checkpointManager,
                    request.RunId,
                    cancellationToken)
            : checkpointManager is null
                ? throw new FlowValidationException("flow_runtime_state_store_unavailable", "Durable runtime state storage is required to resume this orchestration.")
                : await InProcessExecution.ResumeStreamingAsync(
                    built.Workflow,
                    new CheckpointInfo(request.RunId, request.RuntimeState.StateId),
                    checkpointManager,
                    cancellationToken);
        if (request.RuntimeState is null)
            await run.TrySendMessageAsync(new TurnToken(emitEvents: true));

        static FlowValidationException MissingCheckpoint() => new(
            "flow_orchestration_interaction_not_durable",
            "The orchestration requested external input before durable runtime state was available.");

        FlowExternalInputRequested ExternalInput(RequestInfoEvent interaction, DurableRuntimeStateReference checkpoint)
        {
            var source = states.Values.Where(value => value.Active is not null)
                .OrderByDescending(value => value.Active!.Turn).FirstOrDefault();
            var description = DescribeInteraction(interaction.Request, source?.Active?.Content.ToString());
            return new(interaction.Request.RequestId, description.Prompt, description.Type, [], source?.Participant.Id, checkpoint);
        }

        var restored = request.RuntimeState;
        RequestInfoEvent? pending = null;
        await foreach (var workflowEvent in run.WatchStreamAsync(cancellationToken))
        {
            switch (workflowEvent)
            {
                case WorkflowErrorEvent error when error.Exception?.GetBaseException() is Agentstration.Schemas.DataContractException contractFailure:
                    throw contractFailure;

                case WorkflowErrorEvent error:
                    throw new FlowValidationException(
                        "flow_orchestration_framework_failed",
                        error.Exception?.GetBaseException().Message ?? "Microsoft Agent Framework reported an orchestration failure.");

                case SuperStepStartedEvent:
                    restored = null;
                    break;

                case RequestInfoEvent interaction:
                    if (restored is not null)
                    {
                        // Restored requests are replayed before the next superstep. Never answer a different request.
                        if (request.AnsweredInput?.Response is null || request.AnsweredInput.RuntimeRequestId != interaction.Request.RequestId)
                        {
                            yield return ExternalInput(interaction, restored);
                            yield break;
                        }
                        restored = null;
                        await run.SendResponseAsync(CreateResponse(interaction.Request, request.AnsweredInput));
                        break;
                    }
                    // LastCheckpoint can still refer to the previous superstep while this one is being persisted.
                    pending ??= interaction;
                    break;

                case SuperStepCompletedEvent { CompletionInfo: { HasPendingRequests: true } completion } when pending is not null:
                    cancellationToken.ThrowIfCancellationRequested();
                    if (completion.Checkpoint is not { } checkpoint) throw MissingCheckpoint();
                    yield return ExternalInput(pending, new(AgentFrameworkCheckpointStore.RuntimeType,
                        checkpoint.CheckpointId, timeProvider.GetUtcNow()));
                    yield break;

                case AgentResponseUpdateEvent update:
                    var actor = ResolveActor(update.Update.AgentId, update.ExecutorId, participants, built.Manager, actorsByExecutorId);
                    if (actor.IsManager) break;
                    if (serializedTurns)
                    {
                        foreach (var previousState in states.Values.Where(value => value.Active is not null && value.Participant.Id != actor.Id).OrderBy(value => value.Active!.Turn))
                        {
                            var previousTurn = previousState.CompleteActive();
                            if (!string.IsNullOrEmpty(previousTurn.Delta))
                                yield return new FlowParticipantDelta(previousState.Participant.Id, previousTurn.Delta);
                            yield return new FlowParticipantTurnCompleted(previousState.Participant.Id, previousTurn.Turn.Turn);
                        }
                    }
                    var state = states[actor.Id];
                    var responseId = ResponseKey(update.Update.ResponseId, update.Update.MessageId, state.Active?.ResponseId);
                    if (state.IsCompleted(responseId))
                    {
                        state.Capture(responseId, update.Update.Contents);
                        break;
                    }
                    if (state.Active is null)
                    {
                        if (request.Definition.Pattern is HandoffOrchestrationPattern
                            && lastTurnParticipantId is not null
                            && !string.Equals(lastTurnParticipantId, actor.Id, StringComparison.Ordinal))
                            yield return new FlowParticipantHandoff(lastTurnParticipantId, actor.Id);
                        lastTurnParticipantId = actor.Id;
                        state.Start(++nextTurn, responseId);
                        yield return new FlowParticipantTurnStarted(actor.Id, nextTurn);
                    }
                    else
                    {
                        state.Correlate(responseId);
                    }
                    state.Capture(responseId, update.Update.Contents);
                    if (!string.IsNullOrEmpty(update.Update.Text))
                    {
                        var delta = state.Append(update.Update.Text);
                        if (!string.IsNullOrEmpty(delta))
                            yield return new FlowParticipantDelta(actor.Id, delta);
                    }
                    if (update.Update.FinishReason is not null)
                    {
                        var completed = state.CompleteActive();
                        if (!string.IsNullOrEmpty(completed.Delta))
                            yield return new FlowParticipantDelta(actor.Id, completed.Delta);
                        yield return new FlowParticipantTurnCompleted(actor.Id, completed.Turn.Turn);
                    }
                    break;

                case AgentResponseEvent response:
                    actor = ResolveActor(response.Response.AgentId, response.ExecutorId, participants, built.Manager, actorsByExecutorId);
                    if (actor.IsManager) break;
                    if (serializedTurns)
                    {
                        foreach (var previousState in states.Values.Where(value => value.Active is not null && value.Participant.Id != actor.Id).OrderBy(value => value.Active!.Turn))
                        {
                            var previousTurn = previousState.CompleteActive();
                            if (!string.IsNullOrEmpty(previousTurn.Delta))
                                yield return new FlowParticipantDelta(previousState.Participant.Id, previousTurn.Delta);
                            yield return new FlowParticipantTurnCompleted(previousState.Participant.Id, previousTurn.Turn.Turn);
                        }
                    }
                    state = states[actor.Id];
                    responseId = ResponseKey(response.Response.ResponseId, null, state.Active?.ResponseId);
                    if (state.IsCompleted(responseId))
                    {
                        state.Capture(responseId, response.Response.Messages.SelectMany(message => message.Contents));
                        break;
                    }
                    if (state.Active is null)
                    {
                        if (request.Definition.Pattern is HandoffOrchestrationPattern
                            && lastTurnParticipantId is not null
                            && !string.Equals(lastTurnParticipantId, actor.Id, StringComparison.Ordinal))
                            yield return new FlowParticipantHandoff(lastTurnParticipantId, actor.Id);
                        lastTurnParticipantId = actor.Id;
                        state.Start(++nextTurn, responseId);
                        yield return new FlowParticipantTurnStarted(actor.Id, nextTurn);
                    }
                    else
                    {
                        state.Correlate(responseId);
                    }
                    state.Capture(responseId, response.Response.Messages.SelectMany(message => message.Contents));
                    if (state.Active!.Content.Length == 0 && !string.IsNullOrEmpty(response.Response.Text))
                    {
                        var delta = state.Append(response.Response.Text);
                        if (!string.IsNullOrEmpty(delta))
                            yield return new FlowParticipantDelta(actor.Id, delta);
                    }
                    var responseTurn = state.CompleteActive();
                    if (!string.IsNullOrEmpty(responseTurn.Delta))
                        yield return new FlowParticipantDelta(actor.Id, responseTurn.Delta);
                    yield return new FlowParticipantTurnCompleted(actor.Id, responseTurn.Turn.Turn);
                    break;

                case WorkflowOutputEvent completed when !completed.IsIntermediate() && completed.Is<List<ChatMessage>>():
                    finalMessages = completed.As<List<ChatMessage>>();
                    break;
                case WorkflowOutputEvent completed when !completed.IsIntermediate():
                    unsupportedOutputTypes.Add(completed.Data?.GetType().FullName ?? "<null>");
                    break;
            }
        }

        // WatchStreamAsync may end silently on cancellation. A partial turn is never final output.
        cancellationToken.ThrowIfCancellationRequested();
        if (pending is not null) throw MissingCheckpoint();

        foreach (var state in states.Values.Where(value => value.Active is not null).OrderBy(value => value.Active!.Turn))
        {
            var completed = state.CompleteActive();
            if (!string.IsNullOrEmpty(completed.Delta))
                yield return new FlowParticipantDelta(state.Participant.Id, completed.Delta);
            yield return new FlowParticipantTurnCompleted(state.Participant.Id, completed.Turn.Turn);
        }

        var completedParticipants = request.Definition.Participants
            .Select(participant => states[participant.Id])
            .Where(state => state.Turns.Count > 0)
            .Select(state => state.ToResult(request.RunId, request.ContractContext))
            .ToArray();
        var participantResults = completedParticipants.Select(participant => participant.Result).ToArray();
        foreach (var participantResult in participantResults)
            yield return new FlowParticipantCompleted(participantResult);

        if (finalMessages is null && participantResults.Length == 0)
            throw new FlowValidationException(
                "flow_orchestration_output_invalid",
                unsupportedOutputTypes.Count == 0
                    ? "The orchestration returned no supported terminal output."
                    : $"The orchestration returned unsupported terminal output: {string.Join(", ", unsupportedOutputTypes)}.");

        var finalOutput = SelectFinalOutput(request.Definition.Strategy, finalMessages ?? [], completedParticipants, terminationPhrase);
        yield return new FlowExecutionCompleted(new FlowOrchestrationResult(
            request.Definition.Strategy,
            finalOutput,
            participantResults));
    }

    private static JsonElement SelectFinalOutput(
        FlowOrchestrationStrategy strategy,
        IReadOnlyList<ChatMessage> finalMessages,
        IReadOnlyList<CompletedParticipant> participants,
        string? terminationPhrase)
    {
        if (strategy == FlowOrchestrationStrategy.Concurrent)
            return JsonSerializer.SerializeToElement(participants.Select(result => new
            {
                result.Result.ParticipantId,
                result.Result.Output
            }).ToArray(), JsonOptions);
        var terminal = finalMessages
            .Where(message => message.Role == ChatRole.Assistant)
            .Select(message => (Text: VisibleHandoffText(message.Text, terminationPhrase), message.AuthorName))
            .LastOrDefault(value => !string.IsNullOrWhiteSpace(value.Text));
        var text = terminal.Text ?? participants
                .SelectMany(participant => participant.Result.Turns)
                .Select(turn => VisibleHandoffText(turn.Content, terminationPhrase))
                .LastOrDefault(value => !string.IsNullOrWhiteSpace(value))
                ?? string.Empty;
        var matching = participants
            .Where(participant => participant.BusinessTurn is not null
                && string.Equals(VisibleHandoffText(participant.Text, terminationPhrase), text, StringComparison.Ordinal)
                && (terminal.AuthorName is null || terminal.AuthorName == participant.Result.ParticipantId
                    || terminal.AuthorName == participant.Result.AgentResourceId))
            .MaxBy(participant => participant.BusinessTurn);
        return matching is { HasJsonOutput: true }
            ? matching.Result.Output : JsonSerializer.SerializeToElement(text);
    }

    private static string VisibleHandoffText(string? text, string? terminationPhrase)
    {
        text ??= string.Empty;
        return string.IsNullOrWhiteSpace(terminationPhrase)
            ? text
            : text.Replace(terminationPhrase, string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
    }

    private static bool IsInternalOrchestrationTool(string name) =>
        name.StartsWith("handoff_to_", StringComparison.Ordinal);

    private static string ResponseKey(string? responseId, string? messageId, string? activeResponseId) =>
        !string.IsNullOrWhiteSpace(responseId) ? responseId
        : !string.IsNullOrWhiteSpace(messageId) ? messageId
        : !string.IsNullOrWhiteSpace(activeResponseId) ? activeResponseId
        : $"response-{Guid.NewGuid():N}";

    private static string Prompt(JsonElement input) =>
        input.ValueKind == JsonValueKind.Object
        && input.TryGetProperty("prompt", out var prompt)
        && prompt.ValueKind == JsonValueKind.String
            ? prompt.GetString()!
            : input.GetRawText();
}

