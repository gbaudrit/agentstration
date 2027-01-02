using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Aep.MicrosoftExtensionsAI;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeWorkerOperationGateway(
    IChatClientResolver chatClients,
    IToolExecutionPipeline toolExecution,
    IArtifactStore artifacts,
    IRuntimeExecutionStateStore executionStates,
    IFlowRepository flowRunRepository,
    IFlowToolExecutor flowToolExecutor,
    IFlowToolSetResolver flowToolSetResolver,
    IFlowStepArtifactCapture flowArtifactCapture,
    FlowRunService flowRuns,
    TimeProvider timeProvider,
    IRequestContextScopeFactory requestScopes,
    ILogger<RuntimeWorkerOperationGateway> logger,
    Agentstration.Infrastructure.Artifacts.ArtifactProcessingService? artifactProcessing = null,
    IRuntimeRunStore? runtimeRuns = null,
    IFlowRunEventSink? flowEvents = null,
    ToolResponseCaptures? captures = null,
    ToolExecutionCaptureOptions? captureOptions = null,
    IEnumerable<IDeferredToolReplayVerifier>? replayVerifiers = null,
    StoreProducerRegistry? storeProducers = null,
    StoreProducerRefreshService? producerRefresh = null,
    IFlowRunExecutionScope? flowScopes = null,
    RuntimeFlowCollectionTraversal? collectionTraversal = null,
    ExecutionCausalEvidenceRecorder? usageEvidence = null,
    ToolRetryDefaults? toolRetries = null,
    FlowContentOptions? flowContentOptions = null,
    IRuntimeDeferredPayloadProtector? deferredPayloads = null,
    RuntimeDeferredToolOptions? deferredToolOptions = null) : IRuntimeWorkerOperationGateway, IDisposable
{
    private readonly FlowAgentConstraintLedger constraints = new(executionStates, timeProvider, deferredPayloads,
        deferredToolOptions?.PreserveToolDefinitionsDuringOutputCorrection == true);
    private readonly RuntimeDataSourceQueryContinuations queryContinuations = new(executionStates, timeProvider);
    private static readonly JsonSerializerOptions ProcessJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions CaptureJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private const string ArtifactRuntimeType = "awp-artifact-v1";

    private static bool MatchesFunctionLiterals(JsonElement mapping, JsonElement value)
    {
        if (mapping.ValueKind == JsonValueKind.String && mapping.GetString()!.Contains("${", StringComparison.Ordinal)) return true;
        if (mapping.ValueKind != value.ValueKind) return false;
        if (mapping.ValueKind == JsonValueKind.Object)
            return mapping.EnumerateObject().All(property => value.TryGetProperty(property.Name, out var actual) && MatchesFunctionLiterals(property.Value, actual))
                && mapping.EnumerateObject().Count() == value.EnumerateObject().Count();
        if (mapping.ValueKind == JsonValueKind.Array)
            return mapping.GetArrayLength() == value.GetArrayLength() && mapping.EnumerateArray().Zip(value.EnumerateArray(), MatchesFunctionLiterals).All(matches => matches);
        return JsonElement.DeepEquals(mapping, value);
    }

    public async Task<JsonElement> ProcessArtifactAsync(ResourceScopeRef executionScopeRef, Agentstration.Resources.WorkspaceId workspaceId,
        string flowRunId, string stepDefinitionId, int index, string action, JsonElement arguments, CancellationToken cancellationToken)
    {
        var (run, step) = await GetFlowStepAsync(executionScopeRef, flowRunId, stepDefinitionId, cancellationToken);
        if (run.WorkspaceId != workspaceId || step is not ForeachArtifactsFlowStepDefinition processing)
            throw new RuntimeGovernedOperationException("artifact_processing_scope_invalid", "Artifact processing requires its owning Flow step.");
        var scope = await ValidateFlowScopeAsync(run, workspaceId, cancellationToken);
        using var requestScope = flowScopes?.Enter(scope) ?? EnterScope(scope);
        return await (artifactProcessing ?? throw new RuntimeGovernedOperationException("artifact_processing_unavailable", "Artifact processing is unavailable."))
            .ExecuteOwnerAsync(run, processing, index, action, arguments, cancellationToken);
    }

    public async Task<RuntimeGovernedModelResponse> InvokeModelAsync(
        RuntimeGovernedModelRequest request,
        CancellationToken cancellationToken)
    {
        if (request.RunId is { } run && request.StepName is { } step
            && await ConstraintStepAsync(request.ExecutionScopeRef, run, step, cancellationToken) is not null)
            return await constraints.InvokeModelAsync(request, run, step,
                effective => InvokeProviderAsync(effective, cancellationToken), cancellationToken);
        return await InvokeProviderAsync(request, cancellationToken);
    }

    private async Task<RuntimeGovernedModelResponse> InvokeProviderAsync(
        RuntimeGovernedModelRequest request, CancellationToken cancellationToken)
    {
        var profileScopeRef = request.Agent.ModelProfileScopeRef ?? request.ExecutionScopeRef;
        using var requestScope = EnterScope(profileScopeRef, request.TenantId, request.PrincipalId, request.Delegation);
        var client = await chatClients.ResolveAsync(profileScopeRef, request.Agent.ModelProfileNamespace,
            request.Agent.ModelProfileName, cancellationToken);
        var messages = ToMessages(request);
        var options = ToOptions(request);
        var metadata = client.GetService(typeof(ModelChatClientMetadata)) as ModelChatClientMetadata;
        var call = StartModelCall(request, metadata?.ContributionId) with
        {
            OutputFormat = SelectOutputFormat(request, options, metadata, streaming: false)
        };
        ChatResponse response;
        try
        {
            response = await client.GetResponseAsync(messages, options, cancellationToken);
        }
        catch (Exception exception)
        {
            await RecordInterruptedModelCallAsync(request, call, messages, options);
            if (exception is AepProtocolException { Code: AepProtocol.ModelContinuationMissing })
                throw new RuntimeGovernedOperationException(AepProtocol.ModelContinuationMissing,
                    "The model requested a Tool without returning its required continuation.", exception);

            throw;
        }
        var contents = response.Messages.SelectMany(value => value.Contents).Select(ToContent).OfType<RuntimeGovernedModelContent>().ToArray();
        var result = new RuntimeGovernedModelResponse(
            contents,
            response.ModelId,
            response.FinishReason?.ToString(),
            ToInt32(response.Usage?.InputTokenCount),
            ToInt32(response.Usage?.OutputTokenCount),
            metadata?.ContributionId,
            ToInt32(response.Usage?.TotalTokenCount))
        {
            InferenceMetrics = InferenceMetrics(response.AdditionalProperties, response.Usage?.CachedInputTokenCount)
        };
        await RecordModelCallAsync(request, call with
        {
            Succeeded = true,
            Model = result.ModelId,
            RequestedTools = contents.Any(value => value is RuntimeGovernedModelToolCall),
            RequestedToolCallIds = RequestedToolIds(contents),
            Usage = new(result.InputTokens, result.OutputTokens, result.TotalTokens),
            InferenceMetrics = result.InferenceMetrics
        }, messages, options, cancellationToken, contents);
        return result;
    }

    public async IAsyncEnumerable<RuntimeGovernedModelUpdate> StreamModelAsync(
        RuntimeGovernedModelRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var profileScopeRef = request.Agent.ModelProfileScopeRef ?? request.ExecutionScopeRef;
        using var requestScope = EnterScope(profileScopeRef, request.TenantId, request.PrincipalId, request.Delegation);
        var client = await chatClients.ResolveAsync(profileScopeRef, request.Agent.ModelProfileNamespace,
            request.Agent.ModelProfileName, cancellationToken);
        var metadata = client.GetService(typeof(ModelChatClientMetadata)) as ModelChatClientMetadata;
        var messages = ToMessages(request);
        var options = ToOptions(request);
        var call = StartModelCall(request, metadata?.ContributionId) with
        {
            OutputFormat = SelectOutputFormat(request, options, metadata, streaming: true)
        };
        var toolCallIds = new HashSet<Guid>();
        try
        {
            await foreach (var update in client.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                var usage = update.Contents.OfType<UsageContent>().Aggregate(new AgentExecutionUsage(),
                    (counts, report) => AddUsage(counts, new(ToInt32(report.Details.InputTokenCount),
                        ToInt32(report.Details.OutputTokenCount), ToInt32(report.Details.TotalTokenCount))));
                var contents = update.Contents.Select(ToContent).OfType<RuntimeGovernedModelContent>().ToArray();
                toolCallIds.UnionWith(RequestedToolIds(contents));
                var metrics = InferenceMetrics(update.AdditionalProperties,
                    update.Contents.OfType<UsageContent>().LastOrDefault()?.Details.CachedInputTokenCount);
                call = call with
                {
                    Usage = AddUsage(call.Usage, usage),
                    InferenceMetrics = metrics ?? call.InferenceMetrics,
                    Model = update.ModelId ?? call.Model,
                    RequestedTools = call.RequestedTools || contents.Any(value => value is RuntimeGovernedModelToolCall)
                };
                yield return new RuntimeGovernedModelUpdate(contents, update.ModelId, update.FinishReason?.ToString(),
                    usage.InputTokens, usage.OutputTokens, metadata?.ContributionId, usage.TotalTokens)
                {
                    InferenceMetrics = metrics
                };
            }
            call = call with { Succeeded = true, RequestedToolCallIds = toolCallIds.ToArray() };
        }
        finally
        {
            if (!call.Succeeded) await RecordInterruptedModelCallAsync(request, call with { RequestedToolCallIds = toolCallIds.ToArray() }, messages, options);
        }
        await RecordModelCallAsync(request, call, messages, options, cancellationToken);
    }

    private RuntimeModelCall StartModelCall(RuntimeGovernedModelRequest request, string? provider) =>
        new(Guid.NewGuid(), request.Agent.AgentName, request.TurnId, timeProvider.GetUtcNow(), false, false,
            request.Messages.LastOrDefault()?.Contents.Any(value => value is RuntimeGovernedModelToolResult) == true,
            new(), provider)
        {
            TurnAttemptId = request.TurnAttemptId,
            StepExecutionId = request.StepExecutionId,
            ParticipantId = request.Agent.ParticipantId,
            AgentRevisionUid = request.Agent.RevisionUid != Guid.Empty ? request.Agent.RevisionUid : null,
            ModelProfile = request.Agent.ModelProfileName,
            IsOutputCorrection = request.IsOutputCorrection,
            ReceivedToolCallIds = request.Messages.SelectMany(message => message.Contents)
                .OfType<RuntimeGovernedModelToolResult>().Select(result => RuntimeToolCallIdentity.FromModelCallId(result.CallId))
                .Distinct().ToArray()
        };

    private static Guid[] RequestedToolIds(IEnumerable<RuntimeGovernedModelContent> contents) =>
        contents.OfType<RuntimeGovernedModelToolCall>().Select(call => RuntimeToolCallIdentity.FromModelCallId(call.CallId))
            .Distinct().ToArray();

    private async Task RecordModelCallAsync(RuntimeGovernedModelRequest request, RuntimeModelCall call, ChatMessage[] messages,
        ChatOptions options, CancellationToken cancellationToken, IReadOnlyList<RuntimeGovernedModelContent>? output = null)
    {
        if (request.RunId is not { } runId) return;
        var completedAt = timeProvider.GetUtcNow();
        if (request.Options.PersistModelPrompt && request.AllowToolInputCapture)
        {
            var captured = await CaptureModelPromptAsync(request, runId, call.Id,
                messages[request.PreparedContext.Count..], options, output, completedAt, cancellationToken);
            call = call with { HasPrompt = captured };
        }
        if (call.Succeeded)
        {
            var captured = await CaptureModelToolInputAsync(request, runId, call.Id, messages, completedAt, cancellationToken);
            call = call with { HasToolInput = captured };
        }
        if (request.StepName is { } stepName)
        {
            var entry = await flowRunRepository.AppendRunEventAsync(new FlowRunEvent(request.ExecutionScopeRef, runId, 0,
                FlowRunEventType.ModelCallCompleted, stepName, JsonSerializer.SerializeToElement(call, ProcessJson), completedAt),
                cancellationToken);
            if (flowEvents is not null) await flowEvents.PublishAsync(entry, cancellationToken);
        }
        else if (runtimeRuns is not null)
        {
            await runtimeRuns.AppendEventAsync(new RuntimeRunEvent
            {
                ScopeRef = request.ExecutionScopeRef,
                RunId = runId,
                EventId = call.Id,
                Kind = RuntimeRunEventKind.ModelCallCompleted,
                Timestamp = completedAt,
                ModelCall = call
            }, cancellationToken);
        }
    }

    private async Task<bool> CaptureModelToolInputAsync(RuntimeGovernedModelRequest request, string runId, Guid modelCallId,
        ChatMessage[] messages, DateTimeOffset completedAt, CancellationToken cancellationToken)
    {
        if (captures is null || captureOptions is null || !request.AllowToolInputCapture
            || !(request.Options.PersistToolResponses ?? captureOptions.PersistResponses))
            return false;

        var toolInput = messages.Where(message => message.Role == ChatRole.Tool)
            .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
            .Select(result => new { result.CallId, result.Result }).ToArray();
        if (toolInput.Length == 0) return false;

        var owner = request.StepName is null ? ToolExecutionOwnerKind.RuntimeRun : ToolExecutionOwnerKind.FlowRun;
        var payload = ToolResponseCapture.Bounded(JsonSerializer.Serialize(toolInput, CaptureJson), captureOptions.MaximumResponseLength);
        try
        {
            await captures.StoreModelInputAsync(owner, request.ExecutionScopeRef, runId, modelCallId, payload, completedAt, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Tool input for model call {ModelCallId} in run {RunId} could not be retained: {ErrorType}",
                modelCallId, runId, exception.GetType().Name);
            return false;
        }
    }

    private async Task<bool> CaptureModelPromptAsync(RuntimeGovernedModelRequest request, string runId, Guid modelCallId,
        ChatMessage[] messages, ChatOptions options, IReadOnlyList<RuntimeGovernedModelContent>? output,
        DateTimeOffset completedAt, CancellationToken cancellationToken)
    {
        if (captures is null || captureOptions is null) return false;

        try
        {
            var prompt = JsonSerializer.Serialize(new
            {
                options.Instructions,
                Messages = messages.Select(message => new
                {
                    Role = message.Role.Value,
                    Content = message.Contents.OfType<TextContent>().Select(content => content.Text).ToArray()
                }).Where(message => message.Content.Length > 0)
            }, CaptureJson);
            var owner = request.StepName is null ? ToolExecutionOwnerKind.RuntimeRun : ToolExecutionOwnerKind.FlowRun;
            var limit = captureOptions.MaximumResponseLength;
            var payload = ToolResponseCapture.Bounded(prompt, limit);
            if (request.IsOutputCorrection && messages.LastOrDefault() is { } instruction && instruction.Role == ChatRole.User)
                payload = payload with { OutputCorrection = CaptureOutputCorrection(instruction, output, limit) };
            await captures.StoreModelPromptAsync(owner, request.ExecutionScopeRef, runId, modelCallId, payload, completedAt, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Prompt for model call {ModelCallId} in run {RunId} could not be retained: {ErrorType}",
                modelCallId, runId, exception.GetType().Name);
            return false;
        }
    }

    private static ModelOutputCorrectionCapture CaptureOutputCorrection(ChatMessage instruction,
        IReadOnlyList<RuntimeGovernedModelContent>? output, int limit)
    {
        var instructionText = string.Concat(instruction.Contents.OfType<TextContent>().Select(content => content.Text));
        var responseText = string.Concat((output ?? []).OfType<RuntimeGovernedModelText>().Select(content => content.Text));
        var reservedForResponse = Math.Min(responseText.Length, limit / 2);
        var capturedInstruction = ToolResponseCapture.Bounded(instructionText, limit - reservedForResponse);
        var capturedResponse = ToolResponseCapture.Bounded(responseText, limit - capturedInstruction.Content.Length);
        return new(capturedInstruction.Content, responseText.Length == 0 ? null : capturedResponse.Content,
            capturedInstruction.IsTruncated || capturedResponse.IsTruncated);
    }

    private async Task RecordInterruptedModelCallAsync(RuntimeGovernedModelRequest request, RuntimeModelCall call,
        ChatMessage[] messages, ChatOptions options)
    {
        try { await RecordModelCallAsync(request, call, messages, options, CancellationToken.None); }
        catch (Exception exception)
        {
            logger.LogWarning("Model call {ModelCallId} in run {RunId} could not be recorded: {ErrorType}",
                call.Id, request.RunId, exception.GetType().Name);
        }
    }

    private static AgentExecutionUsage AddUsage(AgentExecutionUsage current, AgentExecutionUsage next) =>
        new(AddCount(current.InputTokens, next.InputTokens), AddCount(current.OutputTokens, next.OutputTokens),
            AddCount(current.TotalTokens, next.TotalTokens));

    private static int? AddCount(int? current, int? next) => current is null ? next : next is null ? current
        : (int)Math.Min(int.MaxValue, (long)current.Value + next.Value);

    public void ValidateDeferredToolArguments(RuntimeExecutionToolMaterial tool, JsonElement arguments, bool redactPath = false)
    {
        try { ToolInputSchemaValidator.Validate(tool.InputSchema, NormalizeQueryArguments(tool, arguments)); }
        catch (ToolInputValidationException exception)
        {
            throw new RuntimeGovernedOperationException(exception.Code, "Deferred Tool arguments do not satisfy the published input contract.")
            {
                ContractFailure = RuntimeToolInputFailure.Create(exception.Code, tool.Name, redactPath ? null : exception.Path)
            };
        }
    }

    private static JsonElement NormalizeQueryArguments(RuntimeExecutionToolMaterial tool, JsonElement arguments)
    {
        if (!tool.UsesDataSourceQueryCursor || arguments.ValueKind != JsonValueKind.Object)
            return arguments;

        var argumentCount = arguments.EnumerateObject().Count();
        if (arguments.TryGetProperty("request", out var request))
        {
            // Remove one redundant envelope only when it has no siblings.
            if (argumentCount == 1 && request.ValueKind == JsonValueKind.Object
                && request.TryGetProperty("request", out var nested) && nested.ValueKind == JsonValueKind.Object
                && request.EnumerateObject().Count() == 1)
                return JsonSerializer.SerializeToElement(new { request = nested });

            return arguments;
        }

        // Only wrap known pagination fields. Leave duplicates and other fields to schema validation.
        var paginationFields = (arguments.TryGetProperty("pageSize", out _) ? 1 : 0)
            + (arguments.TryGetProperty("cursor", out _) ? 1 : 0);
        return paginationFields > 0 && argumentCount == paginationFields
            ? JsonSerializer.SerializeToElement(new { request = arguments })
            : arguments;
    }

    public async ValueTask<bool> CanReplayDeferredToolAsync(RuntimeExecutionMaterial material,
        RuntimeExecutionToolMaterial tool, JsonElement arguments, CancellationToken cancellationToken)
    {
        if (replayVerifiers is null) return false;

        using var requestScope = material.ScopeRef.Kind == ResourceScopeKind.Workspace
            && material.ScopeRef.TargetId == material.WorkspaceId.Value
            ? EnterScope(new FlowRunScope(material.TenantId, material.WorkspaceId, material.PrincipalId)
            { LogicalScopeRef = material.LogicalScopeRef, Delegation = material.VerifiedOrigin?.Delegation })
            : EnterScope(material.ScopeRef, material.TenantId, material.PrincipalId);
        return await CanReplayToolAsync(tool, NormalizeQueryArguments(tool, arguments), cancellationToken);
    }

    private async ValueTask<bool> CanReplayToolAsync(RuntimeExecutionToolMaterial tool, JsonElement arguments, CancellationToken cancellationToken)
    {
        foreach (var verifier in replayVerifiers ?? [])
            if (await verifier.CanReplayAsync(tool, arguments, cancellationToken)) return true;
        return false;
    }

    public async Task ValidateRequiredToolCallsAsync(ResourceScopeRef scopeRef, string runId, Guid? stepExecutionId,
        string? stepName, string agentRevisionId, IReadOnlyCollection<Guid> turnAttempts,
        IReadOnlyList<string> toolIds, CancellationToken cancellationToken)
    {
        var prefixes = turnAttempts.Select(id => $"awp:{id:D}:").ToArray();
        static bool IsAgentInvocation(string? id) => id is not null && !id.Contains(":relay:", StringComparison.Ordinal);
        bool IsTurnAttempt(string? invocationId) =>
            prefixes.Any(prefix => invocationId?.StartsWith(prefix, StringComparison.Ordinal) == true);

        if (stepExecutionId is { } stepId)
        {
            var events = await flowRunRepository.ListRunEventsExactAsync(scopeRef, runId, 0, cancellationToken);
            var calls = events.Where(value => value.Type is FlowRunEventType.ToolCallCompleted or FlowRunEventType.ToolCallFailed
                && ToolEventProperty(value, "AgentRevisionId") == agentRevisionId
                && IsAgentInvocation(ToolEventProperty(value, "InvocationId"))
                && ToolEventProperty(value, "ContextPreparationId") is null
                && (value.StepId == stepName
                    || value.StepId == stepId.ToString("D") && IsTurnAttempt(ToolEventProperty(value, "InvocationId")))).ToArray();
            foreach (var id in toolIds)
            {
                var matching = calls.Where(value => ToolEventProperty(value, "ToolId") == id);
                if (matching.Any(value => value.Type == FlowRunEventType.ToolCallCompleted)) continue;
                var failure = matching.LastOrDefault();
                throw RequiredToolFailure(id, failure is not null, failure is null ? null : ToolEventProperty(failure, "ErrorCode"));
            }
            return;
        }

        var runStore = runtimeRuns ?? throw new RuntimeGovernedOperationException("required_tool_evidence_unavailable",
            "Required Tool calls could not be verified.");
        var pending = toolIds.ToHashSet(StringComparer.Ordinal);
        var failures = new Dictionary<string, string?>(StringComparer.Ordinal);
        var cursor = 0L;
        while (pending.Count > 0)
        {
            var events = await runStore.ListEventsExactAsync(scopeRef, runId, cursor, cancellationToken);
            if (events.Count == 0) break;
            foreach (var value in events)
            {
                if (value.Kind is not (RuntimeRunEventKind.ToolCallCompleted or RuntimeRunEventKind.ToolCallFailed)
                    || value.ToolCall is not { } call || !pending.Contains(call.ToolId) || !IsAgentInvocation(call.InvocationId)
                    || !(call.AgentTurnAttemptId is { } attempt
                        ? turnAttempts.Contains(attempt) : IsTurnAttempt(call.InvocationId)))
                    continue;
                if (call.State == RuntimeRunState.Succeeded) pending.Remove(call.ToolId);
                else failures[call.ToolId] = call.ErrorCode;
            }
            cursor = events[^1].Sequence;
        }
        foreach (var id in toolIds)
            if (pending.Contains(id))
                throw RequiredToolFailure(id, failures.TryGetValue(id, out var cause), cause);
    }

    private static string? ToolEventProperty(FlowRunEvent executionEvent, string name) =>
        executionEvent.Payload is { ValueKind: JsonValueKind.Object } payload
        && payload.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;

    private static RuntimeGovernedOperationException RequiredToolFailure(string id, bool attempted, string? cause)
    {
        if (!attempted)
            return new("required_tool_not_called", $"Required Tool '{id}' was not called.") { RequiredToolId = id };
        var detail = cause is { Length: > 0 and <= 96 }
            && cause.All(value => char.IsAsciiLetterOrDigit(value) || value is '_' or '-' or '.') ? $" ({cause})" : string.Empty;
        return new("required_tool_call_failed", $"Required Tool '{id}' did not complete successfully{detail}.") { RequiredToolId = id };
    }

    internal async ValueTask<JsonElement?> ExecuteAgentToolWithRetriesAsync(RuntimeGovernedToolRequest request,
        ToolExecutionContext execution, CancellationToken cancellationToken)
    {
        var policy = request.Tool.Execution?.TechnicalRetry ?? toolRetries?.TechnicalRetry;
        if (request.InvocationOwner is not null || policy is not { MaximumRetries: > 0 }
            || request.Tool.Execution is not { } toolPolicy)
            return await toolExecution.ExecuteAsync(execution, cancellationToken);

        var deadline = timeProvider.GetUtcNow() + toolPolicy.TotalTimeout;
        if (execution.RunDeadline is { } runDeadline && runDeadline < deadline)
            deadline = runDeadline;
        execution = execution with { RunDeadline = deadline };
        if (execution.DispatchGate is { } gate)
        {
            // The pipeline opens the first lifecycle and checks access before the gate,
            // including on cached responses. Only physical retries re-enter the pipeline.
            var retryGate = new RetryingDispatchGate(gate, ExecuteAttemptsAsync);
            return (await toolExecution.ExecuteDetailedAsync(execution with { DispatchGate = retryGate }, cancellationToken)).Output;
        }

        return (await ExecuteAttemptsAsync(token => toolExecution.ExecuteDetailedAsync(execution, token), cancellationToken)).Output;

        async ValueTask<ToolInvocationResult> ExecuteAttemptsAsync(
            Func<CancellationToken, ValueTask<ToolInvocationResult>> first, CancellationToken token)
        {
            var context = execution with { DispatchGate = null };
            for (var retry = 0; ; retry++)
            {
                try
                {
                    if (retry == 0) return await first(token);
                    var attempt = context with { InvocationId = $"{context.InvocationId}:retry:{retry}" };
                    return await toolExecution.ExecuteDetailedAsync(attempt, token);
                }
                catch (Exception exception) when (retry < policy.MaximumRetries && !token.IsCancellationRequested
                    && RuntimeToolExecutionPolicy.IsTransientToolFailure(exception switch
                    {
                        ToolDefinitionInvocationException invocation => invocation.Code,
                        RuntimeGovernedOperationException governed => governed.Code,
                        _ => null
                    }))
                {
                    if (context.Arguments is not { } arguments
                        || !await CanReplayToolAsync(request.Tool, arguments, token))
                        throw;
                    var delay = policy.DelayForRetry(retry + 1);
                    var now = timeProvider.GetUtcNow();
                    if (delay >= deadline - now) throw;
                    var stateId = $"{context.InvocationId}/retry/{retry + 1}";
                    if (!await executionStates.TryCreateAsync(new(request.ExecutionScopeRef, request.RunId, "tool-invocation-retries",
                        stateId, JsonSerializer.SerializeToElement(now + delay), now), token))
                        throw;
                    await Task.Delay(delay, timeProvider, token);
                    if (timeProvider.GetUtcNow() >= deadline) throw;
                }
            }
        }
    }

    private sealed class RetryingDispatchGate(IToolDispatchGate gate,
        Func<Func<CancellationToken, ValueTask<ToolInvocationResult>>, CancellationToken, ValueTask<ToolInvocationResult>> attempts)
        : IToolDispatchGate
    {
        public ValueTask<ToolInvocationResult> DispatchAsync(Func<CancellationToken, ValueTask<ToolInvocationResult>> dispatch,
            CancellationToken ct) => gate.DispatchAsync(token => attempts(dispatch, token), ct);
    }

    public async Task<JsonElement?> InvokeToolAsync(RuntimeGovernedToolRequest request, CancellationToken cancellationToken)
    {
        using var requestScope = request.ExecutionScopeRef.Kind == ResourceScopeKind.Workspace
            && request.ExecutionScopeRef.TargetId == request.WorkspaceId.Value
            ? EnterScope(new FlowRunScope(request.TenantId, request.WorkspaceId, request.PrincipalId)
            { LogicalScopeRef = request.LogicalScopeRef, Delegation = request.Delegation }, request.VerifiedOrigin)
            : EnterScope(request.ExecutionScopeRef, request.TenantId, request.PrincipalId);
        try
        {
            if (request.Tool.ProviderId == RuntimeArtifactProcessingTools.Provider)
            {
                var run = (await flowRunRepository.GetRunExactAsync(request.ExecutionScopeRef, request.RunId, cancellationToken))?.Value
                    ?? throw new RuntimeGovernedOperationException("artifact_processing_scope_invalid", "The processing Flow is unavailable.");
                var operating = await ValidateFlowScopeAsync(run, request.WorkspaceId, cancellationToken);
                using var artifactScope = flowScopes?.Enter(operating) ?? EnterScope(operating);
                return await (artifactProcessing ?? throw new RuntimeGovernedOperationException("artifact_processing_unavailable", "Artifact processing is unavailable."))
                    .ExecuteToolAsync(run, request.Tool.ExternalId!, request.Arguments ?? JsonSerializer.SerializeToElement(new { }), cancellationToken);
            }
            var invocationId = $"awp:{request.TurnAttemptId:D}:{request.ToolCallId:D}";
            // AWP retains the request identity when retrying the same message.
            if (request.InvocationRequestId is { } requestId)
                invocationId = $"{invocationId}:{requestId:D}";
            var execution = new ToolExecutionContext
            {
                DispatchGate = await ResolveConstraintDispatchGateAsync(request, cancellationToken),
                OwnerKind = request.StepExecutionId is null ? ToolExecutionOwnerKind.RuntimeRun : ToolExecutionOwnerKind.FlowRun,
                ToolCallId = request.ToolCallId.ToString("D"),
                ModelToolCallId = request.ModelToolCallId,
                InvocationId = request.DeferredInvocationId is { } deferred ? $"awp-deferred:{deferred:D}" : invocationId,
                ToolId = request.Tool.CanonicalToolId ?? request.Tool.Id,
                BoundExposure = request.Tool.BoundExposure,
                KnowledgeDataSource = request.ContextPreparation is null ? request.Tool.KnowledgeDataSource : null,
                ContextPreparationId = request.ContextPreparation is null ? null : request.DeferredInvocationId ?? request.ToolCallId,
                QueryDispatch = new($"{request.Agent.ParticipantId}:{request.Agent.RevisionUid:N}:{request.StepExecutionId:N}",
                    request.ExecutionScopeRef, request.Tool.KnowledgeDataSource?.SnapshotRelease, request.TransientPayloads),
                BoundParticipantId = request.Agent.ParticipantId,
                BoundInvocationId = request.Tool.BoundExposure?.InvocationId,
                BoundConsumerScope = request.LogicalScopeRef ?? request.ExecutionScopeRef,
                VerifiedOrigin = request.VerifiedOrigin,
                ToolNamespace = request.Tool.Namespace,
                ToolName = request.Tool.Name,
                ToolProviderId = request.Tool.ProviderId,
                ToolProviderNamespace = request.Tool.ProviderNamespace,
                ExternalToolId = request.Tool.ExternalId,
                ToolScopeRef = request.Tool.ScopeRef,
                ToolUid = request.Tool.Uid,
                ToolGeneration = request.Tool.Generation,
                ToolProviderScopeRef = request.Tool.ProviderScopeRef,
                ToolProviderUid = request.Tool.ProviderUid,
                ToolProviderGeneration = request.Tool.ProviderGeneration,
                TenantId = request.TenantId,
                WorkspaceId = request.WorkspaceId,
                PrincipalId = request.PrincipalId,
                RunId = request.RunId,
                FlowStepId = request.StepExecutionId?.ToString("D"),
                FlowStepName = request.StepName,
                ScopeRef = request.ExecutionScopeRef,
                ExposedTools = request.Agent.Tools.Select(t => new ResourceReference(t.Id[(t.Id.LastIndexOf('/') + 1)..],
                    t.ScopeRef ?? request.ExecutionScopeRef, t.Namespace)).ToArray(),
                AgentId = request.Agent.AgentId.ToString("D"),
                AgentName = request.Agent.AgentName,
                AgentVersion = request.Agent.Generation,
                AgentGeneration = request.Agent.Generation,
                AgentRevisionId = request.Agent.RevisionId,
                TransientPayloads = request.TransientPayloads,
                HasSensitiveArguments = request.TransientPayloads || request.HasSecretInputs,
                RedactFailureDetails = request.DeferredInvocationId is not null,
                InvocationOwner = request.InvocationOwner,
                UsesAuthorityAttemptBudget = request.InvocationOwner is not null,
                AgentTurnAttemptId = request.ContextPreparation is null ? request.TurnAttemptId : null,
                RunDeadline = request.RunDeadline,
                PersistArguments = request.TransientPayloads || request.ContextPreparation is not null ? false : request.PersistArguments,
                PersistResponse = request.ContextPreparation is not null ? false : request.PersistResponse,
                Arguments = request.Arguments?.Clone()
            };
            if (request.ContextPreparation is not { } preparation)
            {
                if (!request.Tool.UsesDataSourceQueryCursor)
                    return await ExecuteAgentToolWithRetriesAsync(request, execution, cancellationToken);

                var normalized = request.Arguments is { } input
                    ? request with { Arguments = NormalizeQueryArguments(request.Tool, input) } : request;
                var arguments = await queryContinuations.ResolveAsync(normalized, cancellationToken);
                var queryResult = await ExecuteAgentToolWithRetriesAsync(request, execution with { Arguments = arguments }, cancellationToken);
                return await queryContinuations.ShortenAsync(request, queryResult, cancellationToken);
            }

            await toolExecution.ValidateAsync(execution, cancellationToken);
            var exposure = execution.BoundExposure;
            var target = exposure?.Resources.GetValueOrDefault("target");
            if (target?.Address.Kind == StoreResourceKinds.Store)
                await EnsureFreshContextAsync(target.Address, exposure!.Scope, preparation.ProducerDigest, execution, cancellationToken);

            var result = await toolExecution.ExecuteAsync(execution, cancellationToken) ?? throw ContextUnavailable();
            if (target?.Address.Kind == StoreResourceKinds.Store)
                await RequireContextProducersAsync(target.Address, exposure!.Scope, preparation.ProducerDigest, cancellationToken);
            return JsonSerializer.SerializeToElement(KnowledgeContextProviderService.Project(
                preparation.OutputPointer, preparation.MaximumBytes, result));
        }
        catch (Exception exception) when (request.ContextPreparation is not null
            && exception is KnowledgeProjectionException or StoreException)
        {
            throw ContextUnavailable();
        }
        catch (ToolInputValidationException exception)
        {
            throw new RuntimeGovernedOperationException(exception.Code,
                request.TransientPayloads ? "Ephemeral execution failed." : exception.Message, exception)
            {
                ContractFailure = new("tool-input", "tool", exception.Path, exception.Code,
                    "value matching the Tool input schema", "invalid", Code: exception.Code)
            };
        }
        catch (ToolDefinitionInvocationException exception)
        {
            logger.LogWarning("Governed Tool invocation failed with {ErrorCode}: {ErrorDetail}. ExecutionScope {ExecutionScopeRef}, LogicalScope {LogicalScopeRef}, Run {RunId}, Agent {AgentId}, Tool {ToolId}, ToolCall {ToolCallId}, TurnAttempt {TurnAttemptId}",
                exception.Code, request.TransientPayloads || request.DeferredInvocationId is not null ? exception.Code : exception.Message,
                request.ExecutionScopeRef.Value, request.LogicalScopeRef?.Value,
                request.RunId, request.Agent.AgentId, request.Tool.Id, request.ToolCallId, request.TurnAttemptId);
            throw new RuntimeGovernedOperationException(exception.Code, request.TransientPayloads ? "Ephemeral execution failed." : exception.Message, exception)
            { IsPublicDiagnostic = exception.IsPublicDiagnostic && !request.TransientPayloads && !request.HasSecretInputs };
        }
    }

    public void Dispose() => queryContinuations.Dispose();

    private async Task<StoreProducerInventory> RequireContextProducersAsync(ScopedResourceAddress address,
        ResourceScopeRef consumer, string? expected, CancellationToken ct)
    {
        var registry = storeProducers ?? throw ContextUnavailable();
        var inventory = await registry.ObserveAsync(address, ct);
        await ContextProducerAuthorization.RequireAsync(registry, inventory.Producers.Select(item => item.Binding).ToArray(),
            expected, consumer, ct);
        return inventory;
    }

    private async Task EnsureFreshContextAsync(ScopedResourceAddress address, ResourceScopeRef consumer, string? expected,
        ToolExecutionContext operation, CancellationToken ct)
    {
        var registry = storeProducers ?? throw ContextUnavailable();
        var refresh = producerRefresh ?? throw ContextUnavailable();
        var inventory = await RequireContextProducersAsync(address, consumer, expected, ct);
        foreach (var source in inventory.Producers)
        {
            var linked = false;
            var refreshNeeded = source.State != StoreProducerFreshness.Fresh && source.Binding.Configuration.Freshness.RefreshOnDemand;
            var effective = refreshNeeded ? await refresh.RefreshAsync(address, source.Binding.Uid, ReportAsync, ct) : source;
            if (!linked && usageEvidence is not null)
            {
                var concurrent = source.Binding.RefreshUid is not null || effective.State == StoreProducerFreshness.Refreshing
                    || refreshNeeded && source.Binding.Publication?.ExecutionUid != effective.Binding.Publication?.ExecutionUid;
                var kind = concurrent
                    ? ExecutionCausalEvidenceKind.SharedPreparation
                    : effective.State == StoreProducerFreshness.Fresh || !refreshNeeded && effective.CanServeStale
                        ? ExecutionCausalEvidenceKind.ReusedPreparation : ExecutionCausalEvidenceKind.UnknownPreparation;
                await usageEvidence.RecordPreparationAsync(operation, kind, null, ct);
            }
            await registry.RequireProducerAsync(effective.Binding.Configuration.Producer, consumer, ct);
            if (effective.Binding.Failure is "acquisition-unavailable" or "store_producer_unavailable"
                || effective.State != StoreProducerFreshness.Fresh && !effective.CanServeStale)
                throw ContextUnavailable();

            async Task ReportAsync(string flowRunId, CancellationToken token)
            {
                if (usageEvidence is not null)
                    await usageEvidence.RecordPreparationAsync(operation, ExecutionCausalEvidenceKind.AttributedPreparation, flowRunId, token);
                linked = true;
            }
        }
    }

    private static RuntimeGovernedOperationException ContextUnavailable() =>
        new("required_context_unavailable", "A required context contribution is unavailable.");

    public async Task<RuntimeGovernedArtifact> StoreArtifactAsync(
        Agentstration.Resources.WorkspaceId workspaceId,
        RuntimeAssignmentId assignmentId,
        string name,
        string contentType,
        byte[] content,
        CancellationToken cancellationToken)
    {
        if (content.Length > 1_048_576)
            throw new RuntimeExecutionMaterialException("artifact_too_large", "An AWP artifact cannot exceed 1 MiB.");
        var artifactId = Guid.NewGuid();
        await using var stream = new MemoryStream(content, writable: false);
        var reference = await artifacts.SaveAsync(workspaceId, new ArtifactContent(name, contentType, stream), cancellationToken);
        var payload = JsonSerializer.SerializeToElement(new ArtifactState(artifactId, name, reference));
        await executionStates.StoreAsync(new RuntimeExecutionState(workspaceId, AssignmentRunId(assignmentId),
            ArtifactRuntimeType, artifactId.ToString("D"), payload, timeProvider.GetUtcNow()), cancellationToken);
        return new RuntimeGovernedArtifact(artifactId, name, reference.ContentType, reference.Length, content);
    }

    public Task<RuntimeGovernedFlowToolResult> DispatchGraphToolAsync(RuntimeRootFlowExecutionMaterial flow,
        RuntimeGraphToolPin pin, ToolInvocationOwner owner, JsonElement arguments, CancellationToken cancellationToken) =>
        ExecuteFlowToolAsync(flow.ScopeRef, flow.WorkspaceId, flow.RunId, pin.StepName, arguments, pin, owner, cancellationToken);

    public Task<RuntimeGovernedFlowToolResult> InvokeFlowToolAsync(
        ResourceScopeRef executionScopeRef, Agentstration.Resources.WorkspaceId workspaceId, string flowRunId,
        string stepDefinitionId, JsonElement arguments, CancellationToken cancellationToken) =>
        ExecuteFlowToolAsync(executionScopeRef, workspaceId, flowRunId, stepDefinitionId, arguments, null, null, cancellationToken);

    private async Task<RuntimeGovernedFlowToolResult> ExecuteFlowToolAsync(
        ResourceScopeRef executionScopeRef,
        Agentstration.Resources.WorkspaceId workspaceId,
        string flowRunId,
        string stepDefinitionId,
        JsonElement arguments,
        RuntimeGraphToolPin? pin,
        ToolInvocationOwner? owner,
        CancellationToken cancellationToken)
    {
        var stored = await flowRunRepository.GetRunExactAsync(executionScopeRef, flowRunId, cancellationToken)
            ?? throw new RuntimeExecutionMaterialException("execution_run_not_found", "The assigned Flow Run was not found.");
        var run = stored.Value;
        var scope = await ValidateFlowScopeAsync(run, workspaceId, cancellationToken);
        using var requestScope = flowScopes?.Enter(scope) ?? EnterScope(scope);
        var step = run.DefinitionSnapshot.Graph?.Steps.SingleOrDefault(value =>
            string.Equals(value.Name, stepDefinitionId, StringComparison.Ordinal))
            ?? throw new RuntimeExecutionMaterialException("execution_coordinate_invalid",
                "The Flow Tool StepDefinition is not present in the assigned Flow snapshot.");
        var attempt = Math.Max(1, run.Steps.Single(value => value.StepName == stepDefinitionId).Attempt);
        FlowToolReference tool;
        ResolvedFlowToolRoute? resolvedRoute = null;
        RuntimeGovernedFlowToolRoute? route = null;
        switch (step)
        {
            case ToolFlowStepDefinition direct:
                tool = direct.Tool;
                if (direct.FunctionBinding is { } function)
                {
                    if (arguments.ValueKind != JsonValueKind.Object || arguments.EnumerateObject().Count() != 1
                        || !arguments.TryGetProperty("input", out var functionInput))
                        throw new RuntimeGovernedOperationException("function_binding_override", "The accepted function binding cannot be supplied or overridden by the Worker.");
                    if (direct.FunctionParameters is { } fixedParameters)
                    {
                        if (functionInput.ValueKind != JsonValueKind.Object || functionInput.EnumerateObject().Any(property => property.Name != "value")
                            || !functionInput.TryGetProperty("value", out var value))
                            throw new RuntimeGovernedOperationException("function_parameter_override", "Saved transformation parameters cannot be supplied by the Worker.");
                        var values = fixedParameters.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
                        values.Add("value", value.Clone());
                        functionInput = JsonSerializer.SerializeToElement(values);
                    }
                    else if (direct.ArgumentsMapping is { } mapping && mapping.TryGetProperty("input", out var expectedInput) && !MatchesFunctionLiterals(expectedInput, functionInput))
                        throw new RuntimeGovernedOperationException("function_parameter_override", "Authored literal function inputs cannot be overridden.");
                    if (direct.FunctionParameters is null && functionInput.ValueKind == JsonValueKind.Object)
                    {
                        var names = Agentstration.Functions.Contracts.FunctionInvocationSchemas.SchemaParameters(function.InputSchema);
                        if (names.Any(name => functionInput.TryGetProperty(name, out _)))
                            throw new RuntimeGovernedOperationException("function_schema_override", "Schema arguments cannot be supplied by the Worker.");
                        if (direct.FunctionSchemaSnapshots is { Count: > 0 } snapshots)
                        {
                            var values = functionInput.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
                            foreach (var (name, snapshot) in snapshots)
                                values.Add(name, JsonSerializer.SerializeToElement(snapshot.Source is { } source
                                    ? new Agentstration.Schemas.Contracts.SchemaBinding { Reference = source }
                                    : new Agentstration.Schemas.Contracts.SchemaBinding { Inline = new() { Format = snapshot.Format, Dialect = snapshot.Dialect, Content = snapshot.Content } }, ProcessJson));
                            functionInput = JsonSerializer.SerializeToElement(values);
                        }
                    }
                    arguments = JsonSerializer.SerializeToElement(new { function, input = functionInput }, ProcessJson);
                }
                break;
            case ToolRouteFlowStepDefinition routed:
                resolvedRoute = await flowToolSetResolver.ResolveAsync(workspaceId,
                    run.DefinitionScopeRef ?? run.ExecutionScopeRef, run.FlowId.Namespace,
                    routed, cancellationToken);
                tool = resolvedRoute.Tool;
                route = new(resolvedRoute.ToolSetName, resolvedRoute.ToolSetNamespace, resolvedRoute.ToolSetVersion,
                    resolvedRoute.Capability, resolvedRoute.Route);
                break;
            default:
                throw new RuntimeExecutionMaterialException("flow_tool_step_invalid",
                    "The assigned StepDefinition is not a Tool or ToolRoute step.");
        }

        FlowToolExecutionResult result;
        try
        {
            result = await flowToolExecutor.ExecuteAsync(new(
                scope,
                run.Id,
                run.FlowId,
                run.DefinitionScopeRef ?? run.ExecutionScopeRef,
                step.Name,
                attempt,
                run.CorrelationId ?? run.Id,
                tool,
                arguments,
                resolvedRoute)
            {
                InvocationOwner = owner,
                Publication = pin is null ? null : (pin.ToolUid, pin.ToolGeneration, pin.ProviderUid, pin.ProviderGeneration),
                SecretInputs = run.SecretInputs,
                TransientPayloads = run.TransientPayloads,
                VerifiedOrigin = run.VerifiedOrigin,
                PersistToolResponses = run.PersistToolResponses,
                PersistToolArguments = run.PersistToolArguments
            }, cancellationToken);
            if (step is ToolFlowStepDefinition { FunctionBinding: not null, FunctionOutputSchema: { } expectedOutput } && result.Output is { } functionOutput)
                Agentstration.Schemas.DataContracts.Validate(Agentstration.Schemas.DataContracts.Declared(expectedOutput, "function-output"), functionOutput, "function-output", run.Id, step.Name);
        }
        catch (Agentstration.Schemas.DataContractException exception)
        {
            throw new RuntimeGovernedOperationException(exception.Code, exception.Message, exception)
            { ContractFailure = exception.Failure with { FlowRunId = exception.Failure.FlowRunId ?? run.Id, StepName = exception.Failure.StepName ?? step.Name } };
        }
        catch (FlowValidationException exception)
        { throw new RuntimeGovernedOperationException(exception.Code, exception.Message, exception) { ContractFailure = exception.ContractFailure }; }
        catch (ToolDefinitionInvocationException exception)
        {
            var detail = owner is not null ? "The dispatched Tool failed."
                : run.TransientPayloads ? "Ephemeral execution failed." : exception.Message;
            logger.LogWarning("Governed Flow Tool invocation failed with {ErrorCode}: {ErrorDetail}. ExecutionScope {ExecutionScopeRef}, LogicalScope {LogicalScopeRef}, FlowRun {FlowRunId}, Step {StepDefinitionId}, Attempt {StepAttempt}",
                exception.Code, detail, run.ExecutionScopeRef.Value, run.Scope.LogicalScopeRef?.Value,
                run.Id, stepDefinitionId, attempt);
            throw new RuntimeGovernedOperationException(exception.Code, detail, exception);
        }
        return new(
            result.Output?.Clone(),
            result.ToolName,
            result.ToolNamespace,
            result.ToolUid,
            result.ToolGeneration,
            result.ProviderName,
            result.ProviderNamespace,
            result.ProviderType,
            result.ExternalToolId,
            route);
    }

    public async Task<RuntimeGovernedFlowArtifact> CaptureFlowArtifactAsync(
        ResourceScopeRef executionScopeRef,
        Agentstration.Resources.WorkspaceId workspaceId,
        string flowRunId,
        string stepDefinitionId,
        string? fileName,
        string mediaType,
        JsonElement content,
        IReadOnlyDictionary<string, string> provenance,
        CancellationToken cancellationToken)
    {
        var (run, step) = await GetFlowStepAsync(executionScopeRef, flowRunId, stepDefinitionId, cancellationToken);
        var declaration = step.ArtifactOutput
            ?? throw new RuntimeExecutionMaterialException("flow_step_artifact_not_declared",
                "The assigned Flow step does not declare an Artifact output.");
        var scope = await ValidateFlowScopeAsync(run, workspaceId, cancellationToken);
        using var requestScope = flowScopes?.Enter(scope) ?? EnterScope(scope);
        var trustedProvenance = new Dictionary<string, string>(provenance, StringComparer.Ordinal)
        {
            ["flowName"] = run.FlowId.Value,
            ["flowNamespace"] = run.FlowId.Namespace.Value,
            ["flowVersion"] = run.FlowVersion,
            ["rootFlowRunId"] = run.RootFlowRunId ?? run.Id
        };
        if (run.ParentFlowRunId is not null) trustedProvenance["parentFlowRunId"] = run.ParentFlowRunId;
        var attempt = Math.Max(1, run.Steps.Single(value => value.StepName == stepDefinitionId).Attempt);
        trustedProvenance["stepAttempt"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var artifact = await flowArtifactCapture.CaptureAsync(new(
            scope,
            run.Id,
            run.RootFlowRunId ?? run.Id,
            run.ParentFlowRunId,
            step.Name,
            attempt,
            run.CorrelationId,
            declaration with { FileName = fileName, MediaType = mediaType },
            content,
            trustedProvenance), cancellationToken);
        return new(artifact.ArtifactId, artifact.FileName, artifact.MediaType, artifact.Kind,
            artifact.StorageFlowRunId, artifact.LocalArtifactId);
    }

    public async Task CleanupFlowArtifactAsync(
        ResourceScopeRef executionScopeRef,
        Agentstration.Resources.WorkspaceId workspaceId,
        string flowRunId,
        string stepDefinitionId,
        RuntimeGovernedFlowArtifact artifact,
        CancellationToken cancellationToken)
    {
        var (run, step) = await GetFlowStepAsync(executionScopeRef, flowRunId, stepDefinitionId, cancellationToken);
        if (step.ArtifactOutput is null)
            throw new RuntimeExecutionMaterialException("flow_step_artifact_not_declared",
                "The assigned Flow step does not declare an Artifact output.");
        var scope = await ValidateFlowScopeAsync(run, workspaceId, cancellationToken);
        using var requestScope = flowScopes?.Enter(scope) ?? EnterScope(scope);
        await flowArtifactCapture.CleanupAsync(scope, run.Id, step.Name,
            new(artifact.ArtifactId, artifact.FileName, artifact.MediaType, artifact.Kind,
                artifact.StorageFlowRunId, artifact.LocalArtifactId), cancellationToken);
    }

    public async Task<RuntimeGovernedArtifact?> GetArtifactAsync(
        Agentstration.Resources.WorkspaceId workspaceId,
        RuntimeAssignmentId assignmentId,
        Guid artifactId,
        CancellationToken cancellationToken)
    {
        var state = await executionStates.GetAsync(workspaceId, AssignmentRunId(assignmentId), ArtifactRuntimeType,
            artifactId.ToString("D"), cancellationToken);
        if (state is null) return null;
        var artifact = state.Payload.Deserialize<ArtifactState>()
            ?? throw new InvalidOperationException("The stored AWP artifact reference is invalid.");
        await using var stream = await artifacts.OpenReadAsync(workspaceId, artifact.Reference, cancellationToken);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        if (buffer.Length > 1_048_576)
            throw new RuntimeExecutionMaterialException("artifact_too_large", "The stored AWP artifact exceeds 1 MiB.");
        return new RuntimeGovernedArtifact(artifact.ArtifactId, artifact.Name, artifact.Reference.ContentType,
            artifact.Reference.Length, buffer.ToArray());
    }

    public async Task<RuntimeGovernedChildFlow> CreateOrGetChildFlowAsync(
        ResourceScopeRef executionScopeRef,
        Agentstration.Resources.WorkspaceId workspaceId,
        string parentRunId,
        string stepDefinitionId,
        JsonElement input,
        string purpose,
        int? iteration,
        CancellationToken cancellationToken) => await AdmitProcessUnitAsync(executionScopeRef, workspaceId, parentRunId,
            stepDefinitionId, Guid.Empty, input, purpose, iteration, null, cancellationToken);

    public async Task<RuntimeFlowCollectionPage> ReadCollectionPageAsync(ResourceScopeRef executionScope,
        Agentstration.Resources.WorkspaceId workspaceId, string ownerRunId, string stepName, int pageIndex, JsonElement arguments, CancellationToken token)
    {
        var (run, definition) = await GetFlowStepAsync(executionScope, ownerRunId, stepName, token);
        if (definition is not ForeachFlowStepDefinition { Source: not null } iteration)
            throw new RuntimeGovernedOperationException("foreach_source_not_declared", "The assigned step does not declare a collection source.");
        var scope = await ValidateFlowScopeAsync(run, workspaceId, token);
        using var executionScopeLease = flowScopes?.Enter(scope);
        using var requestScope = EnterScope(scope, run.VerifiedOrigin);
        try { return await CollectionTraversal().ReadAsync(run, iteration, pageIndex, arguments, token); }
        catch (FlowValidationException exception) { throw new RuntimeGovernedOperationException(exception.Code, exception.Message, exception); }
        catch (DataContractException exception)
        { throw new RuntimeGovernedOperationException(exception.Code, exception.Message, exception) { ContractFailure = exception.Failure }; }
    }

    public async Task CloseProcessAsync(ResourceScopeRef scope, string ownerRunId, string stepName, CancellationToken token)
    {
        var (run, definition) = await GetFlowStepAsync(scope, ownerRunId, stepName, token);
        if (definition is ForeachFlowStepDefinition { Source: not null })
            await CollectionTraversal().VerifyFinalPageAsync(run, stepName, token);
        try { await flowRuns.CloseProcessAdmissionExactAsync(scope, ownerRunId, stepName, token); }
        catch (FlowValidationException exception) { throw new RuntimeGovernedOperationException(exception.Code, exception.Message, exception); }
    }

    public async Task<RuntimeGovernedChildFlow> AdmitProcessUnitAsync(ResourceScopeRef executionScopeRef,
        Agentstration.Resources.WorkspaceId workspaceId, string parentRunId, string stepDefinitionId,
        Guid stepExecutionId, JsonElement input, string purpose, int? iteration, RuntimeProcessUnit? unit,
        CancellationToken cancellationToken)
    {
        try
        {
            var (owner, definition) = await GetFlowStepAsync(executionScopeRef, parentRunId, stepDefinitionId, cancellationToken);
            var scope = await ValidateFlowScopeAsync(owner, workspaceId, cancellationToken);
            using var context = flowScopes?.Enter(scope) ?? EnterScope(scope);
            InvocationDataContracts? contracts = null;
            if (purpose is "artifactProcessing" or "process" && iteration is { } index)
            {
                if (definition is ForeachArtifactsFlowStepDefinition processing)
                    contracts = await artifactProcessing!.ContractsAsync(owner, processing, index, cancellationToken);
                else if (definition is ForeachFlowStepDefinition { Source: not null })
                    await CollectionTraversal().VerifyItemAsync(owner, stepDefinitionId, index, input, cancellationToken);
            }
            var child = await flowRuns.CreateOrGetAssignedChildExactAsync(executionScopeRef, parentRunId,
                stepDefinitionId, input, purpose, iteration, cancellationToken, contracts,
                unit is null ? null : new(unit.Key, unit.Ordinal, unit.Descriptor, unit.TotalUnits), stepExecutionId == Guid.Empty ? null : stepExecutionId);
            return new RuntimeGovernedChildFlow(child.Value.Id, child.Value.Status.ToString(), child.Value.Output?.Clone())
            {
                FlowId = child.Value.FlowId.Value,
                FlowNamespace = child.Value.FlowId.Namespace.Value,
                FlowVersion = child.Value.FlowVersion,
                OutputName = child.Value.OutputName,
                Outcome = child.Value.Status == FlowRunStatus.Succeeded ? "success" : "error",
                ErrorCode = child.Value.Error?.Code,
                ErrorMessage = child.Value.Error?.Message,
                ErrorDetails = child.Value.Error?.Details,
                ErrorOrigin = child.Value.Error?.Origin is { } origin ? JsonSerializer.SerializeToElement(origin, ProcessJson) : null
            };
        }
        catch (FlowValidationException exception)
        {
            throw new RuntimeGovernedOperationException(exception.Code, $"Child Flow input at step '{stepDefinitionId}' of run '{parentRunId}' was rejected: {exception.Message}", exception)
            { ContractFailure = exception.ContractFailure is { } failure ? failure with { FlowRunId = parentRunId, StepName = stepDefinitionId } : null };
        }
        catch (DataContractException exception)
        {
            throw new RuntimeGovernedOperationException(exception.Code, exception.Message, exception) { ContractFailure = exception.Failure };
        }
    }

    private RuntimeFlowCollectionTraversal CollectionTraversal() => collectionTraversal
        ?? throw new RuntimeGovernedOperationException("foreach_source_unavailable", "Collection traversal is unavailable.");

    private static ChatRole ToRole(RuntimeMessageRole role) => role switch
    {
        RuntimeMessageRole.System => ChatRole.System,
        RuntimeMessageRole.Developer => ChatRole.System,
        RuntimeMessageRole.Assistant => ChatRole.Assistant,
        RuntimeMessageRole.Tool => ChatRole.Tool,
        _ => ChatRole.User
    };

    private static ChatMessage[] ToMessages(RuntimeGovernedModelRequest request) =>
    [
        .. request.PreparedContext.Select(value => new ChatMessage(ChatRole.User, value)),
        .. request.Messages.Select(value => new ChatMessage(ToRole(value.Role), value.Contents.Select(ToContent).ToList()))
    ];

    private static ModelOutputSelection SelectOutputFormat(RuntimeGovernedModelRequest request, ChatOptions options,
        ModelChatClientMetadata? model, bool streaming) =>
        ModelOutputFormatSelector.Apply(options, request.Agent.ResolveModelOutput(request.StepName), model, streaming,
            options.Tools is { Count: > 0 }, request.Agent.IsOrchestrationParticipant);

    private ChatOptions ToOptions(RuntimeGovernedModelRequest request)
    {
        var tools = request.Agent.Tools.Select(tool => (AITool)AIFunctionFactory.CreateDeclaration(
            tool.Name, tool.Description, tool.InputSchema)).ToList();
        var names = request.Agent.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        tools.AddRange(request.Tools
            .Where(tool => names.Add(tool.Name))
            .Select(tool => (AITool)AIFunctionFactory.CreateDeclaration(
                tool.Name, tool.Description, tool.Parameters)));
        var instructions = request.StepName is { } step && request.Agent.RoutedStepInstructions?.TryGetValue(step, out var routed) == true
            ? routed : request.Agent.Instructions;
        if (!string.IsNullOrWhiteSpace(request.UpstreamAgentInstructions))
            instructions += "\n\nInstructions for preparing the next Flow Tool's input:\n" + request.UpstreamAgentInstructions;
        var options = new ChatOptions
        {
            Instructions = instructions + "\n\nRuntime reference time (UTC): "
                + (request.ReferenceTimeUtc ?? timeProvider.GetUtcNow()).ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                + ". Use this reference for today and other relative dates. Use an explicitly supplied user or source time zone when available.",
            Tools = tools
        };
        if (request.Options.Parameters.TryGetValue("temperature", out var temperature)
            && temperature.TryGetSingle(out var temperatureValue))
            options.Temperature = temperatureValue;
        if (request.Options.Parameters.TryGetValue("maxOutputTokens", out var tokens)
            && tokens.TryGetInt32(out var tokenValue))
            options.MaxOutputTokens = tokenValue;
        return options;
    }

    private static AIContent ToContent(RuntimeGovernedModelContent content) => content switch
    {
        RuntimeGovernedModelText text => new TextContent(text.Text),
        RuntimeGovernedModelReasoning reasoning => new TextReasoningContent(reasoning.Text) { ProtectedData = reasoning.ProtectedData },
        RuntimeGovernedModelToolCall call => new FunctionCallContent(call.CallId, call.Name,
            call.Arguments.Deserialize<Dictionary<string, object?>>() ?? new Dictionary<string, object?>()),
        RuntimeGovernedModelToolResult result => new FunctionResultContent(result.CallId,
            result.Result.Deserialize<object?>()),
        _ => throw new ArgumentOutOfRangeException(nameof(content))
    };

    private static RuntimeGovernedModelContent? ToContent(AIContent content) => content switch
    {
        TextContent text => new RuntimeGovernedModelText(text.Text),
        TextReasoningContent reasoning => new RuntimeGovernedModelReasoning(reasoning.Text, reasoning.ProtectedData),
        FunctionCallContent call => new RuntimeGovernedModelToolCall(call.CallId, call.Name,
            JsonSerializer.SerializeToElement(call.Arguments)),
        FunctionResultContent result => new RuntimeGovernedModelToolResult(result.CallId,
            JsonSerializer.SerializeToElement(result.Result)),
        _ => null
    };

    private static RuntimeInferenceMetrics? InferenceMetrics(AdditionalPropertiesDictionary? properties, long? cached)
    {
        if (properties?.TryGetValue(AepChatClient.InferenceMetricsProperty, out var value) == true
            && value is AepInferenceMetrics metrics)
            return new(metrics.CachedInputTokens, metrics.EvaluatedInputTokens, metrics.InputEvaluationNanoseconds,
                metrics.GenerationNanoseconds, metrics.ModelLoadNanoseconds, metrics.TotalNanoseconds,
                metrics.FirstUsefulContentNanoseconds);
        return cached is null ? null : new(cached, null, null, null, null, null, null);
    }

    private static int? ToInt32(long? value) => value is null || value < 0 ? null : (int)Math.Min(value.Value, int.MaxValue);
    private static string AssignmentRunId(RuntimeAssignmentId assignmentId) => $"awp-assignment:{assignmentId.Value:N}";

    private async ValueTask<FlowRunScope> ValidateFlowScopeAsync(FlowRun run, Agentstration.Resources.WorkspaceId workspaceId, CancellationToken cancellationToken)
    {
        if (run.WorkspaceId != workspaceId)
            throw new RuntimeExecutionMaterialException("execution_scope_denied", "The Flow Run belongs to a different Workspace.");
        var scope = run.Scope with { Delegation = run.VerifiedOrigin?.Delegation };
        if (flowScopes is not null)
            await flowScopes.ValidateAsync(scope, cancellationToken);
        else if (scope.Delegation is not null)
            throw new RuntimeExecutionMaterialException("execution_scope_denied", "The execution delegation cannot be verified.");
        return scope;
    }

    private async Task<(FlowRun Run, FlowStepDefinition Step)> GetFlowStepAsync(
        ResourceScopeRef executionScopeRef,
        string flowRunId,
        string stepDefinitionId,
        CancellationToken cancellationToken)
    {
        var stored = await flowRunRepository.GetRunExactAsync(executionScopeRef, flowRunId, cancellationToken)
            ?? throw new RuntimeExecutionMaterialException("execution_run_not_found", "The assigned Flow Run was not found.");
        var step = stored.Value.DefinitionSnapshot.Graph?.Steps.SingleOrDefault(value =>
            string.Equals(value.Name, stepDefinitionId, StringComparison.Ordinal))
            ?? throw new RuntimeExecutionMaterialException("execution_coordinate_invalid",
                "The StepDefinition is not present in the assigned Flow snapshot.");
        return (stored.Value, step);
    }
    private IDisposable EnterScope(ResourceScopeRef scopeRef, Guid tenantId, Guid principalId, ExecutionDelegationEvidence? delegation = null) =>
        scopeRef.Kind switch
        {
            ResourceScopeKind.Instance => requestScopes.PushSystem(),
            ResourceScopeKind.Tenant => requestScopes.PushTenant(principalId, scopeRef.TargetId!.Value),
            ResourceScopeKind.Workspace => requestScopes.Push(new RequestContext(principalId, tenantId, scopeRef.TargetId!.Value,
                ExecutionDelegationPolicy.Restriction(delegation))),
            _ => throw new RuntimeExecutionMaterialException("execution_scope_invalid", "The execution scope is invalid.")
        };

    private IDisposable EnterScope(FlowRunScope scope, ExecutionOriginEvidence? origin = null)
    {
        var operational = new RequestContext(scope.PrincipalId, scope.TenantId, scope.WorkspaceId.Value,
            ExecutionDelegationPolicy.Restriction(scope.Delegation))
        { VerifiedOrigin = origin };
        return scope.AccessScopeRef.Kind switch
        {
            ResourceScopeKind.Instance => requestScopes.PushInstance(operational),
            ResourceScopeKind.Tenant when scope.AccessScopeRef.TargetId == scope.TenantId =>
                requestScopes.PushTenantAdministration(operational),
            ResourceScopeKind.Workspace when scope.AccessScopeRef.TargetId == scope.WorkspaceId.Value =>
                requestScopes.Push(operational),
            _ => throw new RuntimeExecutionMaterialException("execution_scope_invalid", "The execution scope is invalid.")
        };
    }

    private sealed record ArtifactState(Guid ArtifactId, string Name, ArtifactReference Reference);
}
