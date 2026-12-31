using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Runtime.Worker.MicrosoftAgentFramework;
using Microsoft.Extensions.AI;

namespace Agentstration.Runtime.Tests;

public sealed partial class AwpAssignmentExecutorTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RequiredToolCorrectionLetsTheModelRetryWithTheSameConversation(bool directAgent)
    {
        const string missing = "required_tool_not_called: Call verification successfully.";
        const string failed = "required_tool_call_failed: verification returned invalid_arguments.";
        var modelCalls = 0;
        var toolCalls = 0;
        var reviews = 0;
        var handler = new GraphHandler(TestNow)
        {
            ModelResponseFactory = request =>
            {
                var history = request.Messages.SelectMany(message => message.Contents).OfType<AwpModelTextContent>()
                    .Select(message => message.Text).ToArray();
                var call = ++modelCalls;
                if (call == 2 || call == 4)
                {
                    CollectionAssert.Contains(history, call == 2 ? missing : failed);
                    CollectionAssert.Contains(history, "Premature answer");
                    return [new AwpModelToolCallContent($"verify-{call}", "verification",
                        JsonSerializer.SerializeToElement(new { corrected = call == 4 }))];
                }
                return [new AwpModelTextContent(call == 5 ? "Verified answer" : "Premature answer")];
            },
            AgentToolResultFactory = request =>
            {
                Assert.AreEqual("tool-verification", request.ToolId);
                var corrected = request.Arguments!.Value.GetProperty("corrected").GetBoolean();
                Assert.AreEqual(++toolCalls == 2, corrected);
                return JsonSerializer.SerializeToElement(new { state = corrected ? "succeeded" : "failed" });
            },
            ReviewRequiredTools = _ => new(++reviews switch { 1 => missing, 2 => failed, _ => null })
        };
        var agent = AgentMaterial() with { AgentName = "assistant", HasRequiredTools = directAgent, Tools = [ToolMaterial("verification")] };
        var (result, _) = await ExecuteGraphAsync(AgentAnswerGraph(), JsonSerializer.SerializeToElement(new { }), handler,
            agentMaterial: agent, directAgent: directAgent, stepsWithRequiredTools: directAgent ? null : ["answer"]);

        Assert.AreEqual("Verified answer", result.Output?.GetString());
        Assert.AreEqual(2, toolCalls);
        Assert.AreEqual(3, reviews);
        CollectionAssert.AreEqual(new[] { "Verified answer" }, handler.Events
            .Where(value => value.Kind == AwpExecutionEventKind.ResponseDelta)
            .Select(value => value.Payload?.GetProperty("content").GetString()).ToArray());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OrchestrationOnlyPublishesTheReviewedCandidate(bool streaming)
    {
        const string correction = "required_tool_not_called: Call verification successfully.";
        var reviews = 0;
        var handler = new GraphHandler(TestNow)
        {
            ModelOutput = "answer",
            ReviewRequiredTools = _ => new(++reviews == 1 ? correction : null)
        };
        var clock = new WorkerClock();
        using var credential = new AwpClientCredential(Guid.NewGuid(), Guid.NewGuid(), "test-instance",
            System.Text.Encoding.UTF8.GetBytes("test-worker-secret-material-at-least-32-bytes"));
        using var client = new AwpClient(new Uri("https://authority.test"), credential, new(Guid.NewGuid()), clock, 0, handler);
        var assignment = new AwpRunAssignment(new(Guid.NewGuid()), new(Guid.NewGuid()),
            new(Guid.NewGuid(), Guid.NewGuid().ToString("D")), new AwpRootFlowRunTarget("flow-run"),
            new(AwpRuntimeKinds.MicrosoftAgentFramework, "1.0", "1.0"),
            new("material", "1.0", "digest"), new("ownership", 1, TestNow.AddMinutes(5), 15));
        var session = new AwpAssignmentSession(client, assignment, TestNow, clock, TimeSpan.FromSeconds(5));
        var input = JsonSerializer.SerializeToElement(new { });
        var material = new AwpRootFlowExecutionMaterial("material", "1.0", "digest", "flow-run",
            "flow", "default", "1.0", "hash", input, input, [AgentMaterial() with { HasRequiredTools = true }], Guid.NewGuid());
        var coordinator = new AwpFlowExecutionCoordinator(session, material);
        var resolver = new AwpFlowChatClientResolver(session, material, coordinator);
        using var chat = await resolver.ResolveAsync(AwpFlowChatClientResolver.ProfileFor("agent"));
        ChatMessage[] messages = [new(ChatRole.User, "Task")];

        var answer = streaming
            ? (await chat.GetStreamingResponseAsync(messages).ToChatResponseAsync()).Text
            : (await chat.GetResponseAsync(messages)).Text;

        Assert.AreEqual("answer", answer);
        Assert.HasCount(2, handler.ModelRequests);
        CollectionAssert.Contains(handler.ModelRequests[1].Messages.SelectMany(message => message.Contents)
            .OfType<AwpModelTextContent>().Select(message => message.Text).ToArray(), correction);
        Assert.AreEqual("answer", string.Concat(handler.Events.Where(value => value.Kind == AwpExecutionEventKind.ResponseDelta)
            .Select(value => value.Payload?.GetProperty("content").GetString())));
    }

    [TestMethod]
    public async Task RequiredDeferredToolSuspendsBeforeReviewingTheAgentAnswer()
    {
        var handler = new GraphHandler(TestNow)
        {
            ModelResponseFactory = _ => [new AwpModelToolCallContent("verify", "verification",
                JsonSerializer.SerializeToElement(new { }))],
            ReviewRequiredTools = _ => throw new AssertFailedException("A pending Tool must be dispatched before review.")
        };
        var agent = AgentMaterial() with
        {
            HasRequiredTools = true,
            Tools = [ToolMaterial("verification")],
            DeferredToolIds = ["tool-verification"]
        };

        var (result, _) = await ExecuteGraphAsync(AgentAnswerGraph(), JsonSerializer.SerializeToElement(new { }), handler,
            agentMaterial: agent, directAgent: true);

        Assert.IsTrue(result.SuspendedForTool);
        Assert.HasCount(1, handler.CheckpointRequests);
        Assert.IsFalse(handler.Events.Any(value => value.Kind == AwpExecutionEventKind.TurnCompleted));
    }
}
