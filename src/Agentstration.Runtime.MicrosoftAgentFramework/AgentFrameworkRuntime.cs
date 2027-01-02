using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Agentstration.Runtime.MicrosoftAgentFramework;

public sealed class AgentFrameworkRuntimeFactory(
    IChatClientResolver chatClients,
    ILoggerFactory loggerFactory,
    GenAiObservabilityOptions observability,
    IEnumerable<IRuntimeAgentPresentationEnricher>? presentationEnrichers = null,
    bool governedOutput = false) : IAgentRuntimeFactory
{
    public const string TelemetrySourceName = "Agentstration.MAF";

    public string Handler => "prompt-agent";

    internal async Task<AIAgent> CreateAgentAsync(
        ExecutableAgentDefinition definition,
        string revisionId,
        long generation,
        AgentRuntimeContext context,
        ToolExecutionScope? executionScope,
        CancellationToken cancellationToken,
        ModelTokenUsage? tokenUsage = null,
        ResolvedDataContract? outputContract = null)
    {
        var presented = await PresentationAsync(definition, context, cancellationToken);
        var tools = presented.Tools
            .Select(tool => MapTool(tool, context.ToolExecution, ToolContext(definition, revisionId, generation, executionScope)))
            .ToList();
        var chatClient = await chatClients.ResolveAsync(definition.ModelProfileNamespace, definition.ModelProfileName, cancellationToken);
        var model = chatClient.GetService(typeof(ModelChatClientMetadata)) as ModelChatClientMetadata;
        var chatOptions = AgentFrameworkChatOptionsMapper.Map(model, null);
        var contract = governedOutput ? null : outputContract;
        chatOptions.Instructions = presented.Instructions + (contract is null ? "" : DataContracts.Instruction(contract));
        chatOptions.Tools = tools;
        AIAgent agent = new ChatClientAgent(
            tokenUsage?.Track(chatClient) ?? chatClient,
            new ChatClientAgentOptions
            {
                Id = definition.AgentId.ToString("N"),
                Name = definition.AgentKey,
                Description = definition.Description,
                ChatOptions = chatOptions
            });
        return Observe(agent, observability.Enabled);
    }

    public async Task<IAgentRuntime> CreateAsync(ExecutableAgentDefinition definition, string revisionId, AgentRuntimeContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var presented = await PresentationAsync(definition, context, cancellationToken);
        var tools = presented.Tools.ToList();
        return new AgentFrameworkRuntime(
            definition,
            definition.AgentKey,
            revisionId,
            definition.ModelProfileName,
            presented.Instructions,
            definition.Description,
            tools,
            context.ToolExecution,
            chatClients,
            observability.Enabled,
            governedOutput,
            loggerFactory.CreateLogger<AgentFrameworkRuntime>());
    }

    internal static ResolvedDataContract? ResolveOutputContract(ExecutableAgentDefinition definition, InvocationDataContracts? invocation = null)
    {
        var origin = $"agent:{definition.AgentKey}@{definition.AgentVersion}/output";
        return DataContracts.Declared(definition.OutputSchema, origin,
                definition.OutputContract is { Mode: DataContractMode.Fixed } declaration ? declaration.MediaType : null)
            ?? DataContracts.Resolve(definition.OutputContract, DataContracts.Declared(definition.InputSchema, origin + "/input") ?? invocation?.Input,
                invocation?.ExpectedOutput, origin);
    }

    internal static AITool MapTool(IAgentTool tool, IToolExecutionPipeline pipeline, ToolExecutionContext template,
        bool useConstrainedCallId = false)
    {
        AIFunction function = new AgentstrationToolFunction(tool, pipeline, template, useConstrainedCallId);
        return tool.RequiresApproval ? new ApprovalRequiredAIFunction(function) : function;
    }

    private async Task<RuntimeAgentPresentation> PresentationAsync(ExecutableAgentDefinition definition, AgentRuntimeContext context, CancellationToken ct)
    {
        var resolved = definition.ToolReferences.Count > 0 ? await context.Tools.ResolveAsync(definition.ToolReferences, ct)
            : await context.Tools.ResolveAsync(definition.EffectiveToolNames, ct);
        return await RuntimeAgentPresentation.CreateAsync(definition.EffectiveInstructions, resolved, presentationEnrichers, ct);
    }

    private static ToolExecutionContext ToolContext(
        ExecutableAgentDefinition definition,
        string? revisionId,
        long? generation,
        ToolExecutionScope? scope) => new()
        {
            OwnerKind = scope?.OwnerKind ?? ToolExecutionOwnerKind.Unspecified,
            ToolCallId = "pending",
            InvocationId = "pending",
            ToolId = "pending",
            ToolName = "pending",
            TenantId = scope?.TenantId,
            WorkspaceId = scope?.WorkspaceId,
            PrincipalId = scope?.PrincipalId,
            RunId = scope?.ExecutionId,
            FlowStepId = scope?.FlowStepId,
            ExposedTools = definition.ToolReferences.Select(t => new Agentstration.Resources.ResourceReference(t.Id[(t.Id.LastIndexOf('/') + 1)..], t.ScopeRef, t.Namespace)).ToArray(),
            AgentId = definition.AgentKey,
            AgentVersion = definition.AgentVersion,
            AgentGeneration = generation ?? scope?.AgentGeneration,
            AgentRevisionId = revisionId,
            CorrelationId = scope?.CorrelationId,
            PersistArguments = scope?.PersistArguments
        };

    private static AIAgent Observe(AIAgent agent, bool enabled) => enabled
        ? agent.AsBuilder()
            .UseOpenTelemetry(TelemetrySourceName, telemetry => telemetry.EnableSensitiveData = false)
            .Build()
        : agent;

    private sealed class AgentFrameworkRuntime(
        ExecutableAgentDefinition definition,
        string agentId,
        string revisionId,
        string modelProfileId,
        string instructions,
        string? description,
        IList<IAgentTool> tools,
        IToolExecutionPipeline toolExecution,
        IChatClientResolver chatClients,
        bool observabilityEnabled,
        bool governedOutput,
        ILogger<AgentFrameworkRuntime> logger) : IAgentRuntime
    {
        public string AgentId { get; } = agentId;
        public string RevisionId { get; } = revisionId;
        public string RuntimeType => "microsoft-agent-framework";
        public AgentRuntimeCapabilities Capabilities { get; } = new()
        {
            Streaming = new(CapabilitySupport.Native),
            Sessions = new(CapabilitySupport.Partial),
            Tools = new(CapabilitySupport.Native),
            StructuredOutput = new(CapabilitySupport.Native),
            Reasoning = new ReasoningCapability
            {
                Support = CapabilitySupport.Partial,
                SupportedEfforts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "low", "medium", "high" }
            }
        };

        public async Task<AgentExecutionResult> ExecuteAsync(AgentExecutionRequest request, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.Input);
            var chatClient = await chatClients.ResolveAsync(definition.ModelProfileNamespace, modelProfileId, cancellationToken);
            var model = chatClient.GetService(typeof(ModelChatClientMetadata)) as ModelChatClientMetadata;
            var outputContract = governedOutput ? null : ResolveOutputContract(definition);
            var effectiveInstructions = instructions + (outputContract is null ? "" : DataContracts.Instruction(outputContract));
            var tokenUsage = new ModelTokenUsage();
            var deferred = request.DeferredTool;
            var requiredTools = request.ReviewRequiredTools;
            var history = deferred is null && request.ConstraintSession is null && requiredTools is null
                ? null : new InMemoryChatHistoryProvider();
            var mappedTools = tools.Select(tool => deferred is not null && (tool.RequiresApproval || deferred.ToolIds.Contains(tool.Id, StringComparer.Ordinal))
                    ? AIFunctionFactory.CreateDeclaration(tool.Name, tool.Description ?? string.Empty, tool.InputSchema, tool.OutputSchema)
                    : MapTool(tool, toolExecution, ToolContext(definition, RevisionId, null, request.ToolExecution),
                        useConstrainedCallId: request.ConstraintSession is not null))
                .ToList();
            AIAgent agent = AgentFrameworkRuntimeFactory.Observe(new ChatClientAgent(tokenUsage.Track(chatClient),
                new ChatClientAgentOptions
                {
                    Name = AgentId,
                    Description = description,
                    ChatHistoryProvider = history,
                    ChatOptions = new ChatOptions { Instructions = effectiveInstructions, Tools = mappedTools }
                }), observabilityEnabled);
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Executing agent {AgentName} revision {RevisionId} with model profile {ModelProfile} for run {RunId}",
                    AgentId,
                    RevisionId,
                    modelProfileId,
                    request.SessionId);
                if (model is not null)
                {
                    logger.LogInformation(
                        "Run {RunId} uses deployment {Deployment}, provider {ProviderType}/{ProviderName}, and model {ModelName}",
                        request.SessionId,
                        model.Deployment,
                        model.ContributionId,
                        model.ProviderName,
                        model.ModelName);
                }
            }
            var generation = model?.Generation;
            var effective = new ModelExecutionOptions(
                request.Options?.Temperature ?? (generation?.Temperature is double temperature ? checked((float)temperature) : null),
                request.Options?.MaxOutputTokens ?? generation?.MaxOutputTokens,
                Streaming: deferred is not null && request.Execution?.Streaming == RuntimeStreamingMode.Enabled
                    ? RuntimeStreamingMode.Enabled : RuntimeStreamingMode.Disabled);
            ValidateCompatibility(model, effective);
            var chatOptions = AgentFrameworkChatOptionsMapper.Map(model, request.Options);
            if (!governedOutput)
                ModelOutputFormatSelector.Apply(chatOptions, outputContract, model, effective.Streaming == RuntimeStreamingMode.Enabled, mappedTools.Count > 0);
            var runOptions = new ChatClientAgentRunOptions(chatOptions);
            var constraint = request.ConstraintSession;
            if (deferred is not null && constraint?.State is not ({ Accepted: true } or { ErrorCode: not null } or { Correction: not null }))
            {
                var (deferredResponse, suspension, session) = await RunDeferredTurnAsync(agent, history!, deferred,
                    request.Input, runOptions, effective.Streaming, requiredTools, cancellationToken);
                if (suspension is not null || constraint is null)
                {
                    if (suspension is null) ValidateOutput(outputContract, deferredResponse.Text, request.SessionId);
                    return new AgentExecutionResult(deferredResponse.Text, request.SessionId, model?.ContributionId, model?.ModelName,
                        effective, tokenUsage.Snapshot())
                    { Suspension = suspension };
                }

                var checkpoint = await agent.SerializeSessionAsync(session, cancellationToken: cancellationToken);
                var verdict = await constraint.Review(deferredResponse.Text, checkpoint, cancellationToken);
                constraint = constraint with { State = verdict };
            }

            var text = constraint is { } constraintSession
                ? await RunConstrainedTurnAsync(agent, constraintSession, request.Input, runOptions, requiredTools, cancellationToken)
                : requiredTools is null
                    ? (await agent.RunAsync(request.Input, options: runOptions, cancellationToken: cancellationToken)).Text
                    : (await RunWithRequiredToolsAsync(agent, await agent.CreateSessionAsync(cancellationToken),
                        [new(ChatRole.User, request.Input)], runOptions, effective.Streaming,
                        requiredTools, hasPendingTools: null, cancellationToken)).Text;
            ValidateOutput(outputContract, text, request.SessionId);
            return new AgentExecutionResult(text, request.SessionId, model?.ContributionId, model?.ModelName, effective, tokenUsage.Snapshot());
        }

        private static async Task<string> RunConstrainedTurnAsync(AIAgent agent, AgentConstraintSession review,
            string input, ChatClientAgentRunOptions options, Func<CancellationToken, Task<string?>>? requiredTools, CancellationToken ct)
        {
            var verdict = review.State;
            if (verdict.Accepted) return verdict.Candidate!;
            if (verdict.ErrorCode is not null) throw ConstraintFailure(verdict);

            var session = verdict.Session is { } saved
                ? await agent.DeserializeSessionAsync(saved, cancellationToken: ct)
                : await agent.CreateSessionAsync(ct);
            var prompt = verdict.Correction ?? input;
            while (true)
            {
                var candidate = await RunWithRequiredToolsAsync(agent, session, [new(ChatRole.User, prompt)], options,
                    RuntimeStreamingMode.Disabled, requiredTools, hasPendingTools: null, ct);
                var checkpoint = await agent.SerializeSessionAsync(session, cancellationToken: ct);
                verdict = await review.Review(candidate.Text, checkpoint, ct);
                if (verdict.Accepted) return verdict.Candidate!;
                if (verdict.ErrorCode is not null) throw ConstraintFailure(verdict);
                prompt = verdict.Correction ?? throw Unsatisfied("agent_constraint_correction_unavailable");
            }
        }

        private static async Task<AgentResponse> RunWithRequiredToolsAsync(AIAgent agent, AgentSession session,
            IReadOnlyList<ChatMessage> messages, ChatClientAgentRunOptions options, RuntimeStreamingMode streaming,
            Func<CancellationToken, Task<string?>>? review, Func<bool>? hasPendingTools, CancellationToken ct)
        {
            while (true)
            {
                var response = streaming == RuntimeStreamingMode.Enabled
                    ? await agent.RunStreamingAsync(messages, session, options, ct).ToAgentResponseAsync(cancellationToken: ct)
                    : await agent.RunAsync(messages, session, options, ct);
                if (review is null || hasPendingTools?.Invoke() == true || await review(ct) is not { } correction)
                    return response;
                messages = [new(ChatRole.User, correction)];
            }
        }

        private static Exception ConstraintFailure(FlowAgentConstraintReview verdict) => verdict.ContractFailure is { } failure
            ? new DataContractException(verdict.ErrorCode!, failure) : Unsatisfied(verdict.ErrorCode!);

        private static RuntimeGovernedOperationException Unsatisfied(string code) =>
            new(code, "The Agent step did not satisfy its Tool call constraint.") { IsPublicDiagnostic = true };

        private async Task<(AgentResponse Response, AgentDeferredToolSuspension? Suspension, AgentSession Session)> RunDeferredTurnAsync(
            AIAgent agent, InMemoryChatHistoryProvider history, AgentDeferredToolSession deferred,
            string input, ChatClientAgentRunOptions options, RuntimeStreamingMode streaming,
            Func<CancellationToken, Task<string?>>? requiredTools, CancellationToken cancellationToken)
        {
            AgentSession session;
            IReadOnlyList<ChatMessage> messages;
            if (deferred.Session is { } saved)
            {
                session = await agent.DeserializeSessionAsync(saved, cancellationToken: cancellationToken);
                var savedCalls = UnansweredCalls(history.GetMessages(session));
                if (savedCalls.Count == 0 || deferred.Results is not { } results
                    || !savedCalls.Select(call => call.CallId).SequenceEqual(results.Select(result => result.CallId), StringComparer.Ordinal))
                    throw new InvalidOperationException("The deferred checkpoint does not match the saved Tool-call batch.");
                messages = results.Select(result => new ChatMessage(ChatRole.Tool,
                    [new FunctionResultContent(result.CallId, result.Result)])).ToArray();
            }
            else
            {
                session = await agent.CreateSessionAsync(cancellationToken);
                messages = [new ChatMessage(ChatRole.User, input)];
            }

            var response = await RunWithRequiredToolsAsync(agent, session, messages, options, streaming, requiredTools,
                () => UnansweredCalls(history.GetMessages(session)).Count > 0, cancellationToken);
            var calls = UnansweredCalls(history.GetMessages(session));
            if (calls.Count == 0) return (response, null, session);
            if (calls.Count > RuntimeDeferredToolProtocol.MaximumCalls)
                throw new InvalidOperationException("The deferred Tool batch exceeds the supported number of calls.");

            var batch = new List<AgentDeferredToolInvocation>(calls.Count);
            foreach (var call in calls)
            {
                var tool = tools.SingleOrDefault(tool => tool.Name == call.Name);
                if (tool is null || call.Exception is not null)
                    throw new InvalidOperationException("The model returned an unsupported Tool invocation in a deferred batch.");
                batch.Add(new(tool.Id, call.CallId, JsonSerializer.SerializeToElement(call.Arguments)));
            }
            if (!batch.Any(call => deferred.ToolIds.Contains(call.ToolId, StringComparer.Ordinal)
                || tools.Any(tool => tool.RequiresApproval && tool.Id == call.ToolId)))
                throw new InvalidOperationException("The pending batch contains no deferred Tool call.");

            var checkpoint = await agent.SerializeSessionAsync(session, cancellationToken: cancellationToken);
            return (response, new AgentDeferredToolSuspension(batch, checkpoint), session);
        }

        private static List<FunctionCallContent> UnansweredCalls(IEnumerable<ChatMessage> messages)
        {
            var pending = new List<FunctionCallContent>();
            foreach (var content in messages.SelectMany(message => message.Contents))
            {
                if (content is FunctionResultContent result)
                    pending.RemoveAll(call => call.CallId == result.CallId);
                else if (content is FunctionCallContent call)
                {
                    if (pending.Any(existing => existing.CallId == call.CallId))
                        throw new InvalidOperationException("The pending Tool batch contains duplicate call IDs.");
                    pending.Add(call);
                }
            }
            return pending;
        }

        public async IAsyncEnumerable<AgentExecutionEvent> ExecuteEventsAsync(
            AgentExecutionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.Input);
            var executionId = request.SessionId ?? Guid.NewGuid().ToString("N");
            yield return new ExecutionStarted(executionId);
            var chatClient = await chatClients.ResolveAsync(definition.ModelProfileNamespace, modelProfileId, cancellationToken);
            var model = chatClient.GetService(typeof(ModelChatClientMetadata)) as ModelChatClientMetadata;
            var outputContract = governedOutput ? null : ResolveOutputContract(definition);
            var effectiveInstructions = instructions + (outputContract is null ? "" : DataContracts.Instruction(outputContract));
            var mappedTools = tools.Select(tool => MapTool(tool, toolExecution, ToolContext(definition, RevisionId, null, request.ToolExecution))).ToList();
            var tokenUsage = new ModelTokenUsage();
            var agent = AgentFrameworkRuntimeFactory.Observe(new ChatClientAgent(tokenUsage.Track(chatClient), instructions: effectiveInstructions, name: AgentId, description: description, tools: mappedTools), observabilityEnabled);
            var chatOptions = AgentFrameworkChatOptionsMapper.Map(model, request.Options);
            var streaming = ResolveStreamingMode(
                request.Execution?.Streaming ?? request.Options?.Streaming ?? RuntimeStreamingMode.Automatic,
                model);
            var effective = new ModelExecutionOptions(
                chatOptions.Temperature,
                chatOptions.MaxOutputTokens,
                chatOptions.TopP,
                chatOptions.TopK,
                checked((int?)chatOptions.Seed),
                chatOptions.StopSequences?.ToArray(),
                streaming);
            ValidateCompatibility(model, effective);
            if (!governedOutput)
                ModelOutputFormatSelector.Apply(chatOptions, outputContract, model, effective.Streaming != RuntimeStreamingMode.Disabled, mappedTools.Count > 0);
            var output = new StringBuilder();
            if (effective.Streaming == RuntimeStreamingMode.Disabled)
            {
                var response = await agent.RunAsync(
                    request.Input,
                    options: new ChatClientAgentRunOptions(chatOptions),
                    cancellationToken: cancellationToken);
                ValidateOutput(outputContract, response.Text, executionId);
                if (!string.IsNullOrEmpty(response.Text)) yield return new ContentDelta(response.Text);
                var usage = tokenUsage.Snapshot();
                if (usage is not null) yield return new UsageUpdated(usage);
                yield return new ExecutionCompleted(new AgentExecutionResult(response.Text, request.SessionId, model?.ContributionId, model?.ModelName, effective, usage));
                yield break;
            }
            await using var updates = agent.RunStreamingAsync(
                request.Input,
                options: new ChatClientAgentRunOptions(chatOptions),
                cancellationToken: cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                Exception? failure = null;
                var hasUpdate = false;
                try
                {
                    hasUpdate = await updates.MoveNextAsync();
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    failure = exception;
                }
                if (failure is not null)
                {
                    yield return new ExecutionFailed(new AgentExecutionError("maf_execution_failed", failure.Message));
                    yield break;
                }
                if (!hasUpdate) break;
                var update = updates.Current;
                if (string.IsNullOrEmpty(update.Text)) continue;
                output.Append(update.Text);
                yield return new ContentDelta(update.Text);
            }
            var finalText = output.ToString();
            ValidateOutput(outputContract, finalText, executionId);
            var streamingUsage = tokenUsage.Snapshot();
            if (streamingUsage is not null) yield return new UsageUpdated(streamingUsage);
            yield return new ExecutionCompleted(new AgentExecutionResult(finalText, request.SessionId, model?.ContributionId, model?.ModelName, effective, streamingUsage));
        }

        private static void ValidateOutput(ResolvedDataContract? contract, string text, string? runId)
        {
            if (contract is not null) _ = DataContracts.ReadText(contract, text, "agent-output", runId, "agent");
        }

        private void ValidateCompatibility(ModelChatClientMetadata? model, ModelExecutionOptions execution)
        {
            if (model?.ProviderCapabilities is null || model.ModelCapabilities is null || model.AdapterCapabilities is null) return;
            var capabilities = EffectiveCapabilityResolver.Intersect(
                model.ProviderCapabilities,
                model.ModelCapabilities,
                Capabilities,
                model.AdapterCapabilities);
            ExecutionCompatibilityValidator.Validate(
                model.Reasoning ?? new ModelReasoningOptions(),
                execution,
                capabilities,
                model.ContributionId,
                model.ModelName,
                RuntimeType,
                tools.Count > 0);
        }

        private RuntimeStreamingMode ResolveStreamingMode(RuntimeStreamingMode requested, ModelChatClientMetadata? model)
        {
            if (requested != RuntimeStreamingMode.Automatic
                || model?.ProviderCapabilities is null || model.ModelCapabilities is null || model.AdapterCapabilities is null)
                return requested;
            var capabilities = EffectiveCapabilityResolver.Intersect(
                model.ProviderCapabilities,
                model.ModelCapabilities,
                Capabilities,
                model.AdapterCapabilities);
            return capabilities.Streaming.Support == CapabilitySupport.Unsupported
                ? RuntimeStreamingMode.Disabled : RuntimeStreamingMode.Enabled;
        }

    }

    private sealed class AgentstrationToolFunction(
        IAgentTool tool,
        IToolExecutionPipeline pipeline,
        ToolExecutionContext template,
        bool useConstrainedCallId) : AIFunction
    {
        public override string Name => tool.Name;
        public override string Description => tool.Description ?? string.Empty;
        public override JsonElement JsonSchema => tool.InputSchema;
        public override JsonElement? ReturnJsonSchema => tool.OutputSchema;

        protected override async ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            var serializedArguments = JsonSerializer.SerializeToElement(
                arguments.ToDictionary(value => value.Key, value => value.Value, StringComparer.Ordinal));
            var nativeCallId = arguments.Context?.Values
                .OfType<FunctionInvocationContext>()
                .Select(value => value.CallContent.CallId)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (nativeCallId is null && useConstrainedCallId)
                nativeCallId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId;
            var callId = nativeCallId ?? StableCallId(template, tool, serializedArguments);
            try
            {
                return await pipeline.ExecuteAsync(template with
                {
                    ToolCallId = callId,
                    InvocationId = Guid.NewGuid().ToString("N"),
                    ToolId = tool.Id,
                    ToolNamespace = tool.Namespace,
                    ToolName = tool.Name,
                    ToolProviderId = tool.ProviderId,
                    ToolProviderNamespace = tool.ProviderNamespace,
                    ExternalToolId = tool.ExternalId,
                    Arguments = serializedArguments
                }, cancellationToken);
            }
            catch (Exception exception) when (exception is IPublicToolDiagnostic { IsPublicDiagnostic: true }
                && !template.TransientPayloads && !template.HasSensitiveArguments)
            {
                var diagnostic = (IPublicToolDiagnostic)exception;
                return new { state = "failed", error = new { code = diagnostic.Code, message = diagnostic.Message } };
            }
        }

        private static string StableCallId(
            ToolExecutionContext context,
            IAgentTool descriptor,
            JsonElement arguments)
        {
            var source = string.Join('\n', context.RunId, context.AgentRevisionId, descriptor.Id, arguments.GetRawText());
            return $"tool-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant()}";
        }
    }
}

public sealed class AgentFrameworkAgentRouter(IChatClientResolver chatClients, GenAiObservabilityOptions observability) : IAgentRouter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string RouterModelProfileName = "reasoning-default";

    public async Task<AgentRouteResult> SelectAsync(AgentRouteRequest request, IReadOnlyCollection<RoutableAgent> candidates, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Input);
        if (candidates.Count == 0) throw new ArgumentException("At least one routing candidate is required.", nameof(candidates));
        var client = await chatClients.ResolveAsync(RouterModelProfileName, cancellationToken);
        AIAgent router = new ChatClientAgent(
            client,
            instructions: "AGENTSTRATION_ROUTER: Select exactly one candidate for the request. Return only JSON with agentId, confidence, and reason. Never execute the selected agent.",
            name: "agentstration-router",
            description: "Selects one deployed specialized agent.");
        if (observability.Enabled)
        {
            router = router.AsBuilder()
                .UseOpenTelemetry(AgentFrameworkRuntimeFactory.TelemetrySourceName, telemetry => telemetry.EnableSensitiveData = false)
                .Build();
        }
        var payload = JsonSerializer.Serialize(new { request = request.Input, candidates }, JsonOptions);
        var response = await router.RunAsync(payload, cancellationToken: cancellationToken);
        var result = JsonSerializer.Deserialize<AgentRouteResult>(response.Text.Trim().Trim('`'), JsonOptions)
            ?? throw new InvalidOperationException("The routing agent returned an invalid result.");
        if (!candidates.Any(candidate => string.Equals(candidate.AgentId, result.AgentId, StringComparison.Ordinal)))
            throw new InvalidOperationException("The routing agent selected an unknown candidate.");
        return result;
    }
}
