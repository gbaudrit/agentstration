using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Local;
using Agentstration.Runtime.MicrosoftAgentFramework;
using Agentstration.Runtime.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed partial class AgentFrameworkRuntimeFactoryTests
{
    [TestMethod]
    public async Task MafApprovalRequestResumesFromSqliteAfterCompleteReconstruction()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agentstration-maf-resume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "runtime.db");
        try
        {
            static ServiceProvider StateProvider(string path)
            {
                var services = new ServiceCollection();
                services.AddSingleton(TimeProvider.System);
                services.AddSqliteRuntimeRuns($"Data Source={path};Pooling=False");
                return services.BuildServiceProvider();
            }

            var definition = new OrchestrationFlowDefinition(
                [new FlowTargetReference(FlowTargetKind.Agent, "agent-1")],
                new SequentialOrchestrationPattern());
            var initialEvents = new List<FlowExecutionEvent>();
            var agentResolver = new RecordingAgentResolver();
            FlowExternalInputRequested suspended;
            IReadOnlyList<RuntimeExecutionBinding> bindings;

            await using (var firstProvider = StateProvider(databasePath))
            {
                await firstProvider.GetRequiredService<IRuntimeRunStore>().InitializeAsync(default);
                using var requestingClient = new RecordingChatClient
                {
                    ResponseFactory = (_, _, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [
                        new ToolApprovalRequestContent(
                            "approval-1",
                            new FunctionCallContent("call-1", "delete_record", new Dictionary<string, object?>()))
                    ]))
                };
                var factory = new AgentFrameworkRuntimeFactory(
                    new RecordingResolver(requestingClient), NullLoggerFactory.Instance, new GenAiObservabilityOptions());
                var executionStateStore = firstProvider.GetRequiredService<IRuntimeExecutionStateStore>();
                var firstEngine = new AgentFrameworkFlowOrchestrationEngine(
                    agentResolver, new EmptyToolCatalog(), factory,
                    new DelayedRuntimeExecutionStateStore(executionStateStore, TimeSpan.FromMilliseconds(1250)));

                await foreach (var item in firstEngine.ExecuteAsync(new FlowOrchestrationExecutionRequest(
                    TestWorkspaceId, "run-maf-resume", definition, JsonSerializer.SerializeToElement(new { prompt = "Delete it" }), "correlation-1")))
                    initialEvents.Add(item);
                suspended = initialEvents.OfType<FlowExternalInputRequested>().Single();
                bindings = initialEvents.OfType<FlowRuntimeBindingsResolved>().Single().Bindings;
                Assert.AreEqual(InputRequestType.Confirmation, suspended.Type);
                Assert.IsNotNull(await executionStateStore.GetAsync(
                    TestWorkspaceId, "run-maf-resume", suspended.RuntimeState.RuntimeType, suspended.RuntimeState.StateId, default));
            }

            await using (var secondProvider = StateProvider(databasePath))
            {
                await secondProvider.GetRequiredService<IRuntimeRunStore>().InitializeAsync(default);
                using var resumedClient = new RecordingChatClient
                {
                    ResponseFactory = (_, _, _) =>
                        new ChatResponse(new ChatMessage(ChatRole.Assistant, "APPROVED_OK"))
                };
                var factory = new AgentFrameworkRuntimeFactory(
                    new RecordingResolver(resumedClient), NullLoggerFactory.Instance, new GenAiObservabilityOptions());
                var resumedEngine = new AgentFrameworkFlowOrchestrationEngine(
                    agentResolver, new EmptyToolCatalog(), factory,
                    secondProvider.GetRequiredService<IRuntimeExecutionStateStore>());
                var answer = new InputRequest
                {
                    ScopeRef = ResourceScopeRef.Workspace(TestWorkspaceId.Value),
                    Id = "input-1",
                    RunId = "run-maf-resume",
                    RuntimeRequestId = suspended.RuntimeRequestId,
                    Prompt = suspended.Prompt,
                    Type = InputRequestType.Confirmation,
                    CreatedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                    Status = InputRequestStatus.Answered,
                    Response = new(DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(true), "principal-1")
                };
                var resumedEvents = new List<FlowExecutionEvent>();
                await foreach (var item in resumedEngine.ExecuteAsync(new FlowOrchestrationExecutionRequest(
                    TestWorkspaceId, "run-maf-resume", definition, JsonSerializer.SerializeToElement(new { prompt = "Delete it" }),
                    "correlation-1", bindings, suspended.RuntimeState, answer)))
                    resumedEvents.Add(item);

                Assert.AreEqual("APPROVED_OK", resumedEvents.OfType<FlowExecutionCompleted>().Single().Result.FinalOutput.GetString());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task ApprovalRequiredAiFunctionProducesARealMafExternalRequest()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var directory = Path.Combine(Path.GetTempPath(), $"agentstration-maf-approval-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(TimeProvider.System);
            services.AddSqliteRuntimeRuns($"Data Source={Path.Combine(directory, "runtime.db")};Pooling=False");
            await using var provider = services.BuildServiceProvider();
            var states = provider.GetRequiredService<IRuntimeExecutionStateStore>();
            await provider.GetRequiredService<IRuntimeRunStore>().InitializeAsync(default);
            using var chatClient = new RecordingChatClient
            {
                ResponseFactory = (call, _, options) =>
                {
                    if (call > 1) return new ChatResponse(new ChatMessage(ChatRole.Assistant, "APPROVED_OK"));
                    var tool = options?.Tools?.Single(value => value.Name == ApprovalTool.ToolName)
                        ?? throw new InvalidOperationException("The governed tool was not exposed to the Agent.");
                    Assert.IsInstanceOfType<ApprovalRequiredAIFunction>(tool);
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [
                        new FunctionCallContent(
                            "hash-call-1",
                            tool.Name,
                            new Dictionary<string, object?> { ["text"] = "durable approval" })
                    ]));
                }
            };
            var factory = new AgentFrameworkRuntimeFactory(
                new RecordingResolver(chatClient),
                NullLoggerFactory.Instance,
                new GenAiObservabilityOptions());
            var pipeline = new RecordingToolExecutionPipeline();
            var engine = new AgentFrameworkFlowOrchestrationEngine(
                new RecordingAgentResolver([ApprovalTool.ResourceId]),
                new ApprovalToolCatalog(),
                factory,
                new DelayedRuntimeExecutionStateStore(states, TimeSpan.FromMilliseconds(150)),
                configuredToolExecution: pipeline);
            var events = new List<FlowExecutionEvent>();

            await foreach (var item in engine.ExecuteAsync(new FlowOrchestrationExecutionRequest(
                TestWorkspaceId,
                "run-real-approval",
                new OrchestrationFlowDefinition(
                    [new FlowTargetReference(FlowTargetKind.Agent, "approval-agent")],
                    new SequentialOrchestrationPattern()),
                JsonSerializer.SerializeToElement(new { payload = "durable approval" }),
                "correlation-real-approval"), limit.Token))
            {
                events.Add(item);
            }

            var requested = events.OfType<FlowExternalInputRequested>().Single();
            Assert.AreEqual(InputRequestType.Confirmation, requested.Type);
            var suspended = await states.GetAsync(TestWorkspaceId, "run-real-approval", requested.RuntimeState.RuntimeType,
                requested.RuntimeState.StateId, limit.Token);
            Assert.IsNotNull(suspended);
            StringAssert.Contains(suspended.Payload.GetRawText(), requested.RuntimeRequestId);

            var bindings = events.OfType<FlowRuntimeBindingsResolved>().Single().Bindings;
            var replay = new List<FlowExecutionEvent>();
            await foreach (var item in engine.ExecuteAsync(new FlowOrchestrationExecutionRequest(
                TestWorkspaceId, "run-real-approval",
                new OrchestrationFlowDefinition([new FlowTargetReference(FlowTargetKind.Agent, "approval-agent")],
                    new SequentialOrchestrationPattern()),
                JsonSerializer.SerializeToElement(new { payload = "durable approval" }), "correlation-real-approval",
                bindings, requested.RuntimeState), limit.Token))
                replay.Add(item);
            var repeated = replay.OfType<FlowExternalInputRequested>().Single();
            Assert.AreEqual(requested.RuntimeRequestId, repeated.RuntimeRequestId);
            Assert.AreEqual(requested.RuntimeState, repeated.RuntimeState);
            Assert.IsEmpty(pipeline.Contexts);

            var answer = new InputRequest
            {
                ScopeRef = ResourceScopeRef.Workspace(TestWorkspaceId.Value),
                Id = "input-real-approval",
                RunId = "run-real-approval",
                RuntimeRequestId = requested.RuntimeRequestId,
                Prompt = requested.Prompt,
                Type = InputRequestType.Confirmation,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                Status = InputRequestStatus.Answered,
                Response = new(DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(true), "principal-1")
            };
            var resumed = new List<FlowExecutionEvent>();
            var scope = new FlowRunScope(
                Guid.Parse("11111111-1111-1111-1111-111111111111"),
                TestWorkspaceId,
                Guid.Parse("33333333-3333-3333-3333-333333333333"));
            await foreach (var item in engine.ExecuteAsync(new FlowOrchestrationExecutionRequest(
                TestWorkspaceId,
                "run-real-approval",
                new OrchestrationFlowDefinition(
                    [new FlowTargetReference(FlowTargetKind.Agent, "approval-agent")],
                    new SequentialOrchestrationPattern()),
                JsonSerializer.SerializeToElement(new { payload = "durable approval" }),
                "correlation-real-approval",
                bindings,
                requested.RuntimeState,
                answer,
                scope), limit.Token))
                resumed.Add(item);

            var invocation = pipeline.Contexts.Single();
            StringAssert.StartsWith(invocation.ToolCallId, "tool-");
            Assert.AreEqual(TestWorkspaceId, invocation.WorkspaceId);
            Assert.AreEqual(scope.TenantId, invocation.TenantId);
            Assert.AreEqual(scope.PrincipalId, invocation.PrincipalId);
            Assert.AreEqual("run-real-approval", invocation.RunId);
            Assert.AreEqual("correlation-real-approval", invocation.CorrelationId);
            Assert.AreEqual("APPROVED_OK", resumed.OfType<FlowExecutionCompleted>().Single().Result.FinalOutput.GetString());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ApprovalToolCatalog : IToolCatalog
    {
        public ValueTask<IReadOnlyCollection<IAgentTool>> ResolveAsync(
            IEnumerable<string> toolIds,
            CancellationToken cancellationToken = default)
        {
            CollectionAssert.AreEqual(new[] { ApprovalTool.ResourceId }, toolIds.ToArray());
            return ValueTask.FromResult<IReadOnlyCollection<IAgentTool>>([new ApprovalTool()]);
        }
    }

    private sealed class ApprovalTool : IAgentTool
    {
        public const string ResourceId = "utilities.hash.compute";
        public const string ToolName = "hash_compute";

        public string Id => ResourceId;
        public string Name => ToolName;
        public string? Description => "Compute SHA-256 after approval.";
        public string? ProviderId => "utilities";
        public string? ExternalId => ToolName;
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { text = new { type = "string" } },
            required = new[] { "text" }
        });
        public JsonElement? OutputSchema => null;
        public bool RequiresApproval => true;
    }

    private sealed class DelayedRuntimeExecutionStateStore(
        IRuntimeExecutionStateStore inner,
        TimeSpan storeDelay) : IRuntimeExecutionStateStore
    {
        public async Task StoreAsync(RuntimeExecutionState state, CancellationToken cancellationToken)
        {
            await Task.Delay(storeDelay, cancellationToken);
            await inner.StoreAsync(state, cancellationToken);
        }

        public Task<RuntimeExecutionState?> GetAsync(
            WorkspaceId workspaceId,
            string runId,
            string runtimeType,
            string stateId,
            CancellationToken cancellationToken) =>
            inner.GetAsync(workspaceId, runId, runtimeType, stateId, cancellationToken);

        public Task<IReadOnlyList<RuntimeExecutionState>> ListAsync(
            WorkspaceId workspaceId,
            string runId,
            string runtimeType,
            string? parentStateId,
            CancellationToken cancellationToken) =>
            inner.ListAsync(workspaceId, runId, runtimeType, parentStateId, cancellationToken);

        public Task DeleteAsync(
            WorkspaceId workspaceId,
            string runId,
            string? runtimeType,
            CancellationToken cancellationToken) =>
            inner.DeleteAsync(workspaceId, runId, runtimeType, cancellationToken);
    }
}
