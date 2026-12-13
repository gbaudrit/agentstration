using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Agentstration.DeferredToolCalling.Poc;

internal sealed class DemoModel : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transcript = messages.ToArray();
        var results = transcript.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
            .ToDictionary(result => result.CallId, StringComparer.Ordinal);
        var deferredCall = CreateDeferredCall("deferred-1", DeferredAgent.Job);
        var immediateCall = new FunctionCallContent("immediate-1", DeferredAgent.ImmediateName);
        var prompt = transcript.First(message => message.Role == ChatRole.User).Text;
        AIContent[] reply = prompt == DeferredAgent.DeferredPairPrompt
            ? results.TryGetValue("deferred-2", out var secondResult)
                ? [new TextContent($"{ReadOutcome(results["deferred-1"])} {ReadOutcome(secondResult)}")]
                : [deferredCall, CreateDeferredCall("deferred-2", DeferredAgent.SecondJob)]
            : ReplyToNominalRun(results, prompt, immediateCall, deferredCall);

        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)) { ResponseId = Guid.NewGuid().ToString() });
    }

    private static AIContent[] ReplyToNominalRun(Dictionary<string, FunctionResultContent> results, string prompt,
        FunctionCallContent immediateCall, FunctionCallContent deferredCall)
    {
        if (results.TryGetValue("deferred-1", out var deferred))
        {
            var context = (JsonElement)results["immediate-1"].Result!;
            return [new TextContent($"{context.GetString()} {ReadOutcome(deferred)}")];
        }

        return results.ContainsKey("immediate-1") ? [deferredCall]
            : prompt == DeferredAgent.MixedPrompt ? [immediateCall, deferredCall]
            : [immediateCall];
    }

    private static string? ReadOutcome(FunctionResultContent result)
    {
        var outcome = (JsonElement)result.Result!;
        var status = outcome.GetProperty("status").GetString();
        var value = outcome.GetProperty("value").GetString();
        return status == "succeeded" ? value : $"{status}: {value}";
    }

    private static FunctionCallContent CreateDeferredCall(string id, string job) => new(id, DeferredAgent.DeferredName,
        new Dictionary<string, object?> { ["job"] = job });

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
