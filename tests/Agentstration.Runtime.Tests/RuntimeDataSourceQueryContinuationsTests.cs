using System.Text.Json;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Moq;

namespace Agentstration.Runtime.Tests;

[TestClass]
public sealed class RuntimeDataSourceQueryContinuationsTests
{
    [TestMethod]
    public async Task ResumedExecutionReusesTheCursorOnlyForItsOwnerUntilExpiry()
    {
        var clock = new TestClock();
        var states = new Mock<IRuntimeExecutionStateStore>(MockBehavior.Strict);
        RuntimeExecutionState? saved = null;
        states.Setup(store => store.TryCreateAsync(It.IsAny<RuntimeExecutionState>(), default))
            .Callback<RuntimeExecutionState, CancellationToken>((state, _) => saved = state)
            .ReturnsAsync(true);
        states.Setup(store => store.GetExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync((ResourceScopeRef scope, string run, string type, string id, CancellationToken _) =>
                saved?.ScopeRef == scope && saved.RunId == run && saved.RuntimeType == type && saved.StateId == id ? saved : null);
        var first = Request();
        var result = Page(clock.Now.AddMinutes(4));

        JsonElement shortened;
        using (var original = new RuntimeDataSourceQueryContinuations(states.Object, clock))
            shortened = (await original.ShortenAsync(first, result, default))!.Value;

        var handle = shortened.GetProperty("nextCursor").GetString();
        Assert.IsNotNull(handle);
        Assert.AreEqual(24, handle.Length);
        Assert.DoesNotContain("provider-cursor", shortened.GetRawText());
        Assert.AreEqual(first.ExecutionScopeRef, saved?.ScopeRef);
        var continuation = first with
        {
            Arguments = JsonSerializer.SerializeToElement(new { request = new { cursor = handle } }),
            ToolCallId = Guid.NewGuid(),
            TurnAttemptId = Guid.NewGuid()
        };
        using var resumed = new RuntimeDataSourceQueryContinuations(states.Object, clock);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var arguments = await resumed.ResolveAsync(continuation, default);
            Assert.AreEqual("provider-cursor", arguments?.GetProperty("request").GetProperty("cursor").GetString());
        }

        foreach (var other in new[]
        {
            continuation with { ExecutionScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) },
            continuation with { RunId = "other-run" },
            continuation with { PrincipalId = Guid.NewGuid() },
            continuation with { Tool = continuation.Tool with { Id = "other-tool" } }
        })
            await AssertUnavailableAsync(resumed, other);

        clock.Now = clock.Now.AddMinutes(4);
        await AssertUnavailableAsync(resumed, continuation);
    }

    [TestMethod]
    public async Task TransientExecutionKeepsItsCursorOnlyInTheCurrentCore()
    {
        var clock = new TestClock();
        var states = new Mock<IRuntimeExecutionStateStore>(MockBehavior.Strict);
        var request = Request() with { TransientPayloads = true };
        using var original = new RuntimeDataSourceQueryContinuations(states.Object, clock);
        var shortened = (await original.ShortenAsync(request, Page(clock.Now.AddMinutes(4)), default))!.Value;
        var continuation = request with
        {
            Arguments = JsonSerializer.SerializeToElement(new { request = new { cursor = shortened.GetProperty("nextCursor").GetString() } })
        };
        Assert.AreEqual("provider-cursor", (await original.ResolveAsync(continuation, default))?
            .GetProperty("request").GetProperty("cursor").GetString());
        using var restarted = new RuntimeDataSourceQueryContinuations(states.Object, clock);
        await AssertUnavailableAsync(restarted, continuation);
        states.VerifyNoOtherCalls();
    }

    private static async Task AssertUnavailableAsync(RuntimeDataSourceQueryContinuations continuations, RuntimeGovernedToolRequest request)
    {
        var error = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => continuations.ResolveAsync(request, default));
        Assert.AreEqual("data_source_query_cursor_unavailable", error.Code);
    }

    private static JsonElement Page(DateTimeOffset expiresAt) =>
        JsonSerializer.SerializeToElement(new { result = new { cursorExpiresAt = expiresAt }, nextCursor = "provider-cursor" });

    private static RuntimeGovernedToolRequest Request()
    {
        var agent = new RuntimeExecutionAgentMaterial("material", "worker-agent", Guid.NewGuid(), "agent", 1,
            "revision", "digest", "handler", "Agent", "", "", "model", ResourceNamespace.Default, []);
        var tool = new RuntimeExecutionToolMaterial("bound-query", ResourceNamespace.Default, "query", null,
            JsonSerializer.SerializeToElement(new { type = "object" }), null, false, "provider", ResourceNamespace.Default, "query");
        return new(agent, tool, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new WorkspaceId(Guid.NewGuid()), Guid.NewGuid(), "run", null, null);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
