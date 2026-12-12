using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Agentstration.DeferredToolCalling.Poc;

internal sealed class TraceChatClient(IChatClient innerClient, TextWriter output) : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var input = messages.ToArray();
        Trace("model.in", input.SelectMany(message => message.Contents));
        var response = await base.GetResponseAsync(input, options, cancellationToken);
        Trace("model.out", response.Messages.SelectMany(message => message.Contents));
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var input = messages.ToArray();
        Trace("model.in", input.SelectMany(message => message.Contents));
        List<FunctionCallContent> calls = [];
        await foreach (var update in base.GetStreamingResponseAsync(input, options, cancellationToken))
        {
            calls.AddRange(update.Contents.OfType<FunctionCallContent>());
            yield return update;
        }

        Trace("model.out", calls);
    }

    private void Trace(string direction, IEnumerable<AIContent> contents)
    {
        var coordinates = contents.Where(content => content is FunctionCallContent or FunctionResultContent)
            .Select(content => content is FunctionCallContent call
                ? $"call {call.Name}/{call.CallId}"
                : $"result {((FunctionResultContent)content).CallId}")
            .ToArray();
        output.WriteLine($"{direction} {string.Join(", ", coordinates)}");
    }
}
