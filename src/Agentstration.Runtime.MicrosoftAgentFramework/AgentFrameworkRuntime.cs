using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Runtime.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Agentstration.Runtime.MicrosoftAgentFramework;

public sealed class AgentFrameworkRuntimeFactory(
    IChatClientResolver chatClients,
    ILoggerFactory loggerFactory,
    GenAiObservabilityOptions observability,
    IEnumerable<IRuntimeAgentPresentationEnricher>? presentationEnrichers = null) : IAgentRuntimeFactory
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
        ModelTokenUsage? tokenUsage = null)
    {
        var presented = await PresentationAsync(definition, context, cancellationToken);
        var tools = presented.Tools
            .Select(tool => MapTool(tool, context.ToolExecution, ToolContext(definition, revisionId, generation, executionScope)))
            .ToList();
        var chatClient = await chatClients.ResolveAsync(definition.ModelProfileNamespace, definition.ModelProfileName, cancellationToken);
        var model = chatClient.GetService(typeof(ModelChatClientMetadata)) as ModelChatClientMetadata;
        var chatOptions = AgentFrameworkChatOptionsMapper.Map(model, null);
        chatOptions.Instructions = presented.Instructions;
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
            loggerFactory.CreateLogger<AgentFrameworkRuntime>());
    }

    internal static AITool MapTool(IAgentTool tool, IToolExecutionPipeline pipeline, ToolExecutionContext template)
    {
        AIFunction function = new AgentstrationToolFunction(tool, pipeline, template);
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
            var tokenUsage = new ModelTokenUsage();
            AIAgent agent = AgentFrameworkRuntimeFactory.Observe(new ChatClientAgent(
                tokenUsage.Track(chatClient),
                instructions: instructions,
                name: AgentId,
                description: description,
                tools: tools.Select(tool => MapTool(tool, toolExecution, ToolContext(definition, RevisionId, null, request.ToolExecution))).ToList()), observabilityEnabled);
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
                Streaming: RuntimeStreamingMode.Disabled);
            ValidateCompatibility(model, effective);
            var chatOptions = AgentFrameworkChatOptionsMapper.Map(model, request.Options);
            var runOptions = new ChatClientAgentRunOptions(chatOptions);
            var response = await agent.RunAsync(request.Input, options: runOptions, cancellationToken: cancellationToken);
            return new AgentExecutionResult(response.Text, request.SessionId, model?.ContributionId, model?.ModelName, effective, tokenUsage.Snapshot());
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
            var mappedTools = tools.Select(tool => MapTool(tool, toolExecution, ToolContext(definition, RevisionId, null, request.ToolExecution))).ToList();
            var tokenUsage = new ModelTokenUsage();
            var agent = AgentFrameworkRuntimeFactory.Observe(new ChatClientAgent(tokenUsage.Track(chatClient), instructions: instructions, name: AgentId, description: description, tools: mappedTools), observabilityEnabled);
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
            var output = new StringBuilder();
            if (effective.Streaming == RuntimeStreamingMode.Disabled)
            {
                var response = await agent.RunAsync(
                    request.Input,
                    options: new ChatClientAgentRunOptions(chatOptions),
                    cancellationToken: cancellationToken);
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
            var streamingUsage = tokenUsage.Snapshot();
            if (streamingUsage is not null) yield return new UsageUpdated(streamingUsage);
            yield return new ExecutionCompleted(new AgentExecutionResult(output.ToString(), request.SessionId, model?.ContributionId, model?.ModelName, effective, streamingUsage));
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
                model.Output ?? new ModelOutputOptions(),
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
        ToolExecutionContext template) : AIFunction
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
