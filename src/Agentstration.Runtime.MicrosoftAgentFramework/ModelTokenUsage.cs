using System.Runtime.CompilerServices;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.AI;

namespace Agentstration.Runtime.MicrosoftAgentFramework;

// Collect at the model boundary so every round of a tool loop contributes once,
// independently of how MAF emits or combines agent response events.
internal sealed class ModelTokenUsage
{
    private readonly object gate = new();
    private int? inputTokens;
    private int? outputTokens;
    private int? totalTokens;

    public IChatClient Track(IChatClient client) => new UsageTrackingChatClient(client, this);

    public AgentExecutionUsage? Snapshot()
    {
        lock (gate)
            return inputTokens is null && outputTokens is null && totalTokens is null
                ? null
                : new(inputTokens, outputTokens, totalTokens);
    }

    private void Add(UsageDetails? usage)
    {
        if (usage is null) return;
        lock (gate)
        {
            inputTokens = AddCount(inputTokens, usage.InputTokenCount);
            outputTokens = AddCount(outputTokens, usage.OutputTokenCount);
            totalTokens = AddCount(totalTokens, usage.TotalTokenCount);
        }
    }

    private static int? AddCount(int? current, long? count) => count is null or < 0
        ? current
        : (int)Math.Min(int.MaxValue, (current ?? 0) + Math.Min(int.MaxValue, count.Value));

    private sealed class UsageTrackingChatClient(IChatClient innerClient, ModelTokenUsage usage)
        : DelegatingChatClient(innerClient)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            usage.Add(response.Usage);
            return response;
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                foreach (var report in update.Contents.OfType<UsageContent>())
                    usage.Add(report.Details);
                yield return update;
            }
        }
    }
}
