using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Flows;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class GovernedToolExecutionTests
{
    private static readonly JsonElement EmptyArguments = JsonSerializer.SerializeToElement(new { });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GraphStepsRefuseDeferredPublicationsBeforeInvokingTheTool(bool routed)
    {
        var scope = new FlowRunScope(Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid());
        var tool = Tool(scope.ScopeRef, new() { Mode = ToolExecutionMode.Deferred });
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        store.Setup(value => value.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(tool.ScopeRef!.Value, tool.Namespace, tool.Kind, tool.Name), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredResource<ToolResource>(tool, "etag", DateTimeOffset.UnixEpoch));
        var pipeline = new Mock<IToolExecutionPipeline>(MockBehavior.Strict);
        var executor = new ManagedFlowToolExecutor(store.Object, pipeline.Object);
        var reference = new FlowToolReference(tool.Name, ScopeRef: scope.ScopeRef);
        var route = routed ? new ResolvedFlowToolRoute(reference, "tool-set", default, "1.0.0", "capability", "default",
            scope.ScopeRef, tool.Uid, tool.Generation, "provider", default, scope.ScopeRef, Guid.NewGuid(), 1, EmptyArguments, null, false) : null;

        var exception = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => executor.ExecuteAsync(
            new(scope, "run", new("flow"), scope.ScopeRef, "invoke", 1, "correlation", reference, EmptyArguments, route), default));

        Assert.AreEqual("deferred_flow_step_unsupported", exception.Code);
        pipeline.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow(0, 30, 10)]
    [DataRow(15, 30, 5)]
    [DataRow(15, 18, 3)]
    public async Task ImmediateToolCancelsTheProviderWhenItsEffectiveBudgetExpires(int secondsInAdmission, int runSeconds, int effectiveSeconds)
    {
        var clock = new FakeTimeProvider();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var context = new ToolExecutionContext
        {
            ToolCallId = "call",
            InvocationId = "call/attempt",
            ToolId = "tool",
            ToolName = "tool",
            ToolScopeRef = ResourceScopeRef.Instance,
            ToolProviderScopeRef = ResourceScopeRef.Instance,
            TenantId = Guid.NewGuid(),
            WorkspaceId = new(Guid.NewGuid()),
            PrincipalId = Guid.NewGuid(),
            RunDeadline = clock.GetUtcNow().AddSeconds(runSeconds)
        };
        var tool = Tool(ResourceScopeRef.Instance, new()
        {
            AttemptTimeout = TimeSpan.FromSeconds(10),
            TotalTimeout = TimeSpan.FromSeconds(20)
        });
        var provider = new ToolProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolProvider,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "provider" },
            Definition = new() { DisplayName = "Provider", ProviderType = ToolProviderType.Mcp, Mcp = new() { Internal = true } }
        };
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        store.Setup(value => value.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(tool.ScopeRef!.Value, tool.Namespace, tool.Kind, tool.Name), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(secondsInAdmission));
            return new(tool, "etag", clock.GetUtcNow());
        });
        store.Setup(value => value.GetExactAsync<ToolProviderResource>(ScopedResourceAddress.Create(provider.ScopeRef!.Value, provider.Namespace, provider.Kind, provider.Name), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredResource<ToolProviderResource>(provider, "etag", clock.GetUtcNow()));
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var internalTools = new Mock<IToolDefinitionExecutor>(MockBehavior.Strict);
        internalTools.Setup(value => value.ExecuteAsync(It.IsAny<ToolDefinitionInvocation>(), It.IsAny<CancellationToken>()))
            .Returns(async (ToolDefinitionInvocation _, CancellationToken invocationToken) =>
            {
                started.SetResult(invocationToken);
                await Task.Delay(Timeout.InfiniteTimeSpan, invocationToken);
                throw new InvalidOperationException("The Tool must be cancelled by its invocation budget.");
            });
        var adapter = new ToolProviderAdapter(Mock.Of<IAepExtensionRegistrationResolver>(), Mock.Of<IToolProviderEnvironmentResolver>(),
            Mock.Of<IHttpMessageHandlerFactory>(), NullLoggerFactory.Instance);
        var invoker = new McpToolInvoker(store.Object, adapter, internalTools: new(() => internalTools.Object), timeProvider: clock);
        var invoking = invoker.InvokeDetailedAsync(context, limit.Token).AsTask();
        var providerToken = await started.Task.WaitAsync(limit.Token);

        clock.Advance(TimeSpan.FromSeconds(effectiveSeconds) - TimeSpan.FromMilliseconds(1));
        Assert.IsFalse(providerToken.IsCancellationRequested);
        clock.Advance(TimeSpan.FromMilliseconds(1));

        var exception = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => invoking);
        Assert.AreEqual("tool_definition_timed_out", exception.Code);
        Assert.IsTrue(providerToken.IsCancellationRequested);
        Assert.IsFalse(limit.IsCancellationRequested);
        internalTools.Verify(value => value.ExecuteAsync(It.IsAny<ToolDefinitionInvocation>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static ToolResource Tool(ResourceScopeRef scope, ToolExecutionPolicy policy) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.Tool,
        ScopeRef = scope,
        Uid = Guid.NewGuid(),
        Generation = 1,
        Metadata = new() { Name = "tool" },
        Definition = new()
        {
            DisplayName = "Tool",
            Provider = new("provider", scope),
            ExternalId = "tool",
            Execution = policy,
            Discovery = new() { Available = true, FirstSeenAt = DateTimeOffset.UnixEpoch, LastSeenAt = DateTimeOffset.UnixEpoch }
        }
    };
}
