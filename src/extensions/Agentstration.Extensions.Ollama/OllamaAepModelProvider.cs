using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OllamaSharp.Models;

namespace Agentstration.Extensions.Ollama;

public sealed record OllamaExtensionOptions(Uri Endpoint);

public sealed class OllamaAepModelProvider(IChatClient chatClient, OllamaApiClient apiClient, OllamaInferenceOptions? inferenceOptions = null) : IAepModelProvider
{
    public AepModelProviderDescriptor Descriptor { get; } = new(
        "ollama",
        "Ollama",
        new AepModelProviderCapabilities(
            Chat: true,
            Streaming: true,
            Tools: true,
            Thinking: true,
            StructuredOutput: true,
            Vision: true,
            ModelDiscovery: true));

    public async Task<AepChatResponse> ChatAsync(AepChatRequest request, CancellationToken cancellationToken)
    {
        Validate(request);
        using var trace = (chatClient as OllamaInferenceApiClient)?.BeginTrace(request, streaming: false);
        using var deadline = CreateDeadline(cancellationToken);
        try
        {
            var options = MapOptions(request);
            var response = await chatClient.GetResponseAsync(MapMessages(request.Messages), options, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            var result = new AepChatResponse(
                response.Messages.Select(MapMessage).ToArray(),
                response.ModelId ?? request.Model,
                MapFinishReason(response.FinishReason),
                trace?.NativeUsage ?? MapUsage(response.Usage));
            trace?.Mapped(response.Messages.SelectMany(message => message.Contents),
                result.Messages.SelectMany(message => message.Contents), result.FinishReason);
            if (RequiresToolContinuation(options) && result.Messages.Any(message =>
                HasToolCalls(message.Contents) && !HasContinuation(message.Contents)))
                throw MissingToolContinuation(trace);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            trace?.Status = "cancelled";
            throw;
        }
        catch (OperationCanceledException exception)
        {
            trace?.Status = "provider_timeout";
            throw TimedOut(exception);
        }
        catch (Exception exception) when (deadline.IsCancellationRequested)
        {
            trace?.Status = cancellationToken.IsCancellationRequested ? "cancelled" : "provider_timeout";
            cancellationToken.ThrowIfCancellationRequested();
            throw TimedOut(exception);
        }
        catch (AepServerException) { throw; }
        catch (HttpRequestException exception)
        {
            trace?.Status = "provider_unavailable";
            throw new AepServerException("provider_unavailable", "Ollama is unreachable.", innerException: exception);
        }
        catch (Exception exception)
        {
            trace?.Status = "request_failed";
            throw new AepServerException("request_failed", "Ollama rejected the chat request.", innerException: exception);
        }
    }

    public async IAsyncEnumerable<AepChatUpdate> ChatStreamingAsync(
        AepChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Validate(request);
        using var trace = (chatClient as OllamaInferenceApiClient)?.BeginTrace(request, streaming: true);
        using var deadline = CreateDeadline(cancellationToken);
        var options = MapOptions(request);
        var requiresContinuation = RequiresToolContinuation(options);
        await using var updates = chatClient.GetStreamingResponseAsync(MapMessages(request.Messages), options, deadline.Token)
            .GetAsyncEnumerator(deadline.Token);
        var hasToolCalls = false;
        var hasContinuation = false;
        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await updates.MoveNextAsync();
                deadline.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                trace?.Status = "cancelled";
                throw;
            }
            catch (OperationCanceledException exception)
            {
                trace?.Status = "provider_timeout";
                throw TimedOut(exception);
            }
            catch (Exception exception) when (deadline.IsCancellationRequested)
            {
                trace?.Status = cancellationToken.IsCancellationRequested ? "cancelled" : "provider_timeout";
                cancellationToken.ThrowIfCancellationRequested();
                throw TimedOut(exception);
            }
            catch (AepServerException) { throw; }
            catch (Exception exception)
            {
                trace?.Status = "request_failed";
                throw new AepServerException("request_failed", "Ollama rejected the streaming request.", innerException: exception);
            }
            if (!hasNext)
            {
                if (requiresContinuation && hasToolCalls && !hasContinuation)
                    throw MissingToolContinuation(trace);
                yield break;
            }
            var update = updates.Current;
            UsageDetails? usage = null;
            foreach (var content in update.Contents.OfType<UsageContent>())
                (usage ??= new UsageDetails()).Add(content.Details);
            var result = new AepChatUpdate(
                MapContents(update.Contents),
                MapRole(update.Role),
                update.ModelId ?? request.Model,
                MapFinishReason(update.FinishReason),
                usage is null ? null : trace?.NativeUsage ?? MapUsage(usage));
            trace?.Mapped(update.Contents, result.Contents, result.FinishReason);
            if (requiresContinuation)
            {
                hasToolCalls |= HasToolCalls(result.Contents);
                hasContinuation |= HasContinuation(result.Contents);
                // The worker dispatches Tools only from a successfully completed model stream.
                if (result.FinishReason is not null && hasToolCalls && !hasContinuation)
                    throw MissingToolContinuation(trace);
            }
            yield return result;
        }
    }

    private static bool RequiresToolContinuation(ChatOptions options) =>
        options.AdditionalProperties?.TryGetValue("think", out var think) == true
        && think is true or "low" or "medium" or "high";

    private static bool HasToolCalls(IReadOnlyList<AepContent> contents) =>
        contents.Any(content => content.Kind == AepContentKind.ToolCall);

    private static bool HasContinuation(IReadOnlyList<AepContent> contents) =>
        contents.Any(content => content.Kind == AepContentKind.Reasoning
            && !string.IsNullOrWhiteSpace(content.Reasoning?.Text));

    private static AepServerException MissingToolContinuation(OllamaToolTrace? trace)
    {
        trace?.Status = AepProtocol.ModelContinuationMissing;
        return new(AepProtocol.ModelContinuationMissing,
            "Ollama requested a Tool without returning its required continuation.");
    }

    public async Task<IReadOnlyList<AepModelDescriptor>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var models = await apiClient.ListLocalModelsAsync(cancellationToken);
        var results = new List<AepModelDescriptor>();
        foreach (var model in models)
        {
            var name = model.Name ?? model.ModelName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;
            IReadOnlyList<string>? observedCapabilities = null;
            try { observedCapabilities = (await apiClient.ShowModelAsync(name, cancellationToken)).Capabilities; }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (HttpRequestException)
            {
                // A partial catalog remains useful when optional per-model inspection is unavailable.
            }
            var hasObservation = observedCapabilities is not null;
            bool Has(string capability) => observedCapabilities?.Contains(capability, StringComparer.OrdinalIgnoreCase) == true;
            if (hasObservation && !Has("completion")) continue;
            var completion = Has("completion");
            var vision = Has("vision");
            var tools = Has("tools");
            var reasoning = Has("thinking");
            results.Add(new AepModelDescriptor(
                name,
                name,
                new AepModelSpecification
                {
                    Input = completion
                        ? vision ? [AepModelContentType.Text, AepModelContentType.Image] : [AepModelContentType.Text]
                        : null,
                    Output = completion ? [AepModelContentType.Text] : null,
                    Features = new AepModelFeatureSpecifications
                    {
                        Streaming = new() { Support = completion ? AepModelFeatureSupport.Native : AepModelFeatureSupport.Unknown },
                        Tools = new()
                        {
                            Support = hasObservation
                                ? tools ? AepModelFeatureSupport.Native : AepModelFeatureSupport.Unsupported
                                : AepModelFeatureSupport.Unknown,
                            Modes = tools
                                ? new Dictionary<AepModelToolMode, AepModelToolModeSpecification>
                                {
                                    [AepModelToolMode.Function] = new()
                                }
                                : new Dictionary<AepModelToolMode, AepModelToolModeSpecification>()
                        },
                        StructuredOutput = new()
                        {
                            Support = completion ? AepModelFeatureSupport.Native : AepModelFeatureSupport.Unknown,
                            Formats = completion
                                ? new Dictionary<AepModelStructuredOutputFormat, AepModelStructuredOutputFormatSpecification>
                                {
                                    [AepModelStructuredOutputFormat.JsonObject] = new()
                                }
                                : new Dictionary<AepModelStructuredOutputFormat, AepModelStructuredOutputFormatSpecification>()
                        },
                        Reasoning = new()
                        {
                            Support = hasObservation
                                ? reasoning ? AepModelFeatureSupport.Native : AepModelFeatureSupport.Unsupported
                                : AepModelFeatureSupport.Unknown
                        }
                    }
                },
                new AepModelIdentity(Model: name)));
        }
        return results;
    }

    public async Task<AepProviderHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await apiClient.IsRunningAsync(cancellationToken)
                ? new AepProviderHealth("available")
                : new AepProviderHealth("unavailable", "Ollama did not respond to its version probe.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) { return new AepProviderHealth("unavailable", exception.Message); }
    }

    private static AepUsage? MapUsage(UsageDetails? usage) => usage is null ? null
        : new AepUsage(usage.InputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount);

    private CancellationTokenSource CreateDeadline(CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter((inferenceOptions ?? new()).Timeout);
        return deadline;
    }

    private AepServerException TimedOut(Exception exception) => new(
        "provider_timeout",
        $"Ollama inference exceeded {(inferenceOptions ?? new()).Timeout}. Configure {OllamaInferenceOptions.SectionName}:Timeout to change this transport budget.",
        504,
        exception);

    private static void Validate(AepChatRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Model)) throw new AepServerException("model_unavailable", "An Ollama model name is required.", 400);
        if (request.Messages.Count == 0) throw new AepServerException("invalid_request", "At least one message is required.", 400);
    }

    private static IEnumerable<ChatMessage> MapMessages(IEnumerable<AepMessage> messages) => messages.Select(message =>
    {
        var contents = new List<AIContent>();
        foreach (var content in message.Contents)
        {
            if (content.Kind == AepContentKind.Text && content.Text is not null) contents.Add(new TextContent(content.Text));
            else if (content is { Kind: AepContentKind.Reasoning, Reasoning: { } reasoning })
                contents.Add(new TextReasoningContent(reasoning.Text) { ProtectedData = reasoning.ProtectedData });
            else if (content.ToolCall is { } call)
            {
                var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Arguments, AepProtocol.JsonOptions) ?? [];
                contents.Add(new FunctionCallContent(call.Id, call.Name, arguments));
            }
            else if (content.ToolResult is { } result) contents.Add(new FunctionResultContent(result.CallId, result.Result));
        }
        return new ChatMessage(MapRole(message.Role), contents) { AuthorName = message.AuthorName };
    });

    private static ChatOptions MapOptions(AepChatRequest request)
    {
        var options = new ChatOptions
        {
            ModelId = request.Model,
            Temperature = request.Options?.Temperature,
            MaxOutputTokens = request.Options?.MaxOutputTokens,
            TopP = request.Options?.TopP,
            TopK = request.Options?.TopK,
            Seed = request.Options?.Seed,
            StopSequences = request.Options?.StopSequences?.ToList()
        };
        if (request.Options?.ResponseFormat is { ValueKind: JsonValueKind.Object } format
            && format.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            && type.GetString() == "json_object")
            options.ResponseFormat = ChatResponseFormat.Json;
        if (request.Tools is { Count: > 0 })
            options.Tools = request.Tools.Select(tool => (AITool)AIFunctionFactory.CreateDeclaration(tool.Name, tool.Description, tool.Parameters)).ToList();
        ApplyReasoning(options, request.Options?.AdditionalOptions);
        ApplyNativeOptions(options, request.Options?.NativeOptions);
        return options;
    }

    private static void ApplyReasoning(ChatOptions options, IReadOnlyDictionary<string, JsonElement>? additional)
    {
        if (additional is null || !additional.TryGetValue("reasoning_enabled", out var enabled)
            || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return;
        options.AdditionalProperties ??= [];
        // Ollama supports boolean thinking and low/medium/high effort on compatible models.
        // Native think is applied afterwards and takes precedence over generic intent (ADR-0017).
        options.AdditionalProperties["think"] = enabled.GetBoolean()
            && additional.TryGetValue("reasoning_effort", out var effort)
            && effort.ValueKind == JsonValueKind.String
            && effort.GetString() is "low" or "medium" or "high"
                ? effort.GetString()
                : (object)enabled.GetBoolean();
    }

    private static void ApplyNativeOptions(ChatOptions options, AepVersionedOptions? nativeOptions)
    {
        if (nativeOptions is null) return;
        var root = nativeOptions.Values;
        if (root.ValueKind != JsonValueKind.Object) return;
        options.AdditionalProperties ??= [];
        foreach (var item in root.EnumerateObject())
        {
            switch (item.Name)
            {
                case "think":
                    options.AdditionalProperties["think"] = item.Value.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.Value.GetBoolean() : item.Value.GetString();
                    break;
                case "keepAlive": options.AdditionalProperties["keep_alive"] = item.Value.GetString(); break;
                case "contextSize": options.AddOllamaOption(OllamaOption.NumCtx, item.Value.GetInt32()); break;
                case "numGpu": options.AddOllamaOption(OllamaOption.NumGpu, item.Value.GetInt32()); break;
                case "numThread": options.AddOllamaOption(OllamaOption.NumThread, item.Value.GetInt32()); break;
                case "numBatch": options.AddOllamaOption(OllamaOption.NumBatch, item.Value.GetInt32()); break;
                case "mirostat": options.AddOllamaOption(OllamaOption.MiroStat, item.Value.GetInt32()); break;
                case "endpointMode" when string.Equals(item.Value.GetString(), "generate", StringComparison.OrdinalIgnoreCase):
                    throw new AepServerException("invalid_request", "Ollama endpointMode 'generate' is incompatible with chat.", 400);
                case "additionalOptions" when item.Value.ValueKind == JsonValueKind.Object:
                    foreach (var additional in item.Value.EnumerateObject()) options.AddOllamaOption(new OllamaOption(additional.Name), additional.Value);
                    break;
            }
        }
    }

    private static AepMessage MapMessage(ChatMessage message) => new(MapRole(message.Role), MapContents(message.Contents), message.AuthorName);

    private static IReadOnlyList<AepContent> MapContents(IEnumerable<AIContent> contents)
    {
        var mapped = new List<AepContent>();
        foreach (var content in contents)
        {
            if (content is TextContent text) mapped.Add(AepContent.FromText(text.Text));
            else if (content is TextReasoningContent reasoning)
                mapped.Add(AepContent.FromReasoning(reasoning.Text, reasoning.ProtectedData));
            else if (content is FunctionCallContent call)
                mapped.Add(new AepContent { Kind = AepContentKind.ToolCall, ToolCall = new(call.CallId, call.Name, JsonSerializer.SerializeToElement(call.Arguments, AepProtocol.JsonOptions)) });
            else if (content is FunctionResultContent result)
                mapped.Add(new AepContent { Kind = AepContentKind.ToolResult, ToolResult = new(result.CallId, JsonSerializer.SerializeToElement(result.Result, AepProtocol.JsonOptions)) });
        }
        return mapped;
    }

    private static ChatRole MapRole(AepRole role) => role == AepRole.System ? ChatRole.System : role == AepRole.Assistant ? ChatRole.Assistant : role == AepRole.Tool ? ChatRole.Tool : ChatRole.User;
    private static AepRole MapRole(ChatRole role) => role == ChatRole.System ? AepRole.System : role == ChatRole.Assistant ? AepRole.Assistant : role == ChatRole.Tool ? AepRole.Tool : AepRole.User;
    private static AepRole? MapRole(ChatRole? role) => role is null ? null : MapRole(role.Value);
    private static AepFinishReason? MapFinishReason(ChatFinishReason? reason) => reason == ChatFinishReason.Stop ? AepFinishReason.Stop : reason == ChatFinishReason.Length ? AepFinishReason.Length : reason == ChatFinishReason.ToolCalls ? AepFinishReason.ToolCalls : reason == ChatFinishReason.ContentFilter ? AepFinishReason.ContentFilter : reason is null ? null : AepFinishReason.Other;
}
