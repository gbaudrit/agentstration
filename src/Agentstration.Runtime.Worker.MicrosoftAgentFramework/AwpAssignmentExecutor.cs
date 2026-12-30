using System.Text;
using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.MicrosoftAgentFramework;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Worker.MicrosoftAgentFramework;

internal sealed partial class AwpAssignmentExecutor(
    ILoggerFactory loggerFactory,
    ILogger<AwpAssignmentExecutor> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public async Task<AwpAssignmentExecutionResult> ExecuteAsync(AwpAssignmentSession session, AwpExecutionMaterial material,
        CancellationToken cancellationToken) => material switch
        {
            AwpDirectAgentExecutionMaterial direct => await ExecuteWithinRunDeadlineAsync(session, direct.RunDeadline,
                token => ExecuteDirectAsync(session, direct, token), true, cancellationToken),
            AwpRootFlowExecutionMaterial flow when flow.SchemaVersion != RuntimeExecutionMaterialVersions.DeferredSequentialFlow =>
                await ExecuteWithinRunDeadlineAsync(session, flow.RunDeadline,
                    token => ExecuteFlowAsync(session, flow, token), false, cancellationToken),
            AwpRootFlowExecutionMaterial flow => await ExecuteFlowAsync(session, flow, cancellationToken),
            _ => throw new AwpExecutionNotSupportedException("material_kind_unsupported", "The execution material kind is unsupported.")
        };

    private static async Task<AwpAssignmentExecutionResult> ExecuteWithinRunDeadlineAsync(AwpAssignmentSession session,
        DateTimeOffset? deadline, Func<CancellationToken, Task<AwpAssignmentExecutionResult>> execute, bool direct,
        CancellationToken cancellationToken)
    {
        if (deadline is null) return await execute(cancellationToken);
        var remaining = deadline.Value - session.AuthorityTime;
        if (remaining <= TimeSpan.Zero) throw new AwpExecutionTimedOutException(direct);
        using var limit = new CancellationTokenSource(remaining, session.TimeProvider);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        try { return await execute(execution.Token); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        { throw new AwpExecutionTimedOutException(direct); }
    }

    private async Task<AwpAssignmentExecutionResult> ExecuteDirectAsync(AwpAssignmentSession session,
        AwpDirectAgentExecutionMaterial material, CancellationToken cancellationToken)
    {
        var turn = (await session.Client.OpenTurnAsync(new(session.Context, material.RunId, ParticipantId: material.Agent.ParticipantId),
            Guid.NewGuid(), cancellationToken)).Turn;
        var location = new AwpExecutionLocation(material.RunId, AgentTurn: turn);
        await session.AppendEventAsync(AwpExecutionEventKind.TurnStarted, location, null, null, cancellationToken);

        var chatClient = new AwpModelChatClient(session, material.Agent, turn);
        var toolPipeline = new AwpToolExecutionPipeline(session, material.Agent, turn);
        var factory = new AgentFrameworkRuntimeFactory(new AwpChatClientResolver(chatClient), loggerFactory,
            new GenAiObservabilityOptions { Enabled = true });
        var responseContract = AgentDeclaredOutput(material.Agent, null);
        var definition = new ExecutableAgentDefinition
        {
            AgentId = material.Agent.AgentId,
            AgentKey = material.Agent.AgentName,
            DisplayName = material.Agent.DisplayName,
            Description = material.Agent.Description,
            AgentVersion = material.Agent.Generation,
            EffectiveInstructions = material.Agent.Instructions,
            InputSchema = material.Agent.InputSchema,
            OutputSchema = material.Agent.OutputSchema,
            ModelProfileName = material.Agent.ModelProfileName,
            ModelProfileNamespace = ResourceNamespace.Parse(material.Agent.ModelProfileNamespace),
            RuntimeProfileName = material.Agent.RuntimeProfileName,
            RuntimeProfileNamespace = ResourceNamespace.Parse(material.Agent.RuntimeProfileNamespace),
            EffectiveToolNames = material.Agent.Tools.Select(tool => tool.Id).ToArray(),
            MiddlewareIds = [],
            ContextProviderIds = [],
            Capabilities = [],
            Handler = material.Agent.Handler,
            DefinitionHash = material.Agent.DefinitionHash
        };
        var runtime = await factory.CreateAsync(definition, material.Agent.RevisionId,
            new AgentRuntimeContext(new AwpToolCatalog(material.Agent.Tools), toolPipeline), cancellationToken);
        AgentDeferredToolSession? deferred = material.DeferredToolIds.Count > 0 ? new(material.DeferredToolIds) : null;
        if (deferred is not null && material.DeferredResume is { } resume)
        {
            var checkpoint = await session.Client.GetCheckpointAsync(new(session.Context, resume.CheckpointId), cancellationToken);
            if (checkpoint.SchemaVersion != RuntimeDeferredToolProtocol.CheckpointSchema || checkpoint.CompatibilityKey != material.Digest)
                throw new AwpExecutionNotSupportedException("deferred_tool_checkpoint_incompatible", "The deferred Tool checkpoint does not match the assigned material.");
            deferred = deferred with
            {
                Session = checkpoint.Payload,
                Results = resume.Results.Select(result => new RuntimeDeferredToolResult(result.CallId, result.Result)).ToArray()
            };
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Restoring deferred Run {RunId}, assignment {AssignmentId}, Turn {TurnId}, checkpoint {CheckpointId}",
                    material.RunId, session.Assignment.AssignmentId.Value, turn.TurnId.Value, resume.CheckpointId);
        }
        var streaming = deferred is not null && material.Execution.Streaming == nameof(RuntimeStreamingMode.Enabled)
            ? RuntimeStreamingMode.Enabled
            : RuntimeStreamingMode.Disabled;
        var result = await runtime.ExecuteAsync(new AgentExecutionRequest(
            FormatInput(material),
            material.RunId,
            Execution: new AgentExecutionOptions { Streaming = streaming },
            ToolExecution: new ToolExecutionScope
            {
                OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
                ScopeRef = ExecutionScopeRef(session.Assignment.Scope),
                TenantId = TenantId(session.Assignment.Scope),
                WorkspaceId = WorkspaceId(session.Assignment.Scope),
                ExecutionId = material.RunId,
                AgentGeneration = material.Agent.Generation,
                PersistArguments = material.Execution.PersistToolArguments
            })
        { DeferredTool = deferred }, cancellationToken);
        await session.AppendEventAsync(AwpExecutionEventKind.Diagnostic, location,
            JsonSerializer.SerializeToElement(new
            {
                model = result.ModelName,
                inputTokens = result.Usage?.InputTokens,
                outputTokens = result.Usage?.OutputTokens,
                finishReason = chatClient.LastFinishReason,
                responseContentCount = chatClient.LastResponseContentCount,
                responseTextLength = chatClient.LastResponseTextLength,
                totalTokens = result.Usage?.TotalTokens
            }), null, cancellationToken);
        if (result.Suspension is { } suspension)
        {
            await session.AppendEventAsync(AwpExecutionEventKind.TurnCompleted, location, null, null, cancellationToken);
            var checkpointId = Guid.NewGuid().ToString("N");
            await session.Client.StoreCheckpointAsync(new(session.Context, checkpointId,
                RuntimeDeferredToolProtocol.CheckpointSchema, material.Digest, suspension.Session)
            {
                DeferredTools = suspension.Calls.Select(call => new AwpDeferredToolCall(
                    call.ToolId, call.CallId, turn.TurnId, turn.Attempt.TurnAttemptId, call.Arguments)).ToArray()
            }, cancellationToken);
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Suspended deferred Run {RunId}, assignment {AssignmentId}, Turn {TurnId}, checkpoint {CheckpointId}, calls {CallCount}",
                    material.RunId, session.Assignment.AssignmentId.Value, turn.TurnId.Value, checkpointId, suspension.Calls.Count);
            return new AwpAssignmentExecutionResult(null) { SuspendedForTool = true };
        }
        WarnIfEmptyResponse(material.RunId, material.Agent.ParticipantId, result, chatClient);
        if (!string.IsNullOrEmpty(result.Output))
            await session.AppendEventAsync(AwpExecutionEventKind.ResponseDelta, location,
                JsonSerializer.SerializeToElement(new { content = result.Output }), null, cancellationToken);
        await session.AppendEventAsync(AwpExecutionEventKind.TurnCompleted, location, null, null, cancellationToken);
        EnsureFinalResponse(result, chatClient);
        return new AwpAssignmentExecutionResult(AgentResultValue(material.Agent, result.Output ?? string.Empty,
            responseContract, material.RunId, material.Agent.ParticipantId));
    }

    private async Task<AwpAssignmentExecutionResult> ExecuteFlowAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, CancellationToken cancellationToken)
    {
        var version = material.Definition.Deserialize<FlowVersion>(JsonOptions)
            ?? throw new AwpExecutionNotSupportedException("flow_material_invalid", "The assigned Flow definition is invalid.");
        if (version.Graph.HasCollectionSources()
            && !RuntimeExecutionMaterialVersions.SupportsCollections(material.SchemaVersion))
            throw new AwpExecutionNotSupportedException("foreach_source_material_unsupported",
                "The assigned Flow contains a collection source that requires a compatible Worker.");
        if (material.SchemaVersion == RuntimeExecutionMaterialVersions.DeferredSequentialFlow)
            return await ExecuteDeferredSequentialAsync(session, material, version, cancellationToken);
        if (version.Graph is not null)
            return await ExecuteGraphAsync(session, material, version.Graph, cancellationToken);
        var output = version.Definition switch
        {
            DirectFlowDefinition direct => await ExecuteSimpleAsync(session, material, (direct.Target, null), cancellationToken),
            RoutingFlowDefinition routing => await ExecuteSimpleAsync(session, material,
                FlowRoutingRules.SelectParticipant(routing, material.Input), cancellationToken),
            OrchestrationFlowDefinition orchestration => await ExecuteTimedOrchestrationAsync(session, material,
                orchestration, cancellationToken),
            _ => throw new AwpExecutionNotSupportedException("flow_kind_unsupported", "The assigned Flow kind is unsupported by this Worker.")
        };
        return new(output);
    }

    private async Task<JsonElement?> ExecuteTimedOrchestrationAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, OrchestrationFlowDefinition orchestration,
        CancellationToken cancellationToken)
    {
        if (material.OrchestrationTimeoutMilliseconds <= 0)
            throw new AwpExecutionNotSupportedException("flow_orchestration_timeout_invalid",
                "The assigned Flow orchestration timeout must be positive.");
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromMilliseconds(material.OrchestrationTimeoutMilliseconds), session.TimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await ExecuteOrchestrationAsync(session, material, orchestration, linked.Token);
        }
        catch (Exception) when (timeout.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            throw new AwpExecutionTimedOutException();
        }
    }

    private async Task<JsonElement?> ExecuteOrchestrationAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, OrchestrationFlowDefinition orchestration,
        CancellationToken cancellationToken)
    {
        if (material.Resume is null)
            await CompleteStepAsync(session, material, "Input", material.Input, null, cancellationToken);
        var coordinator = new AwpFlowExecutionCoordinator(session, material);
        var tools = material.Agents.SelectMany(value => value.Tools)
            .GroupBy(value => value.Id, StringComparer.Ordinal).Select(value => value.First()).ToArray();
        var chatClients = new AwpFlowChatClientResolver(session, material, coordinator);
        var toolExecution = new AwpFlowToolExecutionPipeline(session, coordinator);
        var factory = new AgentFrameworkRuntimeFactory(chatClients, loggerFactory,
            new GenAiObservabilityOptions { Enabled = true });
        var engine = new AgentFrameworkFlowOrchestrationEngine(
            new AwpFlowAgentResolver(material), new AwpToolCatalog(tools), factory,
            new AwpRuntimeExecutionStateStore(session, material), configuredToolExecution: toolExecution);
        var runtimeState = material.Resume is null ? null : new DurableRuntimeStateReference(
            material.Resume.RuntimeType, material.Resume.StateId, material.Resume.RespondedAt);
        var answered = material.Resume is null ? null : new InputRequest
        {
            ScopeRef = ExecutionScopeRef(session.Assignment.Scope),
            Id = material.Resume.InputRequestId,
            RunId = material.RunId,
            RuntimeRequestId = material.Resume.RuntimeRequestId,
            Prompt = material.Resume.Prompt,
            Type = Enum.Parse<InputRequestType>(material.Resume.InputType),
            Options = material.Resume.Options,
            Source = material.Resume.Source,
            CreatedAt = material.Resume.RespondedAt,
            Status = InputRequestStatus.Answered,
            Response = new(material.Resume.RespondedAt, material.Resume.Response, material.Resume.PrincipalId)
        };
        JsonElement? final = null;
        await foreach (var executionEvent in engine.ExecuteAsync(new(
            WorkspaceId(session.Assignment.Scope) ?? default, material.RunId, orchestration,
            material.Input, session.Assignment.AssignmentId.Value.ToString("N"),
            RuntimeState: runtimeState, AnsweredInput: answered,
            Scope: FlowScope(session.Assignment.Scope, material.PrincipalId)), cancellationToken))
        {
            switch (executionEvent)
            {
                case FlowParticipantHandoff handoff:
                    await session.AppendEventAsync(AwpExecutionEventKind.Diagnostic, new(material.RunId),
                        JsonSerializer.SerializeToElement(new { handoff.FromParticipantId, handoff.ToParticipantId }),
                        null, cancellationToken);
                    break;
                case FlowParticipantCompleted completed:
                    var step = await coordinator.StepAsync(completed.Result.ParticipantId, cancellationToken);
                    await session.AppendEventAsync(AwpExecutionEventKind.StepCompleted,
                        new(material.RunId, FlowStep: step), JsonSerializer.SerializeToElement(new
                        {
                            status = "succeeded",
                            output = completed.Result.Output,
                            turns = completed.Result.Turns.Count,
                            agentResourceId = completed.Result.AgentResourceId,
                            agentVersion = completed.Result.AgentVersion,
                            modelProfileResourceId = completed.Result.ModelProfileResourceId,
                            usage = completed.Result.Usage is null ? null : new
                            {
                                inputTokens = completed.Result.Usage.InputTokens,
                                outputTokens = completed.Result.Usage.OutputTokens,
                                totalTokens = completed.Result.Usage.TotalTokens
                            }
                        }), null, cancellationToken);
                    break;
                case FlowExternalInputRequested input:
                    await session.AppendEventAsync(AwpExecutionEventKind.WaitingForInput, new(material.RunId),
                        JsonSerializer.SerializeToElement(new
                        {
                            input.RuntimeRequestId,
                            input.Prompt,
                            type = input.Type.ToString(),
                            input.Options,
                            input.Source,
                            runtimeType = input.RuntimeState.RuntimeType,
                            stateId = input.RuntimeState.StateId,
                            stateCreatedAt = input.RuntimeState.CreatedAt
                        }), null, cancellationToken);
                    throw new AwpWaitingForInputException();
                case FlowExecutionCompleted completed:
                    final = JsonSerializer.SerializeToElement(completed.Result, JsonOptions);
                    break;
            }
        }
        if (final is null)
            throw new AwpExecutionNotSupportedException("flow_orchestration_output_missing",
                "Microsoft Agent Framework completed without a final Flow output.");
        await CompleteStepAsync(session, material, "Output", final, null, cancellationToken);
        return final;
    }

    private async Task<JsonElement?> ExecuteSimpleAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, (FlowTargetReference Target, string? ParticipantId) selection,
        CancellationToken cancellationToken)
    {
        var (target, participant) = selection;
        await CompleteStepAsync(session, material, "Input", material.Input, null, cancellationToken);
        if (participant is not null)
            await CompleteStepAsync(session, material, "Router",
                JsonSerializer.SerializeToElement(new { selectedAgent = target.Id }), target.Id, cancellationToken);
        var agent = material.Agents.SingleOrDefault(value => value.AgentName == target.Id
            && (participant is null || value.ParticipantId == participant)
            && (target.Namespace is null || value.AgentNamespace == target.Namespace.Value.Value))
            ?? throw new AwpExecutionNotSupportedException("flow_agent_material_missing", $"Agent '{target.Id}' is absent from the execution material.");
        var step = await OpenStepAsync(session, material, "Agent", cancellationToken);
        await session.AppendEventAsync(AwpExecutionEventKind.StepStarted,
            new(material.RunId, FlowStep: step), null, null, cancellationToken);
        var execution = await ExecuteFlowAgentAsync(session, material, agent, step, material.Input, cancellationToken);
        var output = AgentResultValue(agent, execution.Output, AgentDeclaredOutput(agent, Contracts(material)) ?? Contracts(material)?.ExpectedOutput, material.RunId, "Agent");
        await session.AppendEventAsync(AwpExecutionEventKind.StepCompleted,
            new(material.RunId, FlowStep: step), JsonSerializer.SerializeToElement(new
            {
                status = "succeeded",
                output,
                agentResourceId = agent.AgentName,
                agentVersion = agent.Generation,
                modelProfileResourceId = agent.ModelProfileName,
                provider = execution.ProviderType,
                usage = execution.Usage is null ? null : new
                {
                    inputTokens = execution.Usage.InputTokens,
                    outputTokens = execution.Usage.OutputTokens,
                    totalTokens = execution.Usage.TotalTokens
                }
            }), null, cancellationToken);
        await CompleteStepAsync(session, material, "Output", output, null, cancellationToken);
        return output;
    }

    private async Task<AwpAssignmentExecutionResult> ExecuteGraphAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, FlowGraphDefinition graph, CancellationToken cancellationToken)
    {
        // Keep declared, unselected branches nullable; only references outside this graph are invalid.
        var outputs = graph.Steps.ToDictionary(step => step.Name, _ => (JsonElement?)null, StringComparer.Ordinal);
        var transitions = FlowProcessGraph.ExecutionTransitions(graph);
        var completedSteps = material.CompletedGraphSteps?.Deserialize<FlowStepRun[]>(JsonOptions) ?? [];
        var durable = material.SchemaVersion == RuntimeExecutionMaterialVersions.DeferredGraph;
        var saved = durable ? await ReadGraphContinuationAsync(session, material, cancellationToken) : null;
        var completed = completedSteps.ToDictionary(step => step.StepName, StringComparer.Ordinal);
        var current = graph.EntryStep;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        JsonElement? transitionOutput = null;
        FlowRunError? transitionFailure = null;
        AwpAssignmentExecutionResult? final = null;
        var cleanupArtifacts = new List<AwpCapturedFlowArtifact>();
        try
        {
            while (visited.Add(current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stepDefinition = graph.Steps.Single(value => value.Name == current);
                if (completed.TryGetValue(current, out var checkpoint) && stepDefinition is not OutputFlowStepDefinition)
                {
                    outputs[current] = checkpoint.Output?.Clone();
                    transitionOutput = checkpoint.Output?.Clone();
                    transitionFailure = checkpoint.Error
                        ?? (stepDefinition is TransformFlowStepDefinition or ConditionFlowStepDefinition ? transitionFailure : null);
                    var selected = transitions.SingleOrDefault(value => value.Id == checkpoint.SelectedTransition && value.FromStep == current)
                        ?? throw new AwpExecutionNotSupportedException("flow_checkpoint_invalid", "The persisted transition does not belong to this graph.");
                    current = selected.ToStep;
                    continue;
                }
                if (saved is not null && saved.Step != current) throw InvalidGraphContinuation();
                var continuation = saved;
                saved = null;
                var context = ExecutionContext(material, stepDefinition, outputs, transitionOutput);
                var step = await OpenStepAsync(session, material, current, cancellationToken);
                var location = new AwpExecutionLocation(material.RunId, FlowStep: step);
                await session.AppendEventAsync(AwpExecutionEventKind.StepStarted, location, null, null, cancellationToken);
                JsonElement? output;
                var eventName = "completed";
                AwpExecutionAgentMaterial? executedAgent = null;
                AgentExecutionResult? executedAgentResult = null;
                AwpInvokeFlowToolResponse? executedTool = null;
                var childRunIds = new List<string>();
                var childExecutions = new List<AwpChildExecutionResult>();
                var stepArtifacts = new List<AwpFlowArtifact>();
                string? artifactStorageFlowRunId = null;
                int? repeatIteration = null;
                string? errorCode = null;
                string? errorMessage = null;
                string? errorDetails = null;
                FlowFailureOrigin? errorOrigin = null;
                var artifactContracts = new List<InvocationDataContracts>();
                try
                {
                    switch (stepDefinition)
                    {
                        case InputFlowStepDefinition:
                            output = material.Input.Clone();
                            break;
                        case AgentFlowStepDefinition agentStep:
                            var agentResourceId = await ResolveStringAsync(agentStep.Agent.ResourceId,
                                context, cancellationToken);
                            executedAgent = material.Agents.SingleOrDefault(value => value.ParticipantId == agentStep.Name)
                                ?? material.Agents.SingleOrDefault(value => value.AgentName == agentResourceId)
                                ?? throw new AwpExecutionNotSupportedException("flow_agent_material_missing", $"Agent for step '{agentStep.Name}' is absent from the execution material.");
                            var agentInput = agentStep.InputMapping is null
                                ? transitionOutput?.Clone() ?? material.Input.Clone()
                                : await ResolveJsonAsync(agentStep.InputMapping.Value, context, cancellationToken);
                            var deferred = durable ? GraphSession(material, executedAgent, continuation) : null;
                            try
                            {
                                var expected = ExpectedAgentOutput(graph, agentStep, material, executedAgent);
                                executedAgentResult = await ExecuteFlowAgentAsync(session, material, executedAgent, step,
                                    agentInput, cancellationToken, expected, deferred: deferred, reviewConstraints: agentStep.Constraints is { Count: > 0 });
                                if (executedAgentResult.Suspension is not null)
                                    return new(null) { SuspendedForTool = true };
                                output = AgentResultValue(executedAgent, executedAgentResult.Output, expected, material.RunId, stepDefinition.Name);
                                eventName = "success";
                            }
                            catch (Exception exception) when (exception is not OperationCanceledException)
                            {
                                output = JsonSerializer.SerializeToElement(new { error = exception.Message });
                                eventName = "error";
                                errorCode = exception switch
                                {
                                    DataContractException contract => contract.Code,
                                    AwpExecutionNotSupportedException unsupported => unsupported.Code,
                                    AwpClientException authority => authority.Code,
                                    RuntimeGovernedOperationException governed => governed.Code,
                                    _ => "agent_step_failed"
                                };
                                errorDetails = FailureDetails(exception);
                                errorMessage = exception.Message;
                            }
                            break;
                        case RouterFlowStepDefinition router:
                            var selection = FlowRoutingRules.Select(router, material.Input);
                            if (selection is null && router.Fallback is null)
                                throw new AwpExecutionNotSupportedException("router_no_route", $"Router step '{router.Name}' could not select a route.");
                            output = JsonSerializer.SerializeToElement(new
                            {
                                selectedRoute = selection?.Route ?? "fallback",
                                selectedAgent = selection?.Agent.ResourceId ?? router.Fallback!.ResourceId
                            });
                            eventName = selection is null ? "fallback" : "selected";
                            break;
                        case ConditionFlowStepDefinition condition:
                            var conditionResult = await EvaluateConditionAsync(condition, context, cancellationToken);
                            output = JsonSerializer.SerializeToElement(conditionResult);
                            eventName = conditionResult ? "true" : "false";
                            break;
                        case ForeachArtifactsFlowStepDefinition processing:
                            try
                            {
                                output = await ProcessArtifactsAsync(session, material, processing, context, step,
                                    childRunIds, childExecutions, artifactContracts, cancellationToken);
                            }
                            catch (Exception exception) when (exception is not OperationCanceledException)
                            {
                                output = JsonSerializer.SerializeToElement(new { error = exception.Message });
                                eventName = "error";
                                errorCode = exception switch
                                {
                                    DataContractException contract => contract.Code,
                                    AwpExecutionNotSupportedException unsupported => unsupported.Code,
                                    AwpClientException authority => authority.Code,
                                    _ => "artifact_processing_failed"
                                };
                                errorMessage = exception.Message;
                                errorDetails = FailureDetails(exception);
                            }
                            break;
                        case ForeachFlowStepDefinition iteration:
                            try
                            {
                                if (iteration.Source is { } source)
                                {
                                    var sourceArguments = source.Arguments is { } argumentMapping
                                        ? await ResolveJsonAsync(argumentMapping, context, cancellationToken) : JsonSerializer.SerializeToElement(new { });
                                    output = await ProcessCollectionAsync(session, step, iteration, source, sourceArguments, childRunIds, childExecutions, cancellationToken);
                                }
                                else
                                {
                                    var collection = iteration.ItemsMapping is { } itemsMapping
                                        ? await ResolveJsonAsync(itemsMapping, context, cancellationToken) : transitionOutput ?? material.Input;
                                    if (iteration.Partition is null && (collection.ValueKind != JsonValueKind.Array || collection.GetArrayLength() > iteration.MaximumItems))
                                        throw new AwpExecutionNotSupportedException("foreach_collection_invalid", "Foreach requires a bounded JSON array.");
                                    var items = iteration.Partition is { } partition
                                        ? FlowProcessRegions.Partition(collection, partition).ToArray()
                                        : collection.EnumerateArray().Select(item => item.Clone()).ToArray();
                                    foreach (var item in items)
                                        DataContracts.Validate(DataContracts.Declared(iteration.ItemSchema, "foreach-item"), item, "foreach-item", material.RunId, iteration.Name);
                                    output = await ProcessValuesAsync(session, step, items, iteration.Partition?.MaximumConcurrency ?? iteration.MaximumConcurrency,
                                        childRunIds, childExecutions, cancellationToken);
                                }
                                if (iteration.ResultSchema is { } resultSchema)
                                    foreach (var result in output.Value.EnumerateArray())
                                        DataContracts.Validate(DataContracts.Declared(resultSchema, "foreach-result"), result, "foreach-result", material.RunId, iteration.Name);
                            }
                            catch (Exception exception) when (exception is not OperationCanceledException)
                            {
                                output = JsonSerializer.SerializeToElement(new { error = exception.Message }); eventName = "error";
                                errorCode = exception switch { DataContractException contract => contract.Code, AwpExecutionNotSupportedException unsupported => unsupported.Code, AwpClientException authority => authority.Code, _ => "foreach_failed" };
                                errorMessage = exception.Message; errorDetails = FailureDetails(exception);
                                errorOrigin = (exception as AwpExecutionNotSupportedException)?.Origin;
                            }
                            break;
                        case TransformFlowStepDefinition transform:
                            output = transform.Mode.Equals("Expression", StringComparison.OrdinalIgnoreCase)
                                ? await EvaluateExpressionAsync(transform.Expression!, context, cancellationToken)
                                : transform.Mapping is null
                                    ? JsonSerializer.SerializeToElement(new { })
                                    : await ResolveJsonAsync(transform.Mapping.Value, context, cancellationToken);
                            DataContracts.Validate(DataContracts.Declared(transform.Schema, $"flow:{material.RunId}/step:{transform.Name}/output"),
                                output ?? JsonSerializer.SerializeToElement<object?>(null), "transform-output", material.RunId, transform.Name);
                            break;
                        case ToolFlowStepDefinition:
                        case ToolRouteFlowStepDefinition:
                            var mapping = stepDefinition switch
                            {
                                ToolFlowStepDefinition directTool => directTool.ArgumentsMapping,
                                ToolRouteFlowStepDefinition routedTool => routedTool.ArgumentsMapping,
                                _ => null
                            };
                            var arguments = mapping is null
                                ? DefaultToolArguments(stepDefinition, transitionOutput ?? material.Input)
                                : await ResolveJsonAsync(mapping.Value, context, cancellationToken);
                            if (durable)
                            {
                                if (continuation is null)
                                {
                                    await SuspendGraphStepAsync(session, material, step, current, arguments, cancellationToken);
                                    return new(null) { SuspendedForTool = true };
                                }
                                if (continuation.Arguments is not { } savedArguments || !JsonElement.DeepEquals(arguments, savedArguments)
                                    || material.DeferredResume?.Results is not [var settled] || settled.CallId != current)
                                    throw InvalidGraphContinuation();
                                if (settled.OutcomeCode == "deferred_tool_outcome_uncertain")
                                    throw new AwpExecutionNotSupportedException(settled.OutcomeCode, "The Tool outcome is unknown.");
                                if (settled.OutcomeCode is { } failure)
                                {
                                    errorCode = failure;
                                    errorMessage = "The governed Tool step failed.";
                                    output = settled.Result;
                                    eventName = "error";
                                }
                                else
                                {
                                    executedTool = settled.Result.Deserialize<AwpInvokeFlowToolResponse>(JsonOptions)
                                        ?? throw InvalidGraphContinuation();
                                    output = executedTool.Result?.Clone() ?? JsonSerializer.SerializeToElement<object?>(null);
                                    eventName = "success";
                                }
                                break;
                            }
                            try
                            {
                                executedTool = await session.Client.InvokeFlowToolAsync(new(session.Context,
                                    step.StepExecutionId, arguments), cancellationToken);
                                output = executedTool.Result?.Clone() ?? JsonSerializer.SerializeToElement<object?>(null);
                                eventName = "success";
                            }
                            catch (Exception exception) when (exception is not OperationCanceledException)
                            {
                                output = JsonSerializer.SerializeToElement(new { error = exception.Message });
                                eventName = "error";
                                errorCode = exception is AwpClientException client ? client.Code
                                    : stepDefinition is ToolRouteFlowStepDefinition
                                        ? "tool_route_step_failed" : "tool_step_failed";
                                errorMessage = exception.Message;
                                errorDetails = FailureDetails(exception);
                            }
                            break;
                        case FlowCallStepDefinition flowCall:
                            var childInput = flowCall.InputMapping is null
                                ? transitionOutput?.Clone() ?? material.Input.Clone()
                                : await ResolveJsonAsync(flowCall.InputMapping.Value, context, cancellationToken);
                            if (flowCall.CompositionParameters is { } literalParameters)
                                childInput = JsonSerializer.SerializeToElement(new { value = childInput, parameters = literalParameters });
                            var child = await ExecuteChildFlowAsync(session, step, childInput,
                                "flowCall", null, cancellationToken);
                            childExecutions.Add(child);
                            childRunIds.Add(child.RunId);
                            output = child.Result.Output?.Clone() ?? JsonSerializer.SerializeToElement<object?>(null);
                            eventName = child.Result.OutputName
                                ?? (child.Result.ErrorCode == "flow_run_timed_out" ? "timedOut"
                                    : child.Result.Outcome == "error" ? "failed" : "completed");
                            if (child.Result.Outcome == "error")
                            {
                                errorDetails = child.Result.ErrorDetails;
                                errorCode = child.Result.ErrorCode ?? "child_flow_failed";
                                errorMessage = child.Result.ErrorMessage ?? "The child Flow failed.";
                            }
                            break;
                        case RepeatFlowStepDefinition repeat:
                            var repeatInput = repeat.InputMapping is null
                                ? transitionOutput?.Clone() ?? material.Input.Clone()
                                : await ResolveJsonAsync(repeat.InputMapping.Value, context, cancellationToken);
                            output = null;
                            for (var iteration = 1; iteration <= repeat.MaximumIterations; iteration++)
                            {
                                repeatIteration = iteration;
                                var repeated = await ExecuteChildFlowAsync(session, step, repeatInput,
                                    "repeat", iteration, cancellationToken);
                                childExecutions.Add(repeated);
                                childRunIds.Add(repeated.RunId);
                                output = repeated.Result.Output?.Clone() ?? JsonSerializer.SerializeToElement<object?>(null);
                                if (repeated.Result.Outcome == "error")
                                {
                                    eventName = repeated.Result.OutputName ?? "failed";
                                    errorDetails = repeated.Result.ErrorDetails;
                                    errorCode = repeated.Result.ErrorCode ?? "child_flow_failed";
                                    errorMessage = repeated.Result.ErrorMessage ?? "The repeated child Flow failed.";
                                    break;
                                }
                                if (errorCode is not null)
                                    errorOrigin ??= childExecutions.LastOrDefault(child => child.Result.ErrorCode == errorCode)?.Result.ErrorOrigin
                                        ?? new FlowFailureOrigin(material.RunId, current, ProcessUnitKey(material));
                                if (final is not null && errorCode is not null) final = final with { ErrorOrigin = errorOrigin ?? transitionFailure?.Origin };
                                outputs[current] = output?.Clone();
                                var repeatContext = ExecutionContext(material, stepDefinition, outputs,
                                    output, output);
                                var until = await EvaluateExpressionAsync(repeat.Until, repeatContext, cancellationToken);
                                if (until?.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
                                    throw new AwpExecutionNotSupportedException("flow_repeat_until_invalid",
                                        $"Repeat step '{repeat.Name}' until expression must return a boolean.");
                                if (until.Value.ValueKind == JsonValueKind.True) break;
                                if (iteration == repeat.MaximumIterations)
                                    throw new AwpExecutionNotSupportedException("flow_repeat_limit_exceeded",
                                        $"Repeat step '{repeat.Name}' reached its maximum of {repeat.MaximumIterations} iterations.");
                                repeatInput = repeat.NextInputMapping is null
                                    ? output?.Clone() ?? JsonSerializer.SerializeToElement<object?>(null)
                                    : await ResolveJsonAsync(repeat.NextInputMapping.Value, repeatContext, cancellationToken);
                            }
                            break;
                        case OutputFlowStepDefinition outputStep:
                            output = outputStep.OutputMapping is null
                                ? transitionOutput?.Clone() ?? material.Input.Clone()
                                : await ResolveJsonAsync(outputStep.OutputMapping.Value, context, cancellationToken);
                            var outcome = outputStep.Outcome ?? FlowOutputOutcome.Success;
                            eventName = outputStep.Outcome.HasValue ? outputStep.Name : "completed";
                            if (outcome == FlowOutputOutcome.Error)
                            {
                                errorOrigin = transitionFailure?.Origin;
                                errorCode = outputStep.Code ?? transitionFailure?.Code ?? "FLOW_FAILED";
                                errorMessage = outputStep.Message ?? transitionFailure?.Message ?? "Flow execution failed.";
                            }
                            DataContracts.Validate(DataContracts.Declared(graph.ResolveOutputSchema(outputStep, out _), $"flow:{material.RunId}/output:{outputStep.Name}"), output ?? JsonSerializer.SerializeToElement<object?>(null), "flow-output", material.RunId, outputStep.Name);
                            final = new(output, outputStep.Outcome.HasValue ? outputStep.Name : null,
                                outcome == FlowOutputOutcome.Error ? "error" : "success",
                                errorCode, errorMessage,
                                outputStep.DetailsExpression is null ? transitionFailure?.Details
                                    : PreserveContractFailure(transitionFailure?.Details, await ResolveFailureDetailsAsync(outputStep.DetailsExpression, context, cancellationToken)));
                            break;
                        default:
                            throw new AwpExecutionNotSupportedException("flow_step_type_unsupported",
                                $"Step '{stepDefinition.Name}' of type '{stepDefinition.Type()}' is not yet supported by the external Worker.");
                    }
                }
                catch (DataContractException exception)
                {
                    errorOrigin = new(material.RunId, current, ProcessUnitKey(material));
                    errorCode = exception.Code; errorMessage = exception.Message; errorDetails = FailureDetails(exception);
                    output = JsonSerializer.SerializeToElement(new { error = errorMessage });
                    eventName = stepDefinition is FlowCallStepDefinition or RepeatFlowStepDefinition ? "failed" : "error";
                    if (stepDefinition is OutputFlowStepDefinition) final = new(null, null, "error", errorCode, errorMessage, errorDetails);
                }
                catch (AwpClientException exception)
                {
                    errorCode = exception.Code; errorDetails = FailureDetails(exception);
                    errorMessage = $"Child Flow call at step '{stepDefinition.Name}' of run '{material.RunId}' failed: {exception.Message}";
                    output = JsonSerializer.SerializeToElement(new { error = errorMessage });
                    eventName = stepDefinition is FlowCallStepDefinition or RepeatFlowStepDefinition ? "failed" : "error";
                }
                if (errorCode is not null)
                    errorOrigin ??= childExecutions.LastOrDefault(child => child.Result.ErrorCode == errorCode)?.Result.ErrorOrigin
                        ?? new FlowFailureOrigin(material.RunId, current, ProcessUnitKey(material));
                if (final is not null && errorCode is not null) final = final with { ErrorOrigin = errorOrigin ?? transitionFailure?.Origin };
                outputs[current] = output?.Clone();
                if (errorCode is null && stepDefinition.ArtifactOutput is { } artifactOutput)
                {
                    var artifactContext = ExecutionContext(material, stepDefinition, outputs,
                        transitionOutput, output);
                    var fileName = artifactOutput.FileName is null ? null
                        : await ResolveStringAsync(artifactOutput.FileName, artifactContext, cancellationToken);
                    var mediaType = await ResolveStringAsync(artifactOutput.MediaType,
                        artifactContext, cancellationToken)
                        ?? throw new AwpExecutionNotSupportedException("flow_step_artifact_media_type_unresolved",
                            "The configured Artifact media type did not resolve a value.");
                    var content = artifactOutput.ContentMapping is null
                        ? output?.Clone() ?? JsonSerializer.SerializeToElement<object?>(null)
                        : await ResolveJsonAsync(artifactOutput.ContentMapping.Value, artifactContext, cancellationToken);
                    var provenance = ArtifactProvenance(stepDefinition, executedAgent, executedTool,
                        childRunIds, childExecutions.LastOrDefault());
                    var captured = (await session.Client.CaptureFlowArtifactAsync(new(
                        session.Context, step.StepExecutionId, fileName, mediaType, content, provenance),
                        cancellationToken)).Artifact;
                    var projected = captured;
                    cleanupArtifacts.Add(new(step, captured, artifactOutput.Clean));
                    if (artifactOutput.StorageFlow is not null)
                    {
                        var storageInput = JsonSerializer.SerializeToElement(new
                        {
                            stagedArtifactId = captured.ArtifactId,
                            producerFlowRunId = material.RunId,
                            producerFlowStepId = stepDefinition.Name
                        });
                        var storage = await ExecuteChildFlowAsync(session, step, storageInput,
                            "artifactStorage", null, cancellationToken);
                        artifactStorageFlowRunId = storage.RunId;
                        childRunIds.Add(storage.RunId);
                        if (storage.Result.Outcome == "error")
                        {
                            errorCode = storage.Result.ErrorCode ?? "artifact_storage_flow_failed";
                            errorMessage = storage.Result.ErrorMessage ?? "The Artifact storage Flow failed.";
                            eventName = "failed";
                        }
                        else
                        {
                            var durableId = DurableArtifactId(storage.Result.Output, storage.RunId);
                            projected = new(durableId, captured.FileName, captured.MediaType, "durable",
                                storage.RunId, captured.LocalArtifactId ?? captured.ArtifactId);
                        }
                    }
                    stepArtifacts.Add(projected);
                }
                var candidates = transitions
                    .Where(value => value.FromStep == current && string.Equals(value.Event, eventName, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(value => value.Priority ?? int.MaxValue)
                    .ToArray();
                FlowTransitionDefinition? transition = null;
                foreach (var candidate in candidates)
                {
                    if (candidate.Condition is null
                        || (await EvaluateExpressionAsync(candidate.Condition,
                            new(material.Input, outputs, output), cancellationToken))?.ValueKind == JsonValueKind.True)
                    {
                        transition = candidate;
                        break;
                    }
                }
                var inspectedContracts = BoundedArtifactContracts(artifactContracts);
                await session.AppendEventAsync(AwpExecutionEventKind.StepCompleted, location,
                    JsonSerializer.SerializeToElement(new
                    {
                        status = errorCode is null ? "succeeded" : "failed",
                        output,
                        contracts = StepContracts(material, graph, stepDefinition, errorCode is null),
                        artifactContracts = inspectedContracts,
                        moreArtifactContracts = inspectedContracts.Count < artifactContracts.Count,
                        selectedTransition = transition?.Id,
                        agentResourceId = executedAgent?.AgentName,
                        agentVersion = executedAgent?.Generation,
                        modelProfileResourceId = executedAgent?.ModelProfileName,
                        provider = executedAgentResult?.ProviderType,
                        usage = executedAgentResult?.Usage is null ? null : new
                        {
                            inputTokens = executedAgentResult.Usage.InputTokens,
                            outputTokens = executedAgentResult.Usage.OutputTokens,
                            totalTokens = executedAgentResult.Usage.TotalTokens
                        },
                        tool = executedTool is null ? null : new
                        {
                            executedTool.ToolName,
                            executedTool.ToolNamespace,
                            executedTool.ToolUid,
                            executedTool.ToolGeneration,
                            executedTool.ProviderName,
                            executedTool.ProviderNamespace,
                            executedTool.ProviderType,
                            executedTool.ExternalToolId
                        },
                        toolRoute = executedTool?.Route,
                        childFlowRunIds = childRunIds,
                        artifactStorageFlowRunId,
                        repeatIteration,
                        artifacts = stepArtifacts,
                        errorCode,
                        errorDetails,
                        errorOrigin,
                        error = errorMessage
                    }), null, cancellationToken);
                if (stepDefinition is OutputFlowStepDefinition) break;
                if (transition is null && errorCode is not null)
                    throw new AwpExecutionNotSupportedException(errorCode, errorMessage ?? "The Flow step failed.") { Details = errorDetails, Origin = errorOrigin };
                if (transition is null)
                    throw new AwpExecutionNotSupportedException("flow_transition_missing",
                        $"No '{eventName}' transition leaves step '{current}'.");
                transitionFailure = errorCode is not null ? new FlowRunError(errorCode, errorMessage ?? "The Flow step failed.", errorDetails) { Origin = errorOrigin }
                    : stepDefinition is TransformFlowStepDefinition or ConditionFlowStepDefinition ? transitionFailure : null;
                current = transition.ToStep;
                transitionOutput = output?.Clone();
            }
        }
        finally
        {
            foreach (var captured in cleanupArtifacts.Where(value =>
                value.Cleanup != FlowStepArtifactCleanupMode.Never))
            {
                try
                {
                    await session.Client.CleanupFlowArtifactAsync(new(session.Context,
                        captured.Step.StepExecutionId, captured.Artifact), CancellationToken.None);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception,
                        "Could not clean staged Artifact {ArtifactId} for Flow Run {FlowRunId}, step {StepDefinitionId}",
                        captured.Artifact.ArtifactId, material.RunId, captured.Step.StepDefinitionId);
                }
            }
        }
        if (final is null)
            throw new AwpExecutionNotSupportedException("flow_output_missing", "The Flow completed without reaching an Output step.");
        return final;
    }

    private async Task<AwpChildExecutionResult> ExecuteChildFlowAsync(
        AwpAssignmentSession session,
        AwpFlowStepLocation step,
        JsonElement input,
        string purpose,
        int? iteration,
        CancellationToken cancellationToken, AwpProcessUnit? processUnit = null)
    {
        var child = await session.Client.CreateChildFlowAsync(new(session.Context,
            step.StepExecutionId, input, purpose, iteration)
        { ProcessUnit = processUnit }, cancellationToken);
        if (child.Status is "Succeeded" or "Failed" or "TimedOut" or "Cancelled")
            return new(child.RunId, child.FlowId ?? child.Material?.FlowId ?? string.Empty,
                child.FlowNamespace ?? child.Material?.FlowNamespace ?? string.Empty,
                child.FlowVersion ?? child.Material?.FlowVersion ?? string.Empty, new(child.Output, child.OutputName, child.Outcome,
                    child.ErrorCode, child.ErrorMessage, child.ErrorDetails, child.ErrorOrigin?.Deserialize<FlowFailureOrigin>(JsonOptions)));
        if (child.Material is null)
            throw new AwpExecutionNotSupportedException("child_flow_material_missing",
                $"Child Flow Run '{child.RunId}' has no execution material.");
        await session.AppendEventAsync(AwpExecutionEventKind.RunStarted,
            new(child.RunId), null, null, cancellationToken);
        try
        {
            var result = await ExecuteFlowAsync(session, child.Material, cancellationToken);
            await session.AppendEventAsync(AwpExecutionEventKind.RunCompleted,
                new(child.RunId), JsonSerializer.SerializeToElement(new
                {
                    status = result.Outcome == "error" ? "failed" : "succeeded",
                    output = result.Output,
                    outputName = result.OutputName,
                    outcome = result.Outcome,
                    errorCode = result.ErrorCode,
                    error = result.ErrorMessage,
                    errorDetails = result.ErrorDetails,
                    errorOrigin = result.ErrorOrigin
                }), null, cancellationToken);
            return new(child.RunId, child.Material.FlowId, child.Material.FlowNamespace,
                child.Material.FlowVersion, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                await session.AppendEventAsync(AwpExecutionEventKind.RunCompleted, new(child.RunId),
                    JsonSerializer.SerializeToElement(new { status = "cancelled", outcome = "error", errorCode = "flow_run_cancelled" }), null, CancellationToken.None);
            }
            catch (Exception cleanupError) when (cleanupError is not OutOfMemoryException)
            { logger.LogWarning("Process cancellation projection deferred: {ErrorType}", cleanupError.GetType().Name); }
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var code = exception switch
            {
                AwpExecutionNotSupportedException unsupported => unsupported.Code,
                AwpClientException client => client.Code,
                _ => "child_flow_execution_failed"
            };
            var origin = (exception as AwpExecutionNotSupportedException)?.Origin
                ?? new(child.RunId, child.Material.Definition.Deserialize<FlowVersion>(JsonOptions)?.Graph?.EntryStep ?? "Agent", ProcessUnitKey(child.Material));
            var result = new AwpAssignmentExecutionResult(null, null, "error", code, exception.Message, FailureDetails(exception), origin);
            await session.AppendEventAsync(AwpExecutionEventKind.RunCompleted,
                new(child.RunId), JsonSerializer.SerializeToElement(new
                {
                    status = code == "flow_run_timed_out" ? "timedOut" : "failed",
                    outcome = "error",
                    errorCode = code,
                    error = exception.Message,
                    errorDetails = result.ErrorDetails,
                    errorOrigin = result.ErrorOrigin
                }), null, cancellationToken);
            return new(child.RunId, child.Material.FlowId, child.Material.FlowNamespace,
                child.Material.FlowVersion, result);
        }
    }

    private static string? ProcessUnitKey(AwpRootFlowExecutionMaterial material) =>
        material.ProcessOrigin?.Deserialize<FlowProcessRunOrigin>(JsonOptions)?.UnitKey;

    private static async Task RunProcessUnitsAsync(AwpAssignmentSession session, AwpFlowStepLocation step,
        int count, int maximumConcurrency, Func<int, Task> execute, CancellationToken token, bool closeAdmission = true)
    {
        var parallelism = session.IsInsideProcess ? 1 : Math.Min(maximumConcurrency, session.MaximumProcessConcurrency);
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions
            { MaxDegreeOfParallelism = parallelism, CancellationToken = token }, async (index, _) =>
            {
                await session.ExecuteProcessUnitAsync(async () => { await execute(index); return true; }, token);
            });
        }
        finally
        {
            if (closeAdmission && !token.IsCancellationRequested)
                await session.Client.CloseProcessAsync(new(session.Context, step.StepExecutionId), token);
        }
    }

    private async Task<JsonElement> ProcessValuesAsync(AwpAssignmentSession session, AwpFlowStepLocation step,
        IReadOnlyList<JsonElement> units, int concurrency, List<string> childRunIds,
        List<AwpChildExecutionResult> childExecutions, CancellationToken token, int firstOrdinal = 0, bool closeAdmission = true)
    {
        var children = new AwpChildExecutionResult?[units.Count];
        try
        {
            await RunProcessUnitsAsync(session, step, units.Count, concurrency, async index =>
            {
                var ordinal = firstOrdinal + index;
                children[index] = await ExecuteChildFlowAsync(session, step, units[index], "process", ordinal, token,
                    new($"unit-{ordinal}", ordinal, TotalUnits: closeAdmission ? units.Count : null));
            }, token, closeAdmission);
        }
        finally
        {
            foreach (var child in children.OfType<AwpChildExecutionResult>())
            { childRunIds.Add(child.RunId); childExecutions.Add(child); }
        }
        var failed = children.OfType<AwpChildExecutionResult>().FirstOrDefault(child => child.Result.Outcome == "error");
        if (failed is not null) throw new AwpExecutionNotSupportedException(failed.Result.ErrorCode ?? "process_failed",
            failed.Result.ErrorMessage ?? "Process execution failed.")
        { Details = failed.Result.ErrorDetails, Origin = failed.Result.ErrorOrigin };
        return JsonSerializer.SerializeToElement(children.Select(child => child!.Result.Output));
    }

    private async Task<JsonElement> ProcessCollectionAsync(AwpAssignmentSession session, AwpFlowStepLocation step,
        ForeachFlowStepDefinition iteration, FlowCollectionSource source, JsonElement arguments,
        List<string> childRunIds, List<AwpChildExecutionResult> childExecutions, CancellationToken token)
    {
        var outputs = new List<JsonElement>();
        for (var index = 0; index < source.MaximumPages; index++)
        {
            var page = await session.Client.ReadCollectionPageAsync(new(session.Context, step.StepExecutionId, index, arguments), token);
            if (page.FirstOrdinal != outputs.Count || page.Items.Count > iteration.MaximumItems - outputs.Count)
                throw new AwpExecutionNotSupportedException("foreach_source_page_invalid", "The admitted page has unexpected item ordinals.");
            var results = await ProcessValuesAsync(session, step, page.Items, iteration.MaximumConcurrency,
                childRunIds, childExecutions, token, page.FirstOrdinal, closeAdmission: false);
            outputs.AddRange(results.EnumerateArray());
            if (!page.IsLast) continue;
            await session.Client.CloseProcessAsync(new(session.Context, step.StepExecutionId), token);
            return JsonSerializer.SerializeToElement(outputs);
        }
        throw new AwpExecutionNotSupportedException("foreach_source_page_limit", "The collection exceeds the declared page limit.");
    }

    private async Task<JsonElement> ProcessArtifactsAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, ForeachArtifactsFlowStepDefinition definition,
        FlowExecutionContext context, AwpFlowStepLocation step, List<string> childRunIds,
        List<AwpChildExecutionResult> childExecutions, List<InvocationDataContracts> artifactContracts, CancellationToken cancellationToken)
    {
        var input = definition.ArtifactsMapping is { } mapping
            ? await ResolveJsonAsync(mapping, context, cancellationToken)
            : context.TransitionOutput ?? JsonSerializer.SerializeToElement<object?>(null);
        // Source-bound transformations use the exact { value, parameters } composition envelope.
        // Unwrap only this shape; never fall back to another input when an explicit mapping is wrong.
        if (input.ValueKind == JsonValueKind.Object && input.EnumerateObject().Count() == 2
            && input.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
            && input.TryGetProperty("value", out var value))
            input = value;
        var items = input.ValueKind == JsonValueKind.Array ? input
            : input.ValueKind == JsonValueKind.Object && input.TryGetProperty("artifacts", out var artifacts) ? artifacts
            : throw new AwpExecutionNotSupportedException("artifact_processing_manifest_required", "Artifact processing requires an Artifact array or manifest.");
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > definition.MaximumArtifacts)
            throw new AwpExecutionNotSupportedException("artifact_processing_manifest_invalid", "Artifact processing requires a bounded ordered list.");
        var results = new List<JsonElement>();
        var entries = items.EnumerateArray().ToArray();
        var executions = new AwpChildExecutionResult?[entries.Length];
        var contractsByUnit = new InvocationDataContracts?[entries.Length];
        var outputCounts = new int[entries.Length];
        try
        {
            await RunProcessUnitsAsync(session, step, entries.Length, definition.MaximumConcurrency ?? 1, async index =>
            {
                var item = entries[index];
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var opened = (await session.Client.ProcessArtifactAsync(new(session.Context,
                        step.StepExecutionId, index, "open", item), cancellationToken)).Result;
                    if (opened.TryGetProperty("contractContext", out var metadata) && metadata.ValueKind == JsonValueKind.Object
                        && metadata.Deserialize<InvocationDataContracts>(JsonOptions) is { } contracts
                        )
                        contractsByUnit[index] = contracts;
                    var processingContext = context with
                    {
                        Input = JsonSerializer.SerializeToElement(new
                        {
                            artifact = opened.GetProperty("artifact"),
                            content = opened.GetProperty("content"),
                            inputAccess = opened.GetProperty("inputAccess"),
                            outputAccess = opened.GetProperty("outputAccess"),
                            parameters = material.Input.ValueKind == JsonValueKind.Object && material.Input.TryGetProperty("parameters", out var savedParameters) ? savedParameters : JsonSerializer.SerializeToElement(new { })
                        }),
                        TransitionOutput = opened
                    };
                    var processingInput = definition.ProcessingInputMapping is { } inputMapping
                        ? await ResolveJsonAsync(inputMapping, processingContext, cancellationToken) : processingContext.Input;
                    var child = await ExecuteChildFlowAsync(session, step, processingInput, "artifactProcessing", index, cancellationToken, new($"unit-{index}", index, TotalUnits: entries.Length));
                    executions[index] = child;
                    if (child.Result.Outcome == "error")
                    {
                        await session.Client.ProcessArtifactAsync(new(session.Context, step.StepExecutionId,
                            index, "abort", JsonSerializer.SerializeToElement(new { })), cancellationToken);
                        return;
                    }
                    var resultContext = context with
                    {
                        Input = child.Result.Output ?? JsonSerializer.SerializeToElement<object?>(null),
                        TransitionOutput = child.Result.Output
                    };
                    var output = definition.ResultMapping is { } resultMapping
                        ? await ResolveJsonAsync(resultMapping, resultContext, cancellationToken)
                        : child.Result.Output ?? JsonSerializer.SerializeToElement<object?>(null);
                    var prepared = (await session.Client.ProcessArtifactAsync(new(session.Context,
                        step.StepExecutionId, index, "prepare", output), cancellationToken)).Result;
                    outputCounts[index] = prepared.TryGetProperty("outputCount", out var count) ? count.GetInt32()
                        : prepared.TryGetProperty("artifacts", out var replayOutputs) ? replayOutputs.GetArrayLength() : 1;
                }
                catch
                {
                    try
                    {
                        await session.Client.ProcessArtifactAsync(new(session.Context, step.StepExecutionId,
                        index, "abort", JsonSerializer.SerializeToElement(new { })), CancellationToken.None);
                    }
                    catch (Exception cleanupError) when (cleanupError is not OutOfMemoryException)
                    { logger.LogWarning("Artifact processing draft cleanup was deferred: {ErrorType}", cleanupError.GetType().Name); }
                    throw;
                }
            }, cancellationToken);
        }
        finally
        {
            foreach (var child in executions.OfType<AwpChildExecutionResult>())
            { childRunIds.Add(child.RunId); childExecutions.Add(child); }
            artifactContracts.AddRange(contractsByUnit.OfType<InvocationDataContracts>());
        }
        var failed = executions.OfType<AwpChildExecutionResult>().FirstOrDefault(child => child.Result.Outcome == "error");
        if (failed is not null) throw new AwpExecutionNotSupportedException(failed.Result.ErrorCode ?? "artifact_processing_failed",
            failed.Result.ErrorMessage ?? "Artifact processing failed.")
        { Details = failed.Result.ErrorDetails, Origin = failed.Result.ErrorOrigin };

        // No retained output Artifact is registered until every processing region has succeeded.
        if (outputCounts.Sum() > definition.MaximumOutputArtifacts)
            throw new AwpExecutionNotSupportedException("artifact_processing_expansion_limit", "The complete output set exceeds the configured Artifact count.");
        for (var outputIndex = 0; outputIndex < entries.Length; outputIndex++)
        {
            var finalized = (await session.Client.ProcessArtifactAsync(new(session.Context,
                step.StepExecutionId, outputIndex, "finish", JsonSerializer.SerializeToElement(new { })), cancellationToken)).Result;
            if (finalized.TryGetProperty("artifacts", out var expanded)) results.AddRange(expanded.EnumerateArray().Select(item => item.Clone()));
            else results.Add(finalized);
        }
        for (var contractIndex = 0; contractIndex < artifactContracts.Count; contractIndex++)
            if (artifactContracts[contractIndex].ExpectedOutput is { } validated)
                artifactContracts[contractIndex] = artifactContracts[contractIndex] with { ExpectedOutput = validated with { Validated = true } };
        return JsonSerializer.SerializeToElement(new { artifacts = results });
    }

    private async Task<AgentExecutionResult> ExecuteFlowAgentAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, AwpExecutionAgentMaterial agent,
        AwpFlowStepLocation step, JsonElement input, CancellationToken cancellationToken, ResolvedDataContract? expected = null,
        AgentDeferredToolSession? deferred = null, SequentialDeferredWorkflowState? workflowCheckpoint = null,
        bool reviewConstraints = false)
    {
        AgentConstraintSession? constraintSession = null;
        if (reviewConstraints)
        {
            async Task<FlowAgentConstraintReview> Review(string? output, JsonElement? checkpoint, CancellationToken token)
            {
                var state = await session.Client.ReviewAgentConstraintsAsync(new(session.Context, step.StepExecutionId, output, checkpoint), token);
                return new(state.Accepted, state.Correction, state.ErrorCode, state.Candidate, state.Session)
                { ContractFailure = state.ContractFailure?.Deserialize<DataContractFailure>(JsonOptions) };
            }

            var restored = await Review(null, null, cancellationToken);
            constraintSession = new(restored, (output, checkpoint, token) => Review(output, checkpoint, token));
        }
        var turn = (await session.Client.OpenTurnAsync(new(session.Context, material.RunId, step, agent.ParticipantId),
            Guid.NewGuid(), cancellationToken)).Turn;
        var location = new AwpExecutionLocation(material.RunId, step, turn);
        await session.AppendEventAsync(AwpExecutionEventKind.TurnStarted, location,
            JsonSerializer.SerializeToElement(new { participantId = agent.ParticipantId }), null, cancellationToken);
        var chatClient = new AwpModelChatClient(session, agent, turn);
        var toolPipeline = new AwpToolExecutionPipeline(session, agent, turn);
        var factory = new AgentFrameworkRuntimeFactory(new AwpChatClientResolver(chatClient), loggerFactory,
            new GenAiObservabilityOptions { Enabled = true });
        DataContracts.Validate(DataContracts.Declared(agent.InputSchema, $"agent:{agent.AgentName}@{agent.Generation}/input"), input, "agent-input", material.RunId, agent.ParticipantId);
        var contracts = Contracts(material);
        var responseContract = expected ?? AgentDeclaredOutput(agent, contracts);
        var instructions = agent.Instructions;
        var runtime = await factory.CreateAsync(ToDefinition(agent) with { EffectiveInstructions = instructions }, agent.RevisionId,
            new AgentRuntimeContext(new AwpToolCatalog(agent.Tools), toolPipeline), cancellationToken);
        var result = await runtime.ExecuteAsync(new AgentExecutionRequest(input.GetRawText(), material.RunId,
            Execution: new AgentExecutionOptions { Streaming = RuntimeStreamingMode.Disabled },
            ToolExecution: new ToolExecutionScope
            {
                OwnerKind = ToolExecutionOwnerKind.FlowRun,
                ScopeRef = ExecutionScopeRef(session.Assignment.Scope),
                TenantId = TenantId(session.Assignment.Scope),
                WorkspaceId = WorkspaceId(session.Assignment.Scope),
                ExecutionId = material.RunId,
                FlowStepId = step.StepExecutionId.Value.ToString("D"),
                AgentGeneration = agent.Generation
            })
        { DeferredTool = deferred, ConstraintSession = constraintSession }, cancellationToken);
        if (result.Suspension is { } suspension && deferred is not null)
        {
            await session.AppendEventAsync(AwpExecutionEventKind.TurnCompleted, location, null, null, cancellationToken);
            var checkpointId = Guid.NewGuid().ToString("N");
            await session.Client.StoreCheckpointAsync(new(session.Context, checkpointId,
                workflowCheckpoint is null ? RuntimeDeferredToolProtocol.GraphCheckpointSchema
                    : RuntimeDeferredToolProtocol.WorkflowCheckpointSchema, material.Digest,
                workflowCheckpoint is null
                    ? JsonSerializer.SerializeToElement(new GraphContinuation(agent.ParticipantId, material.RunId,
                        material.FlowDefinitionHash, agent.RevisionId, suspension.Session, null), JsonOptions)
                    : JsonSerializer.SerializeToElement(workflowCheckpoint with { AgentSession = suspension.Session }, JsonOptions))
            {
                DeferredTools = suspension.Calls.Select(call => new AwpDeferredToolCall(
                    call.ToolId, call.CallId, turn.TurnId, turn.Attempt.TurnAttemptId, call.Arguments)).ToArray()
            }, cancellationToken);
            return result;
        }
        WarnIfEmptyResponse(material.RunId, agent.ParticipantId, result, chatClient);
        if (!string.IsNullOrEmpty(result.Output))
            await session.AppendEventAsync(AwpExecutionEventKind.ResponseDelta, location,
                JsonSerializer.SerializeToElement(new { content = result.Output }), null, cancellationToken);
        await session.AppendEventAsync(AwpExecutionEventKind.TurnCompleted, location,
            JsonSerializer.SerializeToElement(new { participantId = agent.ParticipantId }), null, cancellationToken);
        var effective = result with
        {
            ProviderType = chatClient.LastProviderType,
            ModelName = chatClient.LastModelId ?? result.ModelName
        };
        await session.AppendEventAsync(AwpExecutionEventKind.Diagnostic, location,
            JsonSerializer.SerializeToElement(new
            {
                model = effective.ModelName,
                provider = effective.ProviderType,
                inputTokens = effective.Usage?.InputTokens,
                outputTokens = effective.Usage?.OutputTokens,
                finishReason = chatClient.LastFinishReason,
                responseContentCount = chatClient.LastResponseContentCount,
                responseTextLength = chatClient.LastResponseTextLength,
                totalTokens = effective.Usage?.TotalTokens
            }), null, cancellationToken);
        EnsureFinalResponse(result, chatClient);
        return effective;
    }

    private void WarnIfEmptyResponse(string runId, string participantId, AgentExecutionResult result, AwpModelChatClient chatClient)
    {
        if (string.IsNullOrWhiteSpace(result.Output))
            logger.LogWarning("Agent produced no final text. Run {RunId}, Participant {ParticipantId}, Model {ModelId}, FinishReason {FinishReason}, ResponseContentCount {ResponseContentCount}, ResponseTextLength {ResponseTextLength}, OutputTokens {OutputTokens}",
                runId, participantId, chatClient.LastModelId, chatClient.LastFinishReason,
                chatClient.LastResponseContentCount, chatClient.LastResponseTextLength, result.Usage?.OutputTokens);
    }

    private static void EnsureFinalResponse(AgentExecutionResult result, AwpModelChatClient chatClient)
    {
        if (!string.IsNullOrWhiteSpace(result.Output)) return;
        var tokenLimit = string.Equals(chatClient.LastFinishReason, "length", StringComparison.OrdinalIgnoreCase);
        throw new AwpExecutionNotSupportedException(tokenLimit ? "model_output_token_limit" : "model_empty_response",
            tokenLimit
                ? "The model reached its generation token limit without producing a final answer. Increase the output token budget or review the reasoning settings."
                : "The model completed without producing a final answer. Review the model response and generation settings.");
    }

    private async Task<AwpFlowStepLocation> OpenStepAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, string stepDefinitionId, CancellationToken cancellationToken) =>
        (await session.Client.OpenStepAsync(new(session.Context, material.RunId, material.FlowVersion,
            material.FlowDefinitionHash, stepDefinitionId), Guid.NewGuid(), cancellationToken)).Step;

    private async Task CompleteStepAsync(AwpAssignmentSession session, AwpRootFlowExecutionMaterial material,
        string stepDefinitionId, JsonElement? output, string? selectedTransition, CancellationToken cancellationToken)
    {
        var step = await OpenStepAsync(session, material, stepDefinitionId, cancellationToken);
        var location = new AwpExecutionLocation(material.RunId, FlowStep: step);
        await session.AppendEventAsync(AwpExecutionEventKind.StepStarted, location, null, null, cancellationToken);
        await session.AppendEventAsync(AwpExecutionEventKind.StepCompleted, location,
            JsonSerializer.SerializeToElement(new { status = "succeeded", output, selectedTransition }), null, cancellationToken);
    }

    private static JsonElement ResolveMappedInput(JsonElement? mapping, JsonElement fallback,
        IReadOnlyDictionary<string, JsonElement?> outputs)
    {
        if (mapping is null) return outputs.Values.LastOrDefault()?.Clone() ?? fallback.Clone();
        return mapping.Value.Clone();
    }

    private static async ValueTask<JsonElement?> EvaluateExpressionAsync(string source,
        FlowExecutionContext context, CancellationToken cancellationToken)
    {
        var expressions = new FlowExpressionParser();
        var parsed = expressions.Parse(source);
        if (!parsed.IsValid)
            throw new AwpExecutionNotSupportedException("expression_invalid", parsed.Error!);
        return await expressions.EvaluateAsync(parsed.Expression!, context, cancellationToken);
    }

    private static async Task<string?> ResolveStringAsync(string source,
        FlowExecutionContext context, CancellationToken cancellationToken) =>
        source.StartsWith("${", StringComparison.Ordinal)
            ? (await EvaluateExpressionAsync(source, context, cancellationToken))?.ToString()
            : source;

    private static async Task<string?> ResolveFailureDetailsAsync(string source,
        FlowExecutionContext context, CancellationToken cancellationToken)
    {
        if (!source.StartsWith("${", StringComparison.Ordinal)) return source;
        var value = await EvaluateExpressionAsync(source, context, cancellationToken);
        return value is { ValueKind: JsonValueKind.Object }
            && value.Value.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : value?.ToString();
    }

    private static FlowExecutionContext ExecutionContext(
        AwpRootFlowExecutionMaterial material,
        FlowStepDefinition step,
        IReadOnlyDictionary<string, JsonElement?> outputs,
        JsonElement? transitionOutput,
        JsonElement? currentStepOutput = null) => new(
            material.Input,
            outputs,
            transitionOutput,
            new(
                material.RunId,
                material.RootFlowRunId ?? material.RunId,
                material.ParentFlowRunId,
                step.Name,
                material.CorrelationId,
                step.DisplayName),
            currentStepOutput);

    private static IReadOnlyDictionary<string, string> ArtifactProvenance(
        FlowStepDefinition step,
        AwpExecutionAgentMaterial? agent,
        AwpInvokeFlowToolResponse? tool,
        IReadOnlyList<string> childRunIds,
        AwpChildExecutionResult? child)
    {
        var provenance = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["invocationKind"] = step switch
            {
                AgentFlowStepDefinition => "agent",
                ToolFlowStepDefinition or ToolRouteFlowStepDefinition => "tool",
                FlowCallStepDefinition or RepeatFlowStepDefinition => "subFlow",
                OutputFlowStepDefinition => "flow",
                _ => step.Type()
            }
        };
        if (agent is not null)
        {
            provenance["agentResourceId"] = agent.AgentName;
            provenance["agentVersion"] = agent.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            provenance["modelProfileResourceId"] = agent.ModelProfileName;
        }
        if (tool is not null)
        {
            provenance["toolName"] = tool.ToolName;
            provenance["toolNamespace"] = tool.ToolNamespace;
            provenance["toolUid"] = tool.ToolUid.ToString("D");
            provenance["toolGeneration"] = tool.ToolGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture);
            provenance["toolExternalId"] = tool.ExternalToolId;
            provenance["providerName"] = tool.ProviderName;
            provenance["providerNamespace"] = tool.ProviderNamespace;
            provenance["providerType"] = tool.ProviderType;
            if (tool.Route is not null)
            {
                provenance["toolSetName"] = tool.Route.ToolSetName;
                provenance["toolSetNamespace"] = tool.Route.ToolSetNamespace;
                provenance["toolSetVersion"] = tool.Route.ToolSetVersion;
                provenance["toolRoute"] = tool.Route.Route;
            }
        }
        if (childRunIds.LastOrDefault() is { } childRunId)
            provenance["childFlowRunId"] = childRunId;
        if (child is not null)
        {
            provenance["childFlowName"] = child.FlowId;
            provenance["childFlowNamespace"] = child.FlowNamespace;
            provenance["childFlowVersion"] = child.FlowVersion;
        }
        return provenance;
    }

    private static string DurableArtifactId(JsonElement? output, string storageRunId)
    {
        if (output is not { ValueKind: JsonValueKind.Object } value
            || !value.TryGetProperty("flowRunArtifactId", out var id)
            || id.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(id.GetString()))
            throw new AwpExecutionNotSupportedException("flow_step_artifact_storage_result_invalid",
                $"Artifact storage Flow Run '{storageRunId}' did not return a flowRunArtifactId.");
        return id.GetString()!;
    }

    private static async Task<bool> EvaluateConditionAsync(ConditionFlowStepDefinition condition,
        FlowExecutionContext context, CancellationToken cancellationToken)
    {
        if (condition.Mode.Equals("Advanced", StringComparison.OrdinalIgnoreCase))
            return (await EvaluateExpressionAsync(condition.Expression!, context, cancellationToken))?.ValueKind
                == JsonValueKind.True;
        var left = condition.Left?.StartsWith("${", StringComparison.Ordinal) == true
            ? await EvaluateExpressionAsync(condition.Left, context, cancellationToken)
            : JsonSerializer.SerializeToElement(condition.Left);
        var leftText = left?.ToString() ?? string.Empty;
        var right = condition.Right;
        return condition.Operator.ToLowerInvariant() switch
        {
            "equals" => string.Equals(leftText, right, StringComparison.OrdinalIgnoreCase),
            "not equals" => !string.Equals(leftText, right, StringComparison.OrdinalIgnoreCase),
            "contains" => leftText.Contains(right ?? string.Empty, StringComparison.OrdinalIgnoreCase),
            "starts with" => leftText.StartsWith(right ?? string.Empty, StringComparison.OrdinalIgnoreCase),
            "ends with" => leftText.EndsWith(right ?? string.Empty, StringComparison.OrdinalIgnoreCase),
            "greater than" => Compare(leftText, right) > 0,
            "greater than or equal" => Compare(leftText, right) >= 0,
            "less than" => Compare(leftText, right) < 0,
            "less than or equal" => Compare(leftText, right) <= 0,
            "is empty" => string.IsNullOrEmpty(leftText),
            "is not empty" => !string.IsNullOrEmpty(leftText),
            _ => throw new AwpExecutionNotSupportedException("condition_operator_unsupported",
                $"Condition operator '{condition.Operator}' is not supported.")
        };
    }

    private static int Compare(string left, string? right)
    {
        if (decimal.TryParse(left, System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var leftNumber)
            && decimal.TryParse(right, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var rightNumber))
            return leftNumber.CompareTo(rightNumber);
        return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<JsonElement> ResolveJsonAsync(JsonElement value,
        FlowExecutionContext context, CancellationToken cancellationToken)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            if (text.StartsWith("${steps.", StringComparison.Ordinal) && text.EndsWith('}')
                && !text.Contains("==", StringComparison.Ordinal) && !text.Contains("!=", StringComparison.Ordinal)
                && !text.Contains('<') && !text.Contains('>'))
            {
                var parser = new FlowExpressionParser();
                var parsed = parser.Parse(text);
                if (parsed.Expression is { } expression && !parser.Validate(expression, new(context.StepOutputs.Keys.ToArray())).IsValid)
                    throw new DataContractException("data_contract_mapping_unavailable", new("output-mapping",
                        $"flow:{context.Execution?.FlowRunId}/step:{context.Execution?.StepName}/mapping",
                        expression.Body[..Math.Min(expression.Body.Length, 2048)], "step_output_reference",
                        "available step output", "unavailable step output", context.Execution?.FlowRunId,
                        context.Execution?.StepName, "data_contract_mapping_unavailable"));
            }
            return text.StartsWith("${", StringComparison.Ordinal) && text.EndsWith('}')
                ? (await EvaluateExpressionAsync(text, context, cancellationToken))?.Clone()
                    ?? JsonSerializer.SerializeToElement<object?>(null)
                : value.Clone();
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
                result[property.Name] = await ResolveJsonAsync(property.Value, context, cancellationToken);
            return JsonSerializer.SerializeToElement(result);
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            var result = new List<JsonElement>();
            foreach (var item in value.EnumerateArray())
                result.Add(await ResolveJsonAsync(item, context, cancellationToken));
            return JsonSerializer.SerializeToElement(result);
        }
        return value.Clone();
    }

    private static ExecutableAgentDefinition ToDefinition(AwpExecutionAgentMaterial agent) => new()
    {
        AgentId = agent.AgentId,
        AgentKey = agent.AgentName,
        DisplayName = agent.DisplayName,
        Description = agent.Description,
        AgentVersion = agent.Generation,
        EffectiveInstructions = agent.Instructions,
        InputSchema = agent.InputSchema,
        OutputSchema = agent.OutputSchema,
        ModelProfileName = agent.ModelProfileName,
        ModelProfileNamespace = ResourceNamespace.Parse(agent.ModelProfileNamespace),
        RuntimeProfileName = agent.RuntimeProfileName,
        RuntimeProfileNamespace = ResourceNamespace.Parse(agent.RuntimeProfileNamespace),
        EffectiveToolNames = agent.Tools.Select(tool => tool.Id).ToArray(),
        MiddlewareIds = [],
        ContextProviderIds = [],
        Capabilities = [],
        Handler = agent.Handler,
        DefinitionHash = agent.DefinitionHash
    };

    private static string FormatInput(AwpDirectAgentExecutionMaterial material)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(material.Context)) builder.AppendLine(material.Context);
        foreach (var message in material.Messages)
            builder.Append(message.Role).Append(": ").AppendLine(message.Content);
        return builder.ToString().Trim();
    }

    private static WorkspaceId ParseWorkspace(string value) => Guid.TryParse(value, out var id) && id != Guid.Empty
        ? new WorkspaceId(id)
        : throw new InvalidOperationException("The assignment Workspace identity is invalid.");

    private static ResourceScopeRef ExecutionScopeRef(AwpWorkspaceScope scope) =>
        string.IsNullOrWhiteSpace(scope.ScopeRef)
            ? ResourceScopeRef.Workspace(ParseWorkspace(scope.WorkspaceId).Value)
            : ResourceScopeRef.Parse(scope.ScopeRef);

    private static WorkspaceId? WorkspaceId(AwpWorkspaceScope scope) =>
        ExecutionScopeRef(scope) is { Kind: ResourceScopeKind.Workspace, TargetId: { } workspaceId }
            ? new WorkspaceId(workspaceId)
            : null;

    private static Guid? TenantId(AwpWorkspaceScope scope) =>
        ExecutionScopeRef(scope).Kind == ResourceScopeKind.Instance ? null : scope.TenantId;

    private static FlowRunScope FlowScope(AwpWorkspaceScope scope, Guid principalId) =>
        ExecutionScopeRef(scope).Kind switch
        {
            ResourceScopeKind.Instance => FlowRunScope.Instance(principalId),
            ResourceScopeKind.Tenant => FlowRunScope.Tenant(scope.TenantId, principalId),
            ResourceScopeKind.Workspace => FlowRunScope.Workspace(scope.TenantId, WorkspaceId(scope)!.Value, principalId),
            _ => throw new InvalidOperationException("The assignment execution scope is invalid.")
        };
}

internal class AwpExecutionNotSupportedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
    public string? Details { get; init; }
    public FlowFailureOrigin? Origin { get; init; }
}

internal sealed class AwpExecutionTimedOutException(bool direct = false)
    : AwpExecutionNotSupportedException(direct ? "runtime_run_timed_out" : "flow_run_timed_out",
        "The Run exceeded its execution timeout.");

internal sealed record AwpAssignmentExecutionResult(
    JsonElement? Output,
    string? OutputName = null,
    string? Outcome = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? ErrorDetails = null,
    FlowFailureOrigin? ErrorOrigin = null)
{
    public bool SuspendedForTool { get; init; }
}

internal sealed record AwpChildExecutionResult(
    string RunId,
    string FlowId,
    string FlowNamespace,
    string FlowVersion,
    AwpAssignmentExecutionResult Result);

internal sealed record AwpCapturedFlowArtifact(
    AwpFlowStepLocation Step,
    AwpFlowArtifact Artifact,
    FlowStepArtifactCleanupMode Cleanup);
