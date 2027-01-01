using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Local;
using Agentstration.Runtime.MicrosoftAgentFramework;
using Agentstration.Schemas;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.Tests;

[TestClass]
public sealed partial class AgentFrameworkRuntimeFactoryTests
{
    [TestMethod]
    [TestCategory("Component")]
    public void FlowOrchestrationMapsToolApprovalRequestsAndResponsesAsConfirmations()
    {
        var approval = new ToolApprovalRequestContent(
            "approval-1",
            new FunctionCallContent("call-1", "delete_record", new Dictionary<string, object?>()));
        var envelope = new TestApprovalEnvelope(approval);
        var port = RequestPort.Create<TestApprovalEnvelope, TestApprovalResponse>("approval-port");
        var request = ExternalRequest.Create(port, envelope, "request-1");

        var description = AgentFrameworkFlowOrchestrationEngine.DescribeInteraction(request, "ignored");
        Assert.AreEqual(InputRequestType.Confirmation, description.Type);
        StringAssert.Contains(description.Prompt, "Approve");

        var input = new InputRequest
        {
            ScopeRef = ResourceScopeRef.Workspace(TestWorkspaceId.Value),
            Id = "input-1",
            RunId = "run-1",
            RuntimeRequestId = request.RequestId,
            Prompt = description.Prompt,
            Type = description.Type,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            Status = InputRequestStatus.Answered,
            Response = new(DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(true), "principal-1")
        };
        var response = AgentFrameworkFlowOrchestrationEngine.CreateResponse(request, input);

        Assert.IsTrue(response.TryGetDataAs<TestApprovalResponse>(out var wrapped));
        var approvalResponse = wrapped!.Messages.SelectMany(message => message.Contents)
            .OfType<ToolApprovalResponseContent>().Single();
        Assert.IsTrue(approvalResponse.Approved);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task MafToolAdapterHasNoProviderEscapeHatchAndAlwaysUsesPipeline()
    {
        var tool = new TestTool();
        var pipeline = new RecordingToolExecutionPipeline();
        var workspaceId = new WorkspaceId(Guid.Parse("44444444-4444-4444-4444-444444444444"));
        var template = new ToolExecutionContext
        {
            ToolCallId = "pending",
            InvocationId = "pending",
            ToolId = "pending",
            ToolName = "pending",
            TenantId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            WorkspaceId = workspaceId,
            PrincipalId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            RunId = "run-1",
            AgentId = "agent-1",
            AgentVersion = 7,
            AgentRevisionId = "revision-7",
            CorrelationId = "correlation-1"
        };
        var function = Assert.IsInstanceOfType<AIFunction>(
            AgentFrameworkRuntimeFactory.MapTool(tool, pipeline, template));
        var arguments = new AIFunctionArguments(new Dictionary<string, object?> { ["value"] = "hello" });

        _ = await function.InvokeAsync(arguments);
        _ = await function.InvokeAsync(arguments);

        Assert.IsNull(typeof(IAgentTool).GetMethod("GetService"));
        Assert.IsNull(typeof(IAgentTool).GetMethod("InvokeAsync"));
        Assert.AreEqual(2, pipeline.Contexts.Count);
        var first = pipeline.Contexts[0];
        var second = pipeline.Contexts[1];
        Assert.AreEqual(tool.Id, first.ToolId);
        Assert.AreEqual(workspaceId, first.WorkspaceId);
        Assert.AreEqual("run-1", first.RunId);
        Assert.AreEqual("agent-1", first.AgentId);
        Assert.AreEqual(7, first.AgentVersion);
        Assert.AreEqual("revision-7", first.AgentRevisionId);
        Assert.AreEqual(first.ToolCallId, second.ToolCallId);
        Assert.AreNotEqual(first.InvocationId, second.InvocationId);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DirectAgentExecutionInvokesToolThroughPipelineWithRuntimeScope()
    {
        using var chatClient = new RecordingChatClient
        {
            ResponseFactory = (call, _, options) => call == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("direct-call-1", options!.Tools!.Single().Name,
                        new Dictionary<string, object?> { ["value"] = "hello" })
                ]))
                {
                    Usage = new UsageDetails { InputTokenCount = 12, OutputTokenCount = 4, TotalTokenCount = 16 }
                }
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "DIRECT_OK"))
                {
                    Usage = new UsageDetails { InputTokenCount = 23, OutputTokenCount = 7, TotalTokenCount = 30 }
                }
        };
        var tool = new TestTool();
        var pipeline = new RecordingToolExecutionPipeline();
        var definition = Definition() with
        {
            EffectiveToolNames = [tool.Id],
            ToolReferences = [new(tool.Id, ResourceNamespace.Default, ResourceScopeRef.Instance, Guid.NewGuid(), 1)]
        };
        var runtime = await new AgentFrameworkRuntimeFactory(
                new RecordingResolver(chatClient),
                NullLoggerFactory.Instance,
                new GenAiObservabilityOptions())
            .CreateAsync(definition, "revision-direct", new AgentRuntimeContext(new SingleToolCatalog(tool), pipeline), default);
        var workspaceId = new WorkspaceId(Guid.Parse("55555555-5555-5555-5555-555555555555"));

        var result = await runtime.ExecuteAsync(new AgentExecutionRequest(
            "Use the tool",
            "run-direct",
            ToolExecution: new ToolExecutionScope
            {
                TenantId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                WorkspaceId = workspaceId,
                PrincipalId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
                ExecutionId = "run-direct",
                FlowStepId = "agent-step",
                CorrelationId = "correlation-direct",
                PersistArguments = true
            }), default);

        Assert.AreEqual("DIRECT_OK", result.Output);
        Assert.AreEqual(new AgentExecutionUsage(35, 11, 46), result.Usage);
        Assert.AreEqual(new ResourceReference(tool.Id, ResourceScopeRef.Instance, ResourceNamespace.Default), pipeline.Contexts.Single().ExposedTools!.Single());
        var invocation = pipeline.Contexts.Single();
        Assert.AreEqual(workspaceId, invocation.WorkspaceId);
        Assert.AreEqual("run-direct", invocation.RunId);
        Assert.AreEqual("agent-step", invocation.FlowStepId);
        Assert.AreEqual("revision-direct", invocation.AgentRevisionId);
        Assert.AreEqual("correlation-direct", invocation.CorrelationId);
        Assert.AreEqual(true, invocation.PersistArguments);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task StreamingAgentToolCallStillUsesGovernedPipeline()
    {
        using var chatClient = new RecordingChatClient
        {
            ResponseFactory = (call, _, options) => call == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("stream-call-1", options!.Tools!.Single().Name,
                        new Dictionary<string, object?> { ["value"] = "hello" })
                ]))
                {
                    Usage = new UsageDetails { InputTokenCount = 12, TotalTokenCount = 16 }
                }
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "STREAM_OK"))
                {
                    Usage = new UsageDetails { InputTokenCount = 23, OutputTokenCount = 7, TotalTokenCount = 30 }
                }
        };
        var tool = new TestTool();
        var pipeline = new RecordingToolExecutionPipeline();
        var runtime = await new AgentFrameworkRuntimeFactory(
                new RecordingResolver(chatClient), NullLoggerFactory.Instance, new GenAiObservabilityOptions())
            .CreateAsync(Definition() with { EffectiveToolNames = [tool.Id] }, "revision-stream",
                new AgentRuntimeContext(new SingleToolCatalog(tool), pipeline), default);
        var workspaceId = new WorkspaceId(Guid.Parse("55555555-5555-5555-5555-555555555555"));
        var events = new List<AgentExecutionEvent>();
        await foreach (var item in runtime.ExecuteEventsAsync(new AgentExecutionRequest(
            "Use the tool", "run-stream",
            Execution: new AgentExecutionOptions { Streaming = RuntimeStreamingMode.Enabled },
            ToolExecution: new ToolExecutionScope
            {
                TenantId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                WorkspaceId = workspaceId,
                PrincipalId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
                ExecutionId = "run-stream",
                CorrelationId = "correlation-stream"
            }))) events.Add(item);

        Assert.IsTrue(chatClient.StreamingCalls > 0);
        var result = events.OfType<ExecutionCompleted>().Single().Result;
        Assert.AreEqual("STREAM_OK", result.Output);
        Assert.AreEqual(new AgentExecutionUsage(35, 7, 46), result.Usage);
        Assert.AreEqual(result.Usage, events.OfType<UsageUpdated>().Single().Usage);
        var invocation = pipeline.Contexts.Single();
        Assert.AreEqual(workspaceId, invocation.WorkspaceId);
        Assert.AreEqual("run-stream", invocation.RunId);
        Assert.AreEqual("revision-stream", invocation.AgentRevisionId);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task MafToolAdapterPropagatesCancellationAndProviderDiagnostics()
    {
        var tool = new TestTool();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancellingPipeline = new RecordingToolExecutionPipeline((_, token) =>
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult<JsonElement?>(null);
        });
        var function = Assert.IsInstanceOfType<AIFunction>(
            AgentFrameworkRuntimeFactory.MapTool(tool, cancellingPipeline, Template()));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await function.InvokeAsync(new AIFunctionArguments(), cancelled.Token));

        var expected = new InvalidOperationException("provider diagnostic: tools/call failed");
        var failingPipeline = new RecordingToolExecutionPipeline(
            (_, _) => ValueTask.FromException<JsonElement?>(expected));
        function = Assert.IsInstanceOfType<AIFunction>(
            AgentFrameworkRuntimeFactory.MapTool(tool, failingPipeline, Template()));
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await function.InvokeAsync(new AIFunctionArguments()));
        Assert.AreSame(expected, actual);

        static ToolExecutionContext Template() => new()
        {
            ToolCallId = "pending",
            InvocationId = "pending",
            ToolId = "pending",
            ToolName = "pending",
            RunId = "run-diagnostics"
        };
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void FlowOrchestrationMapsMafExecutorIdentityToInternalParticipantId()
    {
        using var chatClient = new RecordingChatClient();
        AIAgent agent = new ChatClientAgent(chatClient, name: "agent-1");
        IReadOnlyDictionary<string, AIAgent> participants = new Dictionary<string, AIAgent>
        {
            ["agent-1"] = agent
        };

        Assert.AreEqual(
            "agent-1",
            AgentFrameworkFlowOrchestrationEngine.ResolveParticipantId(agent.Id, "generated-executor", participants));
        var exception = Assert.ThrowsExactly<FlowValidationException>(() =>
            AgentFrameworkFlowOrchestrationEngine.ResolveParticipantId("unknown-agent", "unknown-maf-executor", participants));
        Assert.AreEqual("flow_orchestration_participant_unmapped", exception.Code);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task GroupChatWithObservabilityEmitsTurnsWithInternalParticipantIds()
    {
        using var chatClient = new RecordingChatClient();
        var factory = new AgentFrameworkRuntimeFactory(
            new RecordingResolver(chatClient),
            NullLoggerFactory.Instance,
            new GenAiObservabilityOptions { Enabled = true });
        var agentResolver = new RecordingAgentResolver();
        var engine = new AgentFrameworkFlowOrchestrationEngine(
            agentResolver,
            new EmptyToolCatalog(),
            factory);
        var packNamespace = new ResourceNamespace("daily-life-assistant");
        var definition = new OrchestrationFlowDefinition(
            [
                new FlowTargetReference(FlowTargetKind.Agent, "agent-1", Namespace: packNamespace),
                new FlowTargetReference(FlowTargetKind.Agent, "agent-2", Namespace: packNamespace)
            ],
            new GroupChatOrchestrationPattern(2));
        var events = new List<FlowExecutionEvent>();

        await foreach (var item in engine.ExecuteAsync(new FlowOrchestrationExecutionRequest(
            TestWorkspaceId,
            "run-1",
            definition,
            JsonSerializer.SerializeToElement(new { prompt = "Discuss" }),
            "correlation-1")))
            events.Add(item);

        CollectionAssert.AreEqual(
            new[] { "agent-1", "agent-2" },
            events.OfType<FlowParticipantTurnStarted>().Select(item => item.ParticipantId).ToArray());
        CollectionAssert.AreEqual(
            new[] { 1, 2 },
            events.OfType<FlowParticipantTurnStarted>().Select(item => item.Turn).ToArray());
        Assert.IsTrue(agentResolver.ResolvedNamespaces.All(@namespace => @namespace == packNamespace));
        Assert.AreEqual(2, events.OfType<FlowParticipantTurnCompleted>().Count());
        var transitions = events.Where(item => item is FlowParticipantTurnStarted or FlowParticipantTurnCompleted)
            .Select(item => item switch
            {
                FlowParticipantTurnStarted started => $"start:{started.ParticipantId}:{started.Turn}",
                FlowParticipantTurnCompleted completed => $"complete:{completed.ParticipantId}:{completed.Turn}",
                _ => throw new UnreachableException()
            }).ToArray();
        CollectionAssert.AreEqual(
            new[] { "start:agent-1:1", "complete:agent-1:1", "start:agent-2:2", "complete:agent-2:2" },
            transitions,
            string.Join(", ", transitions));
        Assert.IsTrue(chatClient.Messages.Any(message =>
            message.Role == ChatRole.User && message.Text.Contains("Discuss", StringComparison.Ordinal)));
        Assert.HasCount(2, chatClient.Calls);
        Assert.IsTrue(chatClient.Calls[1].Any(message => message.Text.Contains("OK", StringComparison.Ordinal)),
            string.Join(" | ", chatClient.Calls[1].Select(message => $"{message.Role}:{message.AuthorName}:{message.Text}")));
        var result = events.OfType<FlowExecutionCompleted>().Single().Result;
        Assert.AreEqual(FlowOrchestrationStrategy.GroupChat, result.Strategy);
        Assert.HasCount(2, result.Participants);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task SequentialPassesThePreviousResponseAndReturnsTheLastParticipant()
    {
        using var chatClient = new RecordingChatClient();
        var events = await ExecuteOrchestrationAsync(new SequentialOrchestrationPattern(), chatClient);

        Assert.HasCount(2, chatClient.Calls);
        Assert.IsTrue(chatClient.Calls[1].Any(message => message.Text.Contains("OK", StringComparison.Ordinal)));
        var result = events.OfType<FlowExecutionCompleted>().Single().Result;
        CollectionAssert.AreEqual(new[] { "agent-1", "agent-2" }, result.Participants.Select(value => value.ParticipantId).ToArray());
        Assert.AreEqual("OK", result.FinalOutput.GetString());
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("invalid JSON", "data_contract_json_invalid")]
    [DataRow("42", "data_contract_violation")]
    [DataRow("{}", null)]
    public async Task SequentialValidatesTheFirstParticipantBeforeInvokingTheSecond(string text, string? errorCode)
    {
        using var chatClient = new RecordingChatClient
        {
            ResponseFactory = (call, _, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant, call == 1 ? text : "OK"))
        };
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}""");
        var agents = new RecordingAgentResolver(outputSchema: id => id == "agent-1" ? schema : null);
        var execution = ExecuteOrchestrationAsync(new SequentialOrchestrationPattern(), chatClient, agents);
        if (errorCode is not null)
        {
            var failure = await Assert.ThrowsExactlyAsync<DataContractException>(() => execution);
            Assert.AreEqual(errorCode, failure.Code);
            Assert.AreEqual("agent-1", failure.Failure.StepName);
            Assert.HasCount(1, chatClient.Calls);
            return;
        }

        var events = await execution;
        Assert.HasCount(2, chatClient.Calls);
        Assert.IsTrue(chatClient.Calls[1].Any(message => message.Text.Contains(text, StringComparison.Ordinal)));
        Assert.AreEqual(JsonValueKind.Object, events.OfType<FlowExecutionCompleted>().Single().Result.Participants[0].Output.ValueKind);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ConcurrentRunsEveryParticipantAndKeepsDeclaredResultOrder()
    {
        using var chatClient = new RecordingChatClient();
        var events = await ExecuteOrchestrationAsync(new ConcurrentOrchestrationPattern(), chatClient);

        Assert.HasCount(2, chatClient.Calls);
        Assert.IsTrue(chatClient.Calls.All(call => call.Any(message => message.Text.Contains("Discuss", StringComparison.Ordinal))));
        var result = events.OfType<FlowExecutionCompleted>().Single().Result;
        CollectionAssert.AreEqual(new[] { "agent-1", "agent-2" }, result.Participants.Select(value => value.ParticipantId).ToArray());
        Assert.AreEqual(JsonValueKind.Array, result.FinalOutput.ValueKind);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task OrchestrationCountsBothModelRoundsOfAGovernedToolCallForItsParticipant()
    {
        var tool = new TestTool();
        var pipeline = new RecordingToolExecutionPipeline();
        using var chatClient = new RecordingChatClient
        {
            ResponseFactory = (call, _, _) => call switch
            {
                1 => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("lookup-1", tool.Name, new Dictionary<string, object?>())]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                    Usage = new UsageDetails { InputTokenCount = 12, OutputTokenCount = 4, TotalTokenCount = 16 }
                },
                2 => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Tool result"))
                {
                    FinishReason = ChatFinishReason.Stop,
                    Usage = new UsageDetails { InputTokenCount = 23, OutputTokenCount = 7, TotalTokenCount = 30 }
                },
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Reviewed"))
                {
                    FinishReason = ChatFinishReason.Stop,
                    Usage = new UsageDetails { InputTokenCount = 20, OutputTokenCount = 1, TotalTokenCount = 21 }
                }
            }
        };
        var events = await ExecuteOrchestrationAsync(new SequentialOrchestrationPattern(), chatClient,
            new RecordingAgentResolver([tool.Id]), new SingleToolCatalog(tool), pipeline);

        Assert.HasCount(3, chatClient.Calls);
        Assert.HasCount(1, pipeline.Contexts);
        var participants = events.OfType<FlowExecutionCompleted>().Single().Result.Participants;
        Assert.AreEqual(new FlowStepRunUsage(35, 11, 46), participants.Single(value => value.ParticipantId == "agent-1").Usage);
        Assert.AreEqual(new FlowStepRunUsage(20, 1, 21), participants.Single(value => value.ParticipantId == "agent-2").Usage);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void HandoffTerminationPhraseFilterRemovesMarkerAcrossStreamingUpdates()
    {
        var filter = new AgentFrameworkFlowOrchestrationEngine.TerminationPhraseFilter("[[HANDOFF_COMPLETE]]");

        Assert.AreEqual("Final answer. ", filter.Append("Final answer. [[HAND"));
        Assert.AreEqual(string.Empty, filter.Append("OFF_COMPLETE]]"));
        Assert.AreEqual(string.Empty, filter.Flush());
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HandoffUsesTheContinuationPromptToStopAfterAnUnmarkedAnswer(bool structured)
    {
        const string json = """{"ok":true}""";
        var answer = (structured ? json : "HANDOFF_OK") + "\n";
        using var chatClient = new RecordingChatClient
        {
            Metadata = new ModelChatClientMetadata(
                "reasoning-default",
                "local-reasoning",
                "ollama",
                "ollama-local",
                "qwen3:4b",
                new ModelGenerationOptions
                {
                    Temperature = 0.35,
                    TopP = 0.75,
                    TopK = 24,
                    MaxOutputTokens = 1200,
                    Seed = 42,
                    StopSequences = ["STOP"]
                },
                new ModelReasoningOptions
                {
                    Mode = ReasoningMode.Enabled,
                    Effort = Agentstration.Models.ReasoningEffort.Medium
                }),
            ResponseFactory = (call, _, options) =>
            {
                if (call == 1)
                {
                    var handoff = options?.Tools?.SingleOrDefault(tool => tool.Name.StartsWith("handoff_to_", StringComparison.Ordinal))
                        ?? throw new InvalidOperationException($"The Handoff workflow did not expose the destination transfer tool: {string.Join(", ", options?.Tools?.Select(tool => tool.Name) ?? [])}.");
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                        [new FunctionCallContent("handoff-1", handoff.Name, new Dictionary<string, object?>())]));
                }
                return call == 2
                    ? new ChatResponse(new ChatMessage(ChatRole.Assistant, answer))
                    {
                        Usage = new UsageDetails { InputTokenCount = 12, OutputTokenCount = 3 }
                    }
                    : new ChatResponse(new ChatMessage(ChatRole.Assistant, "[[HANDOFF_COMPLETE]]"))
                    {
                        Usage = new UsageDetails { InputTokenCount = 12, OutputTokenCount = 3 }
                    };
            }
        };
        var events = await ExecuteOrchestrationAsync(
            new HandoffOrchestrationPattern(
                "agent-1",
                [new FlowHandoff("agent-1", "agent-2")],
                Autonomous: true,
                TerminationPhrase: "[[HANDOFF_COMPLETE]]"),
            chatClient,
            new RecordingAgentResolver(
                instructions: id => $"Instructions for {id}.",
                outputSchema: _ => structured
                    ? JsonSerializer.Deserialize<JsonElement>("""{"type":"object","required":["ok"]}""")
                    : null));

        Assert.HasCount(3, chatClient.Calls);
        Assert.IsTrue(chatClient.CallOptions[0].Instructions?.Contains("Instructions for agent-1.", StringComparison.Ordinal) == true);
        Assert.IsTrue(chatClient.CallOptions[1].Instructions?.Contains("Instructions for agent-2.", StringComparison.Ordinal) == true);
        Assert.IsFalse(chatClient.CallOptions[1].Instructions?.Contains("Instructions for agent-1.", StringComparison.Ordinal) == true);
        Assert.IsTrue(chatClient.CallOptions[0].Instructions?.Contains("Use a handoff tool", StringComparison.Ordinal) == true);
        Assert.IsTrue(chatClient.CallOptions.All(options => options.ModelId == "qwen3:4b"));
        Assert.IsTrue(chatClient.CallOptions.All(options => options.Temperature == 0.35f));
        Assert.IsTrue(chatClient.CallOptions.All(options => options.TopP == 0.75f));
        Assert.IsTrue(chatClient.CallOptions.All(options => options.TopK == 24));
        Assert.IsTrue(chatClient.CallOptions.All(options => options.MaxOutputTokens == 1200));
        Assert.IsTrue(chatClient.CallOptions.All(options => options.Seed == 42));
        Assert.IsTrue(chatClient.CallOptions.All(options => options.StopSequences?.SequenceEqual(["STOP"]) == true));
        Assert.IsTrue(chatClient.CallOptions.All(options => Equals(options.AdditionalProperties?["reasoning_enabled"], true)));
        Assert.IsTrue(chatClient.CallOptions.All(options => Equals(options.AdditionalProperties?["reasoning_effort"], "medium")));
        Assert.IsTrue(chatClient.Calls[2].Any(message =>
            message.Text.Contains("reply only with [[HANDOFF_COMPLETE]]", StringComparison.Ordinal)));
        CollectionAssert.AreEqual(
            new[] { "agent-1", "agent-2" },
            events.OfType<FlowParticipantTurnStarted>().Select(value => value.ParticipantId).ToArray(),
            string.Join(", ", events.Select(value => value.GetType().Name)));
        CollectionAssert.AreEqual(
            events.OfType<FlowParticipantTurnStarted>().Select(value => $"{value.ParticipantId}:{value.Turn}").ToArray(),
            events.OfType<FlowParticipantTurnCompleted>().Select(value => $"{value.ParticipantId}:{value.Turn}").ToArray(),
            "Every participant turn that starts must emit a matching completion event.");
        var handoff = events.OfType<FlowParticipantHandoff>().Single();
        Assert.AreEqual("agent-1", handoff.FromParticipantId);
        Assert.AreEqual("agent-2", handoff.ToParticipantId);
        CollectionAssert.AreEqual(
            new[] { string.Empty, answer },
            events.OfType<FlowParticipantCompleted>()
                .SelectMany(value => value.Result.Turns)
                .Select(value => value.Content)
                .ToArray());
        CollectionAssert.AreEqual(
            new[] { "agent-1", "agent-2" },
            events.OfType<FlowParticipantCompleted>().Select(value => value.Result.ParticipantId).ToArray());
        var destination = events.OfType<FlowParticipantCompleted>().Single(value => value.Result.ParticipantId == "agent-2");
        Assert.AreEqual(24, destination.Result.Usage?.InputTokens);
        Assert.AreEqual(6, destination.Result.Usage?.OutputTokens);
        var finalOutput = events.OfType<FlowExecutionCompleted>().Single().Result.FinalOutput;
        if (structured)
        {
            Assert.AreEqual(JsonValueKind.Object, destination.Result.Output.ValueKind);
            Assert.AreEqual(JsonValueKind.Object, finalOutput.ValueKind);
            Assert.IsTrue(finalOutput.GetProperty("ok").GetBoolean());
        }
        else
        {
            Assert.AreEqual("HANDOFF_OK", finalOutput.GetString());
        }
        Assert.IsFalse(events.OfType<FlowParticipantDelta>()
            .Any(value => value.Content.Contains("HANDOFF_COMPLETE", StringComparison.Ordinal)));
        Assert.IsFalse(events.OfType<FlowParticipantCompleted>()
            .SelectMany(value => value.Result.Tools)
            .Any(tool => tool.StartsWith("handoff_to_", StringComparison.Ordinal)));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task MagenticRunsAutonomouslyWithoutExposingTheManagerAsAParticipant()
    {
        var ledgerCalls = 0;
        using var chatClient = new RecordingChatClient
        {
            ResponseFactory = (_, messages, _) =>
            {
                var prompt = messages.LastOrDefault()?.Text ?? string.Empty;
                if (prompt.Contains("is_request_satisfied", StringComparison.Ordinal))
                {
                    ledgerCalls++;
                    var satisfied = ledgerCalls > 1;
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant, $$"""
                        {
                          "is_request_satisfied": { "answer": {{satisfied.ToString().ToLowerInvariant()}}, "reason": "{{(satisfied ? "The participant answered." : "A participant must answer.")}}" },
                          "is_in_loop": { "answer": false, "reason": "No loop." },
                          "is_progress_being_made": { "answer": true, "reason": "The workflow is progressing." },
                          "next_speaker": { "answer": "agent-1", "reason": "The first participant owns the task." },
                          "instruction_or_question": { "answer": "Provide the answer.", "reason": "Complete the request." }
                        }
                        """));
                }

                var response = prompt.Contains("pre-survey", StringComparison.OrdinalIgnoreCase)
                    ? "No additional facts are required."
                    : prompt.Contains("devise a short bullet-point plan", StringComparison.OrdinalIgnoreCase)
                        ? "Ask agent-1 to answer, then return the result."
                        : ledgerCalls > 1 ? "MAGENTIC_OK" : "PARTICIPANT_OK";
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, response));
            }
        };

        var events = await ExecuteOrchestrationAsync(
            new MagenticOrchestrationPattern(
                new FlowTargetReference(FlowTargetKind.Agent, "manager"),
                MaximumRounds: 3,
                MaximumStalls: 2,
                MaximumResets: 1),
            chatClient);

        var result = events.OfType<FlowExecutionCompleted>().Single().Result;
        Assert.AreEqual(FlowOrchestrationStrategy.Magentic, result.Strategy);
        Assert.IsFalse(result.Participants.Any(participant => participant.ParticipantId == "manager"));
        Assert.IsTrue(
            result.Participants.Any(participant => participant.ParticipantId == "agent-1"),
            string.Join("\n--- CALL ---\n", chatClient.Calls.Select(call => string.Join("\n", call.Select(message => message.Text)))));
        Assert.AreEqual("MAGENTIC_OK", result.FinalOutput.GetString());
    }

    private static async Task<List<FlowExecutionEvent>> ExecuteOrchestrationAsync(
        FlowOrchestrationPattern pattern,
        RecordingChatClient chatClient,
        RecordingAgentResolver? agentResolver = null,
        IToolCatalog? tools = null,
        IToolExecutionPipeline? pipeline = null)
    {
        var factory = new AgentFrameworkRuntimeFactory(
            new RecordingResolver(chatClient),
            NullLoggerFactory.Instance,
            new GenAiObservabilityOptions { Enabled = true });
        var engine = new AgentFrameworkFlowOrchestrationEngine(agentResolver ?? new RecordingAgentResolver(),
            tools ?? new EmptyToolCatalog(), factory, configuredToolExecution: pipeline);
        var definition = new OrchestrationFlowDefinition(
            [
                new FlowTargetReference(FlowTargetKind.Agent, "agent-1"),
                new FlowTargetReference(FlowTargetKind.Agent, "agent-2")
            ],
            pattern);
        var events = new List<FlowExecutionEvent>();
        await foreach (var item in engine.ExecuteAsync(new FlowOrchestrationExecutionRequest(
            TestWorkspaceId,
            "run-pattern",
            definition,
            JsonSerializer.SerializeToElement(new { prompt = "Discuss" }),
            "correlation-pattern")))
            events.Add(item);
        return events;
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task FactoryResolvesDeclaredProfileAndPassesAgentInstructionsToMaf()
    {
        using var chatClient = new RecordingChatClient
        {
            Metadata = new ModelChatClientMetadata("reasoning-default", "local-reasoning", "ollama", "ollama-local", "qwen3:4b", new ModelGenerationOptions { Temperature = 0.2, MaxOutputTokens = 1000 })
        };
        var resolver = new RecordingResolver(chatClient);
        var factory = new AgentFrameworkRuntimeFactory(resolver, NullLoggerFactory.Instance, new GenAiObservabilityOptions { Enabled = false });
        var definition = Definition() with { ModelProfileNamespace = new ResourceNamespace("agentstration.sample-pack") };

        var runtime = await factory.CreateAsync(definition, "revision-1", new AgentRuntimeContext(new EmptyToolCatalog()), default);
        var result = await runtime.ExecuteAsync(new AgentExecutionRequest("What is HAVING?", "run-1", new ModelExecutionOptions(0.7f, 1500)), default);

        Assert.AreEqual(definition.ModelProfileName, resolver.RequestedProfile);
        Assert.AreEqual(definition.ModelProfileNamespace, resolver.RequestedNamespace);
        Assert.AreEqual("sql-expert", runtime.AgentId);
        Assert.AreEqual("OK", result.Output);
        Assert.IsTrue(chatClient.Options?.Instructions?.Contains(definition.EffectiveInstructions, StringComparison.Ordinal) == true);
        Assert.IsTrue(chatClient.Messages.Any(message => message.Role == ChatRole.User && message.Text.Contains("HAVING", StringComparison.Ordinal)));
        Assert.AreEqual("qwen3:4b", chatClient.Options?.ModelId);
        Assert.AreEqual(0.7f, chatClient.Options?.Temperature);
        Assert.AreEqual(1500, chatClient.Options?.MaxOutputTokens);
        Assert.AreEqual(0.7f, result.EffectiveOptions?.Temperature);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RuntimePresentationEnrichesInstructionsWithoutChangingPublishedDefinition(bool composed)
    {
        using var client = new RecordingChatClient();
        var enricher = new PresentationProbe();
        var factory = new AgentFrameworkRuntimeFactory(new RecordingResolver(client), NullLoggerFactory.Instance,
            new GenAiObservabilityOptions { Enabled = false }, [enricher]);
        var definition = Definition();
        var original = definition.EffectiveInstructions;
        var context = new AgentRuntimeContext(new EmptyToolCatalog());
        if (composed)
        {
            var agent = await factory.CreateAgentAsync(definition, "revision-1", 1, context, null, default);
            _ = await agent.RunAsync("Read the Knowledge");
        }
        else
        {
            var runtime = await factory.CreateAsync(definition, "revision-1", context, default);
            _ = await runtime.ExecuteAsync(new AgentExecutionRequest("Read the Knowledge"), default);
        }
        StringAssert.Contains(client.Options!.Instructions!, "runtime-presentation-probe");
        StringAssert.Contains(client.Options.Instructions!, original);
        Assert.AreEqual(original, definition.EffectiveInstructions);
        Assert.AreEqual(1, enricher.Calls);
    }

    private sealed class PresentationProbe : IRuntimeAgentPresentationEnricher
    {
        public int Calls { get; private set; }
        public Task<RuntimeAgentPresentation> EnrichAsync(RuntimeAgentPresentation presentation, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(presentation with { Instructions = presentation.Instructions + "\nruntime-presentation-probe" });
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task RuntimeResolvesCurrentProfileClientForEveryExecution()
    {
        using var first = new RecordingChatClient { Metadata = new ModelChatClientMetadata("profile", "deployment", "ollama", "local", "qwen3:1.7b") };
        using var second = new RecordingChatClient { Metadata = new ModelChatClientMetadata("profile", "deployment", "ollama", "local", "qwen3:4b") };
        var resolver = new RecordingResolver(first);
        var runtime = await new AgentFrameworkRuntimeFactory(resolver, NullLoggerFactory.Instance, new GenAiObservabilityOptions { Enabled = false })
            .CreateAsync(Definition(), "revision-1", new AgentRuntimeContext(new EmptyToolCatalog()), default);

        _ = await runtime.ExecuteAsync(new AgentExecutionRequest("first"), default);
        resolver.Client = second;
        var result = await runtime.ExecuteAsync(new AgentExecutionRequest("second"), default);

        Assert.AreEqual(2, resolver.ResolutionCount);
        Assert.AreEqual("qwen3:4b", result.ModelName);
        Assert.IsTrue(second.Messages.Any(message => message.Text.Contains("second", StringComparison.Ordinal)));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task NonStreamingRuntimePreservesModelUsageInDirectAndEventResults()
    {
        using var chatClient = new RecordingChatClient
        {
            ResponseFactory = (_, _, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Bonjour !"))
            {
                Usage = new UsageDetails { InputTokenCount = 20, OutputTokenCount = 5, TotalTokenCount = 25 }
            }
        };
        var runtime = await new AgentFrameworkRuntimeFactory(
            new RecordingResolver(chatClient), NullLoggerFactory.Instance, new GenAiObservabilityOptions { Enabled = false })
            .CreateAsync(Definition(), "revision-1", new AgentRuntimeContext(new EmptyToolCatalog()), default);

        var direct = await runtime.ExecuteAsync(new AgentExecutionRequest("Dis juste bonjour"), default);
        Assert.AreEqual("Bonjour !", direct.Output);
        Assert.AreEqual(20, direct.Usage?.InputTokens);
        Assert.AreEqual(5, direct.Usage?.OutputTokens);

        var events = new List<AgentExecutionEvent>();
        await foreach (var item in runtime.ExecuteEventsAsync(new AgentExecutionRequest(
            "Dis juste bonjour", Execution: new AgentExecutionOptions { Streaming = RuntimeStreamingMode.Disabled })))
            events.Add(item);
        var usage = events.OfType<UsageUpdated>().Single().Usage;
        Assert.AreEqual(20, usage.InputTokens);
        Assert.AreEqual(5, usage.OutputTokens);
        Assert.AreEqual(usage, events.OfType<ExecutionCompleted>().Single().Result.Usage);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task NonStreamingRuntimeLeavesUsageAbsentWhenProviderDoesNotReportIt()
    {
        using var chatClient = new RecordingChatClient();
        var runtime = await new AgentFrameworkRuntimeFactory(
            new RecordingResolver(chatClient), NullLoggerFactory.Instance, new GenAiObservabilityOptions { Enabled = false })
            .CreateAsync(Definition(), "revision-1", new AgentRuntimeContext(new EmptyToolCatalog()), default);

        var result = await runtime.ExecuteAsync(new AgentExecutionRequest("hello"), default);
        Assert.IsNull(result.Usage);
        var events = new List<AgentExecutionEvent>();
        await foreach (var item in runtime.ExecuteEventsAsync(new AgentExecutionRequest(
            "hello", Execution: new AgentExecutionOptions { Streaming = RuntimeStreamingMode.Disabled })))
            events.Add(item);
        Assert.IsFalse(events.OfType<UsageUpdated>().Any());
        Assert.IsNull(events.OfType<ExecutionCompleted>().Single().Result.Usage);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task NonStreamingRuntimeBoundsProviderTokenCounts()
    {
        using var chatClient = new RecordingChatClient
        {
            ResponseFactory = (_, _, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant, "OK"))
            {
                Usage = new UsageDetails { InputTokenCount = long.MaxValue, OutputTokenCount = -1 }
            }
        };
        var runtime = await new AgentFrameworkRuntimeFactory(
            new RecordingResolver(chatClient), NullLoggerFactory.Instance, new GenAiObservabilityOptions { Enabled = false })
            .CreateAsync(Definition(), "revision-1", new AgentRuntimeContext(new EmptyToolCatalog()), default);

        var result = await runtime.ExecuteAsync(new AgentExecutionRequest("hello"), default);

        Assert.AreEqual(int.MaxValue, result.Usage?.InputTokens);
        Assert.IsNull(result.Usage?.OutputTokens);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task RuntimeMapsCanonicalOptionsAndNormalizesStreamingEvents()
    {
        using var chatClient = new RecordingChatClient
        {
            Metadata = new ModelChatClientMetadata(
                "profile",
                "deployment",
                "ollama",
                "local",
                "qwen3:8b",
                Generation: new ModelGenerationOptions
                {
                    Temperature = 0.2,
                    TopP = 0.8,
                    TopK = 20,
                    Seed = 42,
                    StopSequences = ["STOP"]
                },
                Reasoning: new ModelReasoningOptions { Mode = ReasoningMode.Enabled, Effort = Agentstration.Models.ReasoningEffort.Medium })
        };
        var runtime = await new AgentFrameworkRuntimeFactory(new RecordingResolver(chatClient), NullLoggerFactory.Instance, new GenAiObservabilityOptions { Enabled = false })
            .CreateAsync(Definition(), "revision-1", new AgentRuntimeContext(new EmptyToolCatalog()), default);

        var events = new List<AgentExecutionEvent>();
        await foreach (var item in runtime.ExecuteEventsAsync(
            new AgentExecutionRequest("stream", Execution: new AgentExecutionOptions { Streaming = RuntimeStreamingMode.Enabled })))
            events.Add(item);

        Assert.AreEqual("microsoft-agent-framework", runtime.RuntimeType);
        Assert.AreEqual(CapabilitySupport.Native, runtime.Capabilities.Streaming.Support);
        Assert.AreEqual(1, chatClient.StreamingCalls);
        Assert.IsTrue(events.OfType<ExecutionStarted>().Any());
        Assert.AreEqual("OK", string.Concat(events.OfType<ContentDelta>().Select(item => item.Content)));
        Assert.IsTrue(events.OfType<ExecutionCompleted>().Any());
        Assert.AreEqual(0.2f, chatClient.Options?.Temperature);
        Assert.AreEqual(0.8f, chatClient.Options?.TopP);
        Assert.AreEqual(20, chatClient.Options?.TopK);
        Assert.IsNull(chatClient.Options?.ResponseFormat);
        Assert.AreEqual("medium", chatClient.Options?.AdditionalProperties?["reasoning_effort"]);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task AutomaticStreamingUsesNonStreamingChatWhenTheSelectedProviderCannotStream()
    {
        using var chatClient = new RecordingChatClient
        {
            Metadata = new ModelChatClientMetadata(
                "foundry-profile", "foundry-deployment", "microsoft-foundry", "foundry", "Phi-4-reasoning",
                ProviderCapabilities: new AgentRuntimeCapabilities(),
                ModelCapabilities: new AgentRuntimeCapabilities(),
                AdapterCapabilities: new AgentRuntimeCapabilities())
        };
        var runtime = await new AgentFrameworkRuntimeFactory(
            new RecordingResolver(chatClient), NullLoggerFactory.Instance, new GenAiObservabilityOptions { Enabled = false })
            .CreateAsync(Definition(), "revision-1", new AgentRuntimeContext(new EmptyToolCatalog()), default);
        var events = new List<AgentExecutionEvent>();

        await foreach (var item in runtime.ExecuteEventsAsync(new AgentExecutionRequest("hello"))) events.Add(item);

        Assert.AreEqual(0, chatClient.StreamingCalls);
        Assert.AreEqual(1, chatClient.Calls.Count);
        Assert.AreEqual("Phi-4-reasoning", chatClient.Options?.ModelId);
        Assert.AreEqual("OK", events.OfType<ExecutionCompleted>().Single().Result.Output);
        Assert.AreEqual(RuntimeStreamingMode.Disabled, events.OfType<ExecutionCompleted>().Single().Result.EffectiveOptions?.Streaming);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task MafTelemetryIsEmittedWithoutPromptContent()
    {
        const string secretPrompt = "secret-customer-prompt";
        var stopped = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AgentFrameworkRuntimeFactory.TelemetrySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        using var chatClient = new RecordingChatClient
        {
            Metadata = new ModelChatClientMetadata("profile", "deployment", "ollama", "local", "qwen3:1.7b")
        };
        var runtime = await new AgentFrameworkRuntimeFactory(
                new RecordingResolver(chatClient),
                NullLoggerFactory.Instance,
                new GenAiObservabilityOptions())
            .CreateAsync(Definition(), "revision-1", new AgentRuntimeContext(new EmptyToolCatalog()), default);

        _ = await runtime.ExecuteAsync(new AgentExecutionRequest(secretPrompt, "run-telemetry"), default);

        Assert.IsNotEmpty(stopped);
        var emittedData = string.Join(' ', stopped.SelectMany(ActivityData));
        Assert.IsFalse(emittedData.Contains(secretPrompt, StringComparison.Ordinal));
    }

    private static IEnumerable<string> ActivityData(Activity activity) =>
        activity.TagObjects.Select(tag => $"{tag.Key}={tag.Value}")
            .Concat(activity.Events.SelectMany(activityEvent => activityEvent.Tags.Select(tag => $"{tag.Key}={tag.Value}")));

    private sealed class TestTool : IAgentTool
    {
        public string Id => "provider.tool";
        public string Name => "tool";
        public string? Description => "Test tool";
        public string? ProviderId => "provider";
        public string? ExternalId => "external-tool";
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new { type = "object" });
        public JsonElement? OutputSchema => null;
        public bool RequiresApproval => false;
    }

    private sealed class SingleToolCatalog(IAgentTool tool) : IToolCatalog
    {
        public ValueTask<IReadOnlyCollection<IAgentTool>> ResolveAsync(
            IEnumerable<string> toolIds,
            CancellationToken cancellationToken = default)
        {
            CollectionAssert.AreEqual(new[] { tool.Id }, toolIds.ToArray());
            return ValueTask.FromResult<IReadOnlyCollection<IAgentTool>>([tool]);
        }
    }

    private sealed record TestApprovalResponse(IList<ChatMessage> Messages);

    private sealed record TestApprovalEnvelope(ToolApprovalRequestContent Approval) : IExternalRequestEnvelope
    {
        public AIContent GetInnerRequestContent() => Approval;
        public object CreateResponse(IList<ChatMessage> messages) => new TestApprovalResponse(messages);
    }
}
