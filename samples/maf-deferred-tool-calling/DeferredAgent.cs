using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agentstration.DeferredToolCalling.Poc;

internal sealed class DeferredAgent
{
    public const string ImmediateName = "get_context";
    public const string DeferredName = "execute_long_running_task";
    public const string Context = "CTX-42";
    public const string Job = "job-42";
    public const string Completed = "COMPLETED-job-42";
    public const string SecondJob = "job-43";
    public const string SecondCompleted = "COMPLETED-job-43";
    public const string Prompt = """
        Call get_context first. After receiving its result, call execute_long_running_task with job set to "job-42".
        Once that tool has returned, reply with the exact two values returned by the tools, separated by a space.
        """;
    public const string MixedPrompt = """
        Make two independent tool calls in parallel in your first response: get_context with no arguments, and
        execute_long_running_task with job set to "job-42". Emit both tool calls together in that one response.
        After receiving both tool results, reply with the two exact values separated by a space.
        """;
    public const string DeferredPairPrompt = """
        Make two independent tool calls in parallel in your first response. Both calls use execute_long_running_task.
        Set job to "job-42" for the first call and "job-43" for the second call. Emit both calls together in that one response.
        After receiving both tool results, reply with their two exact values separated by a space.
        """;

    private static readonly JsonElement DeferredSchema = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"job":{"type":"string","description":"The job identifier"}},"required":["job"],"additionalProperties":false}
        """);

    private readonly InMemoryChatHistoryProvider history = new();
    private readonly ChatClientAgent agent;
    private readonly AIFunction immediate;
    private int immediateInvocations;

    public DeferredAgent(IChatClient client)
    {
        immediate = AIFunctionFactory.Create(GetContext, ImmediateName, "Get the context code.");
        agent = new ChatClientAgent(client.AsBuilder().UseFunctionInvocation(configure: invocation =>
        {
            invocation.MaximumIterationsPerRequest = 8;
            invocation.TerminateOnUnknownCalls = true;
        }).Build(), new ChatClientAgentOptions
        {
            Name = "DeferredToolCalling",
            ChatHistoryProvider = history,
            ChatOptions = new ChatOptions { Tools = [immediate, DeclareDeferredTool()], Temperature = 0, MaxOutputTokens = 512 }
        });
    }

    public static AIFunctionDeclaration DeclareDeferredTool() =>
        AIFunctionFactory.CreateDeclaration(DeferredName, "Run the indicated job and return its code.", DeferredSchema);

    public async Task<Checkpoint> StartAsync(ModelSettings settings, CancellationToken cancellationToken)
    {
        var session = await agent.CreateSessionAsync(cancellationToken);
        var prompt = settings switch
        {
            { DeferredPair: true } => DeferredPairPrompt,
            { MixedBatch: true } => MixedPrompt,
            _ => Prompt
        };
        return await RunAsync(settings, session, [new ChatMessage(ChatRole.User, prompt)], cancellationToken);
    }

    public async Task<Checkpoint> ResumeAsync(Checkpoint checkpoint, CancellationToken cancellationToken)
    {
        if (checkpoint.IsComplete)
        {
            return checkpoint;
        }

        if (checkpoint.Pending.Length == 0 || checkpoint.Pending.Any(call => call.Result is null))
        {
            throw new InvalidOperationException("The whole tool-call batch must have results before resuming.");
        }

        var session = await agent.DeserializeSessionAsync(checkpoint.Session, cancellationToken: cancellationToken);
        var calls = UnansweredCalls(history.GetMessages(session));
        if (!calls.Select(call => call.CallId).SequenceEqual(checkpoint.Pending.Select(call => call.Id)))
        {
            throw new InvalidDataException("The pending call IDs do not match the restored session.");
        }

        immediateInvocations = checkpoint.ImmediateInvocations;
        var results = checkpoint.Pending.Select(call =>
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.Id, call.Result!.Value)]));
        return await RunAsync(checkpoint.Model, session, results, cancellationToken);
    }

    private async Task<Checkpoint> RunAsync(ModelSettings model, AgentSession session,
        IEnumerable<ChatMessage> messages, CancellationToken cancellationToken)
    {
        var response = model.Streaming
            ? await agent.RunStreamingAsync(messages, session, cancellationToken: cancellationToken)
                .ToAgentResponseAsync(cancellationToken)
            : await agent.RunAsync(messages, session, cancellationToken: cancellationToken);
        var approvals = response.Messages.SelectMany(message => message.Contents).OfType<ToolApprovalRequestContent>();
        if (approvals.Any())
        {
            throw new InvalidOperationException("Route human approval requests through the native MAF approval path.");
        }

        var calls = UnansweredCalls(history.GetMessages(session));
        if (calls.Any(call => call.Name is not (ImmediateName or DeferredName) || call.Exception is not null) ||
            (calls.Length > 0 && !calls.Any(call => call.Name == DeferredName)))
        {
            throw new InvalidDataException("The model returned an unsupported tool-call batch.");
        }

        var pending = new List<PendingCall>(calls.Length);
        foreach (var call in calls)
        {
            // A declaration stops the middleware before it invokes any sibling of this batch.
            var result = call.Name == ImmediateName
                ? (JsonElement?)CheckpointFile.ToJson(await immediate.InvokeAsync(new AIFunctionArguments(call.Arguments), cancellationToken))
                : null;
            pending.Add(new PendingCall(call.CallId, call.Name, CheckpointFile.ToJson(call.Arguments), result));
        }

        var snapshot = await agent.SerializeSessionAsync(session, cancellationToken: cancellationToken);
        return new Checkpoint(Checkpoint.CurrentVersion, model, snapshot, [.. pending], immediateInvocations,
            pending.Count == 0 ? response.Messages.LastOrDefault(message => message.Role == ChatRole.Assistant)?.Text ?? "" : null);
    }

    private static FunctionCallContent[] UnansweredCalls(IEnumerable<ChatMessage> messages)
    {
        var contents = messages.SelectMany(message => message.Contents).ToArray();
        var calls = contents.OfType<FunctionCallContent>().ToArray();
        if (calls.Select(call => call.CallId).Distinct(StringComparer.Ordinal).Count() != calls.Length)
        {
            throw new InvalidDataException("A call ID appears more than once in the session.");
        }

        var results = contents.OfType<FunctionResultContent>().Select(result => result.CallId).ToHashSet(StringComparer.Ordinal);
        return calls.Where(call => !results.Contains(call.CallId)).ToArray();
    }

    private string GetContext()
    {
        immediateInvocations++;
        return Context;
    }
}
