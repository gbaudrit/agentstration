using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Infrastructure.Flows;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed partial class ToolExecutionLifecycleTests
{
    [TestMethod]
    public async Task DependencyInjectionComposesLocallyRegisteredHooks()
    {
        var hookCalls = 0;
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IToolInvoker>(new DelegateInvoker((_, _) => ValueTask.FromResult<JsonElement?>(null)));
        services.AddSingleton<IToolExecutionHook>(new DelegateHook(
            "local-hook",
            0,
            (_, _) =>
            {
                hookCalls++;
                return ValueTask.FromResult(ToolExecutionHookDecision.Allowed);
            },
            null));
        services.AddSingleton<IToolExecutionPipeline, ToolExecutionPipeline>();
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<IToolExecutionPipeline>().ExecuteAsync(Context(), default);

        Assert.AreEqual(1, hookCalls);
    }

    [TestMethod]
    public async Task FlowProjectionUsesTheSamePipelineAndOmitsArgumentsAndResults()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agentstration-tool-flow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(TimeProvider.System);
            services.AddSqliteFlowStorage($"Data Source={Path.Combine(directory, "flow.db")}");
            await using var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IFlowRepository>();
            await repository.InitializeAsync(default);
            await repository.CreateRunAsync(FlowRun(), default);
            var published = new RecordingFlowRunEventSink();
            var pipeline = new ToolExecutionPipeline(
                new DelegateInvoker((_, _) => ValueTask.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { secret = "result" }))),
                [new FlowToolExecutionEventSink(repository, published)],
                new AdvancingTimeProvider());

            await pipeline.ExecuteAsync(Context() with { OwnerKind = ToolExecutionOwnerKind.FlowRun, FlowStepId = "notify" }, default);

            var events = await repository.ListRunEventsAsync(Workspace, "run-1", 0, default);
            Assert.HasCount(3, events);
            Assert.AreEqual(FlowRunEventType.ToolCallStarted, events[0].Type);
            Assert.AreEqual("notify", events[0].StepId);
            Assert.AreEqual(FlowRunEventType.ToolCallGovernanceEvaluated, events[1].Type);
            Assert.AreEqual(FlowRunEventType.ToolCallCompleted, events[2].Type);
            Assert.HasCount(3, published.Events);
            var payload = events[1].Payload?.GetRawText();
            Assert.IsNotNull(payload);
            Assert.DoesNotContain("argument", payload, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("result", payload, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("logical-call", payload, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task FlowProjectionRetainsArgumentsWhenExplicitlyEnabled()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agentstration-tool-flow-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(TimeProvider.System);
            services.AddSqliteFlowStorage($"Data Source={Path.Combine(directory, "flow.db")}");
            await using var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IFlowRepository>();
            await repository.InitializeAsync(default);
            await repository.CreateRunAsync(FlowRun(), default);
            var pipeline = new ToolExecutionPipeline(
                new DelegateInvoker((_, _) => ValueTask.FromResult<JsonElement?>(null)),
                [new FlowToolExecutionEventSink(
                    repository,
                    new RecordingFlowRunEventSink(),
                    new ToolExecutionCaptureOptions { PersistArguments = true })],
                new AdvancingTimeProvider());

            await pipeline.ExecuteAsync(Context() with { OwnerKind = ToolExecutionOwnerKind.FlowRun }, default);

            var events = await repository.ListRunEventsAsync(Workspace, "run-1", 0, default);
            var arguments = events[1].Payload?.GetProperty("Arguments").GetString();
            Assert.AreEqual("{\"secret\":\"argument\"}", arguments);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static FlowRun FlowRun()
    {
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent"));
        var version = new FlowVersion(
            ResourceScopeRef.Workspace(Workspace.Value),
            new FlowId("flow"),
            "1.0.0",
            null,
            definition,
            new Dictionary<string, string>(),
            new DateTimeOffset(2026, 8, 18, 10, 0, 0, TimeSpan.Zero));
        return new FlowRun
        {
            WorkspaceId = Workspace,
            Id = "run-1",
            FlowId = version.FlowId,
            FlowVersion = version.Version,
            Trigger = FlowRunTrigger.Manual,
            Scope = new FlowRunScope(Guid.NewGuid(), Workspace, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { prompt = "test" }),
            CreatedAt = version.PublishedAt,
            DefinitionSnapshot = version
        };
    }

    private sealed class RecordingFlowRunEventSink : IFlowRunEventSink
    {
        public List<FlowRunEvent> Events { get; } = [];

        public Task PublishAsync(FlowRunEvent runEvent, CancellationToken cancellationToken)
        {
            Events.Add(runEvent);
            return Task.CompletedTask;
        }
    }
}
