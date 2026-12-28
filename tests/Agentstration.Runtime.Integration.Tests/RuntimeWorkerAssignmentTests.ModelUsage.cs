using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Infrastructure.Runtime;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedAgentRunKeepsUsageFromTheFirstModelCallWithoutATurnDiagnostic(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var assignment = claim.Assignment;
        var arguments = JsonSerializer.SerializeToElement(new { });
        var tool = new RuntimeExecutionToolMaterial("fixture-tool", ResourceNamespace.Default, "Fixture Tool", null,
            arguments, null, false, null, null, null);
        var agent = new RuntimeExecutionAgentMaterial("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "prompt-agent", "Agent", "", "", "deterministic", ResourceNamespace.Default, [tool]);
        var material = new RuntimeDirectAgentExecutionMaterial(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest, assignment.WorkspaceId, assignment.TenantId, Guid.NewGuid(), assignment.TargetRunId,
            new() { Messages = [new(RuntimeMessageRole.User, "test")] }, new(), agent);
        using var model = new ToolThenFailureModel();
        var gateway = new RuntimeWorkerOperationGateway(model, new FixedToolResult(), null!, null!, null!, null!, null!, null!, null!,
            fixture.Clock, new CurrentRequestContext(), NullLogger<RuntimeWorkerOperationGateway>.Instance, runtimeRuns: fixture.Runs);
        var execution = new RuntimeWorkerExecutionService(fixture.Service, new ControlledSuspensionMaterials(material, null), gateway,
            new(), fixture.LeaseGuards, new FixturePayloads(), fixture.Clock);
        var turn = await fixture.Service.OpenTurnAsync(claim.Ownership, fixture.RunId, null, agent.ParticipantId, default);
        var user = new RuntimeGovernedModelMessage(RuntimeMessageRole.User, [new RuntimeGovernedModelText("test")]);

        var first = await execution.InvokeModelAsync(claim.Ownership, agent.ParticipantId, turn.Id, turn.AttemptId, [user], [], default);
        var call = (RuntimeGovernedModelToolCall)first.Contents.Single();
        var toolResult = await execution.InvokeToolAsync(claim.Ownership, agent.ParticipantId, turn.Id, turn.AttemptId,
            RuntimeToolCallIdentity.FromModelCallId(call.CallId), tool.Id, call.Arguments, Guid.NewGuid(), default);
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => execution.InvokeModelAsync(
            claim.Ownership, agent.ParticipantId, turn.Id, turn.AttemptId,
            [user, new(RuntimeMessageRole.Assistant, [call]), new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult(call.CallId, toolResult!.Value)])],
            [], default));
        Assert.AreEqual("Deterministic second model failure.", failure.Message);

        var command = new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Failed, Guid.NewGuid(), ErrorCode: "model_failure");
        await fixture.Service.CompleteAsync(claim.Ownership, command, default);
        await fixture.Service.CompleteAsync(claim.Ownership, command, default);

        var events = await fixture.Runs.ListEventsAsync(Workspace, fixture.RunId, 0, default);
        var calls = events.Select(entry => entry.ModelCall).OfType<RuntimeModelCall>().ToArray();
        Assert.HasCount(2, calls);
        Assert.IsTrue(calls[0].Succeeded);
        Assert.IsFalse(calls[1].Succeeded);
        Assert.AreEqual(new AgentExecutionUsage(10, 2, 12), calls[0].Usage);
        var status = (await fixture.Runs.GetAsync(Workspace, fixture.RunId, default))!.Value.Status;
        Assert.AreEqual(RuntimeRunState.Failed, status.State);
        Assert.AreEqual(calls[0].Usage, new AgentExecutionUsage(status.InputTokens, status.OutputTokens, status.TotalTokens));
    }

    private sealed class FixedToolResult : IToolExecutionPipeline
    {
        public ValueTask<JsonElement?> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<JsonElement?>(JsonSerializer.SerializeToElement("fixed result"));
    }

    private sealed class ToolThenFailureModel : IChatClientResolver, IChatClient
    {
        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (messages.Last().Role == ChatRole.Tool)
                throw new InvalidOperationException("Deterministic second model failure.");

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("fixture-call", "fixture-tool")]))
            {
                ModelId = "deterministic",
                Usage = new() { InputTokenCount = 10, OutputTokenCount = 2, TotalTokenCount = 12 }
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
