using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using OllamaSharp;
using OllamaSharp.Models;
using OllamaSharp.Models.Chat;

namespace Agentstration.Extensions.Ollama;

internal sealed class OllamaInferenceApiClient(HttpClient client, OllamaToolLog? log) : OllamaApiClient(client)
{
    internal OllamaToolTrace? BeginTrace(AepChatRequest request, bool streaming) =>
        log is null ? null : new OllamaToolTrace(log, request, streaming);

    protected override async Task<HttpResponseMessage> SendToOllamaAsync(
        HttpRequestMessage requestMessage,
        OllamaRequest? ollamaRequest,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        if (ollamaRequest is ChatRequest chat && NormalizeToolResults(chat))
        {
            requestMessage.Content?.Dispose();
            requestMessage.Content = new StringContent(JsonSerializer.Serialize(chat, OutgoingJsonSerializerOptions),
                Encoding.UTF8, "application/json");
        }
        var trace = log?.Current.Value;
        if (trace is not null) await trace.ReadRequestAsync(requestMessage.Content, cancellationToken);
        var response = await base.SendToOllamaAsync(requestMessage, ollamaRequest, completionOption, cancellationToken);
        // OllamaSharp 5.4.30 reads streamed lines without a CancellationToken.
        // Closing the response aborts those reads as well. The provider owns this
        // per-inference linked token source and disposes it when inference ends,
        // releasing the registration even after a successful response.
        cancellationToken.Register(static state => ((HttpResponseMessage)state!).Dispose(), response);
        if (trace is not null)
        {
            var owner = response.Content;
            var source = await owner.ReadAsStreamAsync(cancellationToken);
            response.Content = new StreamContent(new OllamaDiagnosticStream(source, owner, trace));
        }
        return response;
    }

    private static bool NormalizeToolResults(ChatRequest request)
    {
        if (request.Messages is null) return false;
        var messages = request.Messages.ToArray();
        if (!messages.Any(message => message.Role == ChatRole.Tool && message.ToolCallId is not null)) return false;

        var pending = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.Assistant && message.ToolCalls is not null)
            {
                foreach (var call in message.ToolCalls)
                    if (call.Id is not { Length: > 0 } id || call.Function?.Name is not { Length: > 0 } name
                        || !pending.TryAdd(id, name))
                        throw InvalidToolHistory();
            }
            if (message.Role != ChatRole.Tool || message.ToolCallId is not { } callId) continue;
            if (!pending.Remove(callId, out var toolName) || message.Content is null)
                throw InvalidToolHistory();

            // OllamaSharp already maps the IDs. Ollama templates receive the result as tool content.
            using var wrapper = JsonDocument.Parse(message.Content);
            if (!wrapper.RootElement.TryGetProperty("CallId", out var wrappedId) || wrappedId.GetString() != callId
                || !wrapper.RootElement.TryGetProperty("Result", out var result))
                throw InvalidToolHistory();
            message.ToolName = toolName;
            message.Content = result.ValueKind == JsonValueKind.String ? result.GetString() : result.GetRawText();
        }
        request.Messages = messages;
        return true;
    }

    private static AepServerException InvalidToolHistory() => new(
        "tool_correlation_invalid", "An Ollama Tool result must match one outstanding Tool call.", 400);
}
