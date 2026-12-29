using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Runtime.Worker.MicrosoftAgentFramework;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.Tests;

public sealed partial class AwpAssignmentExecutorTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static FlowVersion Version(string name, FlowGraphDefinition graph, DateTimeOffset publishedAt) =>
        new(ResourceScopeRef.Workspace(Guid.NewGuid()), new FlowId(name, ResourceNamespace.Default), "1.0", null,
            new DirectFlowDefinition(new(FlowTargetKind.Agent, "unused")),
            new Dictionary<string, string>(), publishedAt, graph, $"sha256:{name}");

    internal static readonly DateTimeOffset TestNow = DateTimeOffset.Parse("2026-10-10T08:00:00Z",
        System.Globalization.CultureInfo.InvariantCulture);

    internal static async Task<(AwpAssignmentExecutionResult Result, GraphHandler Handler)> ExecuteGraphAsync(
        FlowGraphDefinition graph,
        JsonElement input,
        GraphHandler? configuredHandler = null,
        string runId = "flowrun-root",
        string? rootRunId = null,
        string? parentRunId = null,
        string? correlationId = null,
        AwpExecutionAgentMaterial? agentMaterial = null,
        bool directAgent = false,
        IReadOnlyList<FlowStepRun>? completedSteps = null,
        IReadOnlyList<string>? stepsWithRequiredTools = null,
        CancellationToken cancellationToken = default)
    {
        using var credential = new AwpClientCredential(Guid.NewGuid(), Guid.NewGuid(), "test-instance",
            System.Text.Encoding.UTF8.GetBytes("test-worker-secret-material-at-least-32-bytes"));
        var handler = configuredHandler ?? new GraphHandler(TestNow);
        var clock = new WorkerClock();
        using var client = new AwpClient(new Uri("https://authority.test"), credential,
            new(Guid.NewGuid()), clock, 0, handler);
        var assignment = new AwpRunAssignment(new(Guid.NewGuid()), new(Guid.NewGuid()),
            new(Guid.NewGuid(), Guid.NewGuid().ToString("D")), directAgent
                ? new AwpDirectAgentRunTarget(runId) : new AwpRootFlowRunTarget(rootRunId ?? runId),
            new(AwpRuntimeKinds.MicrosoftAgentFramework, "1.0", "1.0"),
            new("material-1", "1.0", "sha256:material"),
            new("ownership", 1, TestNow.AddMinutes(5), 15));
        var session = new AwpAssignmentSession(client, assignment, TestNow, clock,
            TimeSpan.FromSeconds(5));
        var executor = new AwpAssignmentExecutor(NullLoggerFactory.Instance,
            NullLogger<AwpAssignmentExecutor>.Instance);
        var definition = Version("root", graph, TestNow);
        AwpExecutionMaterial material = new AwpRootFlowExecutionMaterial("material-1", "1.0", "sha256:material",
            runId, "root", "default", "1.0", "sha256:root", input,
            JsonSerializer.SerializeToElement(definition, JsonOptions), [agentMaterial ?? AgentMaterial()], Guid.NewGuid(),
            RootFlowRunId: rootRunId ?? runId, ParentFlowRunId: parentRunId,
            CorrelationId: correlationId)
        {
            CompletedGraphSteps = completedSteps is null ? null : JsonSerializer.SerializeToElement(completedSteps, JsonOptions),
            StepsWithRequiredTools = stepsWithRequiredTools
        };
        if (directAgent)
            material = new AwpDirectAgentExecutionMaterial("material-1", "1.0", "sha256:material", runId,
                [new("user", "Answer the request.")], null, new(90, "disabled", null, new Dictionary<string, JsonElement>()),
                agentMaterial ?? AgentMaterial())
            { DeferredToolIds = agentMaterial?.DeferredToolIds ?? [] };

        return (await executor.ExecuteAsync(session, material, cancellationToken), handler);
    }

    internal static AwpExecutionAgentMaterial AgentMaterial() => new(
        "agent-material", "agent", Guid.NewGuid(), "echo-agent", 1, "revision", "sha256:agent",
        "prompt-agent", "Echo agent", "Echo agent", "Return an answer.", "default-reasoning", "default", []);

    private static AwpExecutionToolMaterial ToolMaterial(string name) => new(
        $"tool-{name}", "default", name, $"Invoke {name}.",
        JsonSerializer.SerializeToElement(new { type = "object" }), null, false);

    private sealed class WorkerClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => TestNow;
    }

    internal sealed class GraphHandler(DateTimeOffset now) : HttpMessageHandler
    {
        private readonly object protocolGate = new();
        public List<AwpExecutionEvent> Events { get; } = [];
        public List<AwpCreateChildFlowRequest> ChildRequests { get; } = [];
        public List<AwpCloseProcessRequest> CloseProcessRequests { get; } = [];
        public Func<AwpCreateChildFlowRequest, AwpChildFlowResponse?>? ChildReplay { get; init; }
        public List<AwpProcessArtifactRequest> ArtifactProcessingRequests { get; } = [];
        public List<AwpCleanupFlowArtifactRequest> CleanupRequests { get; } = [];
        public List<AwpInvokeModelRequest> ModelRequests { get; } = [];
        public Func<AwpReviewRequiredToolsRequest, AwpReviewRequiredToolsResponse>? ReviewRequiredTools { get; init; }
        public Func<AwpInvokeModelRequest, IReadOnlyList<AwpModelContent>>? ModelResponseFactory { get; init; }
        public Func<AwpInvokeToolRequest, JsonElement>? AgentToolResultFactory { get; init; }
        public string ModelFinishReason { get; init; } = "stop";
        public List<AwpInvokeFlowToolRequest> FlowToolRequests { get; } = [];
        public List<AwpStoreCheckpointRequest> CheckpointRequests { get; } = [];
        public List<AwpOpenStepExecutionRequest> StepRequests { get; } = [];
        public List<AwpOpenTurnRequest> TurnRequests { get; } = [];
        public int FlowToolInvocationCount { get; private set; }
        public AwpCaptureFlowArtifactRequest? CaptureRequest { get; private set; }
        public string? ChildOutputName { get; init; }
        public string ChildOutcome { get; init; } = "success";
        public JsonElement? ChildOutput { get; init; }
        public Func<AwpCreateChildFlowRequest, JsonElement>? ChildOutputFactory { get; init; }
        public FlowGraphDefinition? ChildGraph { get; init; }
        public FlowDefinition? ChildDefinition { get; init; }
        public IReadOnlyList<AwpExecutionAgentMaterial> ChildAgents { get; init; } = [];
        public TimeSpan ChildOrchestrationTimeout { get; init; }
        public string? ChildCorrelationId { get; init; }
        public Action? OnChildCreated { get; init; }
        public string ModelOutput { get; init; } = "agent-result";
        public string? ModelFailureMessage { get; init; }
        public string? FlowToolFailureCode { get; init; }
        public string? FlowToolFailureMessage { get; init; }
        public bool StallModel { get; init; }
        public Func<AwpOpenStepExecutionRequest, CancellationToken, Task<AwpOpenStepExecutionResponse>>? OpenRuntimeStepAsync { get; init; }
        public Func<AwpOpenTurnRequest, CancellationToken, Task<AwpOpenTurnResponse?>>? OpenRuntimeTurnAsync { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            if (StallModel && path is AwpProtocol.InvokeModelPath
                or AwpProtocol.StreamModelPath)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            using var document = JsonDocument.Parse(bytes);
            var messageId = document.RootElement.GetProperty("messageId").GetGuid();
            if (path == AwpProtocol.StreamModelPath)
                return StreamModel(bytes, messageId);
            if (path == AwpProtocol.InvokeFlowToolPath && FlowToolFailureMessage is not null)
                return new(HttpStatusCode.UnprocessableEntity)
                {
                    Content = JsonContent.Create(new
                    {
                        title = FlowToolFailureMessage,
                        code = FlowToolFailureCode ?? "tool_step_failed"
                    })
                };
            object payload;
            if (path == AwpProtocol.OpenStepExecutionPath && OpenRuntimeStepAsync is not null)
                payload = await OpenRuntimeStepAsync(Payload<AwpOpenStepExecutionRequest>(bytes), cancellationToken);
            else if (path == AwpProtocol.OpenTurnPath && OpenRuntimeTurnAsync is not null)
            {
                var response = await OpenRuntimeTurnAsync(Payload<AwpOpenTurnRequest>(bytes), cancellationToken);
                if (response is null)
                    return new(HttpStatusCode.Conflict)
                    {
                        Content = JsonContent.Create(new { code = AwpProtocol.ExecutionSuspendedCode, title = "Required context is pending." })
                    };
                payload = response;
            }
            else lock (protocolGate) payload = path switch
            {
                AwpProtocol.OpenStepExecutionPath => OpenStep(bytes),
                AwpProtocol.OpenTurnPath => OpenTurn(bytes),
                AwpProtocol.AppendEventsPath => AppendEvents(bytes),
                AwpProtocol.StoreCheckpointPath => StoreCheckpoint(bytes),
                AwpProtocol.GetCheckpointPath => GetCheckpoint(bytes),
                AwpProtocol.InvokeModelPath => InvokeModel(bytes),
                AwpProtocol.ReviewRequiredToolsPath => ReviewRequiredTools!(Payload<AwpReviewRequiredToolsRequest>(bytes)),
                AwpProtocol.InvokeToolPath => new AwpInvokeToolResponse(now,
                    AgentToolResultFactory!(Payload<AwpInvokeToolRequest>(bytes))),
                AwpProtocol.InvokeFlowToolPath => InvokeFlowTool(bytes),
                AwpProtocol.ProcessArtifactPath => ProcessArtifact(bytes),
                AwpProtocol.CaptureFlowArtifactPath => Capture(bytes),
                AwpProtocol.CleanupFlowArtifactPath => Cleanup(bytes),
                AwpProtocol.CreateChildFlowPath => CreateChild(bytes),
                AwpProtocol.CloseProcessPath => CloseProcess(bytes),
                _ => throw new AssertFailedException($"Unexpected AWP request '{path}'.")
            };
            var responseType = typeof(AwpEnvelope<>).MakeGenericType(payload.GetType());
            var envelope = Activator.CreateInstance(responseType, AwpProtocol.Version, messageId, now, payload)!;
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(envelope, responseType, options: AwpProtocol.JsonOptions)
            };
        }

        private AwpOpenStepExecutionResponse OpenStep(byte[] bytes)
        {
            var request = Payload<AwpOpenStepExecutionRequest>(bytes);
            StepRequests.Add(request);
            var position = request.StepDefinitionId is "lookup" or "repeat" ? 0 : 1;
            var type = request.StepDefinitionId switch
            {
                "lookup" => "toolRoute",
                "repeat" => "repeat",
                _ => "output"
            };
            return new(now, new(request.FlowRunId, request.FlowVersion, request.FlowDefinitionHash,
                request.StepDefinitionId, request.StepDefinitionId, type, position, new(Guid.NewGuid())));
        }

        private AwpAppendEventsResponse AppendEvents(byte[] bytes)
        {
            var request = Payload<AwpAppendEventsRequest>(bytes);
            Events.AddRange(request.Events);
            return new(now, request.Events[^1].AttemptEventSequence, []);
        }

        private AwpCheckpointResponse StoreCheckpoint(byte[] bytes)
        {
            var request = Payload<AwpStoreCheckpointRequest>(bytes);
            CheckpointRequests.Add(request);
            return new(now, request.CheckpointId, request.SchemaVersion, request.CompatibilityKey,
                request.Payload, now);
        }

        private AwpCheckpointResponse GetCheckpoint(byte[] bytes)
        {
            var id = Payload<AwpGetCheckpointRequest>(bytes).CheckpointId;
            var saved = CheckpointRequests.Single(request => request.CheckpointId == id);
            return new(now, id, saved.SchemaVersion, saved.CompatibilityKey, saved.Payload, now);
        }

        private AwpOpenTurnResponse OpenTurn(byte[] bytes)
        {
            var request = Payload<AwpOpenTurnRequest>(bytes);
            TurnRequests.Add(request);
            return new(now, new(new(Guid.NewGuid()), new(new(Guid.NewGuid()), 1), request.ParticipantId));
        }

        private AwpInvokeModelResponse InvokeModel(byte[] bytes)
        {
            if (ModelFailureMessage is not null) throw new InvalidOperationException(ModelFailureMessage);
            var request = Payload<AwpInvokeModelRequest>(bytes);
            ModelRequests.Add(request);
            var contents = ModelResponseFactory?.Invoke(request) ?? [new AwpModelTextContent(ModelOutput)];
            return new(now, contents, "deterministic", contents.OfType<AwpModelToolCallContent>().Any() ? "tool_calls" : ModelFinishReason, 12, 4,
                "Deterministic", 16);
        }

        private HttpResponseMessage StreamModel(byte[] bytes, Guid messageId)
        {
            var request = Payload<AwpInvokeModelRequest>(bytes);
            ModelRequests.Add(request);
            var streamId = Guid.NewGuid();
            var midpoint = Math.Max(1, ModelOutput.Length / 2);
            var events = new List<AwpModelStreamEvent>
            {
                new AwpModelStreamStarted(streamId, 0, now)
            };
            if (ModelFailureMessage is not null)
            {
                events.Add(new AwpModelStreamFailed(streamId, 1, now, "model_failure", ModelFailureMessage));
            }
            else
            {
                events.Add(new AwpModelTextDelta(streamId, 1, now, ModelOutput[..midpoint],
                    "deterministic", "Deterministic"));
                if (midpoint < ModelOutput.Length)
                    events.Add(new AwpModelTextDelta(streamId, events.Count, now, ModelOutput[midpoint..],
                        "deterministic", "Deterministic"));
                events.Add(new AwpModelUsage(streamId, events.Count, now, 12, 4, 16));
                events.Add(new AwpModelStreamCompleted(streamId, events.Count, now,
                    "deterministic", "Deterministic", "stop"));
            }

            var frames = string.Concat(events.Select(streamEvent =>
                $"data: {JsonSerializer.Serialize(new AwpEnvelope<AwpModelStreamEvent>(
                    AwpProtocol.Version, messageId, now, streamEvent), AwpProtocol.JsonOptions)}\n\n"));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(frames, System.Text.Encoding.UTF8, "text/event-stream")
            };
        }

        private AwpCaptureFlowArtifactResponse Capture(byte[] bytes)
        {
            CaptureRequest = Payload<AwpCaptureFlowArtifactRequest>(bytes);
            return new(now, new("artifact-1", "result.json", "application/json"));
        }

        private AwpInvokeFlowToolResponse InvokeFlowTool(byte[] bytes)
        {
            FlowToolRequests.Add(Payload<AwpInvokeFlowToolRequest>(bytes));
            FlowToolInvocationCount++;
            return new(now, JsonSerializer.SerializeToElement(new { answer = "found" }),
                "knowledge-search", "default", Guid.NewGuid(), 3,
                "builtin", "default", "Internal", "knowledge.search",
                new("knowledge", "default", "1.0", "search", "default"));
        }

        private AwpCleanupFlowArtifactResponse Cleanup(byte[] bytes)
        {
            CleanupRequests.Add(Payload<AwpCleanupFlowArtifactRequest>(bytes));
            return new(now);
        }

        private AwpProcessArtifactResponse ProcessArtifact(byte[] bytes)
        {
            var request = Payload<AwpProcessArtifactRequest>(bytes);
            ArtifactProcessingRequests.Add(request);
            return new(now, request.Action == "open"
                ? JsonSerializer.SerializeToElement(new
                {
                    artifact = new { artifactId = request.Arguments.GetProperty("artifactId").GetString() },
                    content = "source-" + request.Index,
                    inputAccess = new { reference = "bound-input" },
                    outputAccess = new { reference = "bound-output" }
                })
                : JsonSerializer.SerializeToElement(new { artifactId = "output-" + request.Index, kind = "durable", disposition = "publishable" }));
        }

        private AwpCloseProcessResponse CloseProcess(byte[] bytes)
        {
            CloseProcessRequests.Add(Payload<AwpCloseProcessRequest>(bytes));
            return new(now);
        }

        private AwpChildFlowResponse CreateChild(byte[] bytes)
        {
            var request = Payload<AwpCreateChildFlowRequest>(bytes);
            ChildRequests.Add(request);
            if (ChildReplay?.Invoke(request) is { } replay) return replay;
            var runId = $"flowrun-child-{request.Iteration}";
            var graph = ChildGraph ?? new FlowGraphDefinition
            {
                EntryStep = "completed",
                Steps =
                [
                    new OutputFlowStepDefinition
                    {
                        Name = "completed",
                        Outcome = ChildOutcome == "error" ? FlowOutputOutcome.Error : FlowOutputOutcome.Success,
                        Code = ChildOutcome == "error" ? "child_failed" : null,
                        Message = ChildOutcome == "error" ? "The child failed." : null,
                        OutputMapping = ChildOutputFactory?.Invoke(request) ?? ChildOutput
                            ?? JsonSerializer.SerializeToElement("${input}")
                    }
                ]
            };
            if (ChildOutputName is not null)
                graph = graph with
                {
                    EntryStep = ChildOutputName,
                    Steps =
                    [
                        new OutputFlowStepDefinition
                        {
                            Name = ChildOutputName,
                            Outcome = ChildOutcome == "error" ? FlowOutputOutcome.Error : FlowOutputOutcome.Success,
                            Code = ChildOutcome == "error" ? "child_failed" : null,
                            Message = ChildOutcome == "error" ? "The child failed." : null,
                            OutputMapping = ChildOutputFactory?.Invoke(request) ?? ChildOutput
                                ?? JsonSerializer.SerializeToElement("${input}")
                        }
                    ]
                };
            var definition = ChildDefinition is null
                ? Version("child", graph, now)
                : new FlowVersion(ResourceScopeRef.Workspace(Guid.NewGuid()),
                    new FlowId("child", ResourceNamespace.Default), "1.0", null, ChildDefinition,
                    new Dictionary<string, string>(), now, null, "sha256:child");
            var material = new AwpRootFlowExecutionMaterial($"material-{runId}", "1.0", "sha256:material",
                runId, "child", "default", "1.0", "sha256:child", request.Input,
                JsonSerializer.SerializeToElement(definition, JsonOptions), ChildAgents, Guid.NewGuid(),
                RootFlowRunId: "flowrun-root", ParentFlowRunId: "flowrun-root",
                CorrelationId: ChildCorrelationId,
                OrchestrationTimeoutMilliseconds: checked((int)ChildOrchestrationTimeout.TotalMilliseconds));
            OnChildCreated?.Invoke();
            return new(now, runId, "Pending", null, material);
        }

        private static T Payload<T>(byte[] bytes) where T : class =>
            JsonSerializer.Deserialize<AwpEnvelope<T>>(bytes, AwpProtocol.JsonOptions)!.Payload;
    }
}
