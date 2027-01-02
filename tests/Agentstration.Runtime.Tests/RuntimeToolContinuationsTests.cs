using System.Text.Json;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Microsoft.AspNetCore.DataProtection;
using Moq;

namespace Agentstration.Runtime.Tests;

[TestClass]
public sealed class RuntimeToolContinuationsTests
{
    private static readonly RuntimeToolContinuation Generic =
        new(1, "/paging/after", "/paging/token") { LifetimeSeconds = 120 };

    [TestMethod]
    public async Task ResumedExecutionReusesTheProtectedCursorOnlyForItsExactOwnerUntilExpiry()
    {
        var clock = new TestClock();
        var (states, persisted) = StateStore();
        var protection = new EphemeralDataProtectionProvider();
        var first = Request() with { Arguments = JsonSerializer.SerializeToElement(new { filter = "news" }) };
        JsonElement shortened;
        using (var original = new RuntimeToolContinuations(states.Object, clock, protection))
            shortened = (await original.ShortenAsync(first, GenericPage(), default))!.Value;

        var handle = shortened.GetProperty("paging").GetProperty("token").GetString();
        Assert.IsNotNull(handle);
        Assert.AreEqual(24, handle.Length);
        Assert.DoesNotContain("provider-cursor", shortened.GetRawText());
        Assert.IsTrue(JsonElement.DeepEquals(GenericPage().GetProperty("items"), shortened.GetProperty("items")));
        var saved = persisted.Values.Single();
        Assert.AreEqual(first.ExecutionScopeRef, saved.ScopeRef);
        Assert.AreEqual(JsonValueKind.String, saved.Payload.ValueKind);
        Assert.DoesNotContain("provider-cursor", saved.Payload.GetRawText());

        var continuation = first with
        {
            Arguments = GenericArguments(handle),
            ToolCallId = Guid.NewGuid(),
            TurnId = Guid.NewGuid(),
            TurnAttemptId = Guid.NewGuid()
        };
        using var resumed = new RuntimeToolContinuations(states.Object, clock, protection);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var resolved = await resumed.ResolveAsync(continuation, default);
            Assert.AreEqual("provider-cursor", resolved.Arguments?.GetProperty("paging").GetProperty("after").GetString());
        }

        foreach (var other in new[]
        {
            continuation with { ExecutionScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) },
            continuation with { WorkspaceId = new(Guid.NewGuid()) },
            continuation with { TenantId = Guid.NewGuid() },
            continuation with { RunId = "other-run" },
            continuation with { PrincipalId = Guid.NewGuid() },
            continuation with { LogicalScopeRef = ResourceScopeRef.Instance },
            continuation with { ExecutionAssignmentId = new(Guid.NewGuid()) },
            continuation with { StepExecutionId = Guid.NewGuid() },
            continuation with { Agent = continuation.Agent with { ParticipantId = "other-agent" } },
            continuation with { Agent = continuation.Agent with { RevisionUid = Guid.NewGuid() } },
            continuation with { Tool = continuation.Tool with { Id = "other-tool" } },
            continuation with { Tool = continuation.Tool with { Generation = 2 } },
            continuation with { Tool = continuation.Tool with { ContinuationPublicationUid = Guid.NewGuid() } },
            continuation with { Arguments = GenericArguments(handle, "different filter") },
            continuation with { Arguments = GenericArguments("provider-cursor") },
            continuation with { Arguments = GenericArguments(handle[..2] + (handle[2] == 'A' ? "B" : "A") + handle[3..]) }
        })
            await AssertUnavailableAsync(resumed, other);

        clock.Now = clock.Now.AddMinutes(2);
        await AssertUnavailableAsync(resumed, continuation, "tool_continuation_expired");
    }

    [TestMethod]
    public async Task KnowledgeContinuesWithItsOriginalInputAndOutputShape()
    {
        var clock = new TestClock();
        var states = StateStore().Store;
        using var continuations = new RuntimeToolContinuations(states.Object, clock, new EphemeralDataProtectionProvider());
        var first = Request() with { Tool = Request().Tool with { Continuation = RuntimeToolContinuations.KnowledgeQuery } };
        var original = JsonSerializer.SerializeToElement(new { result = new { cursorExpiresAt = clock.Now.AddMinutes(4) }, nextCursor = "provider-cursor" });
        var shortened = (await continuations.ShortenAsync(first, original, default))!.Value;
        var handle = shortened.GetProperty("nextCursor").GetString();
        Assert.AreEqual(24, handle!.Length);

        var request = first with { Arguments = JsonSerializer.SerializeToElement(new { request = new { cursor = handle } }) };
        var expanded = await continuations.ResolveAsync(request, default);
        Assert.AreEqual("provider-cursor", expanded.Arguments?.GetProperty("request").GetProperty("cursor").GetString());
        clock.Now = clock.Now.AddMinutes(4);
        await AssertUnavailableAsync(continuations, request, "data_source_query_cursor_unavailable");
    }

    [TestMethod]
    public async Task ReplayRequiresAResolvedCursorOnAnAdmittedExactSnapshotQuery()
    {
        var request = Request();
        var verifier = new KnowledgeSnapshotReplayVerifier(null!);
        var source = new RuntimeKnowledgeDataSource(new(request.ExecutionScopeRef, default, "DataSource", "test"), Guid.NewGuid(), 1)
        { SnapshotRelease = "1.0.0", Operation = "query" };
        var snapshot = request.Tool with
        {
            ProviderId = AgentstrationToolProvider.Name,
            KnowledgeDataSource = source,
            Continuation = RuntimeToolContinuations.KnowledgeQuery
        };
        var arguments = JsonSerializer.SerializeToElement(new { request = new { cursor = "retained-provider-cursor" } });
        Assert.IsTrue(await verifier.CanReplayAsync(snapshot, arguments, true, default));
        Assert.IsFalse(await verifier.CanReplayAsync(snapshot, arguments, false, default));
        Assert.IsFalse(await verifier.CanReplayAsync(snapshot with { KnowledgeDataSource = source with { SnapshotRelease = null } }, arguments, true, default));
        Assert.IsFalse(await verifier.CanReplayAsync(snapshot with { KnowledgeDataSource = source with { Operation = "list-snapshots" } }, arguments, true, default));
        Assert.IsFalse(await verifier.CanReplayAsync(request.Tool, arguments, true, default));
    }

    [TestMethod]
    public async Task ExistingKnowledgeHandleUsesTheOriginalOwnerAndExpiry()
    {
        var clock = new TestClock();
        var (states, persisted) = StateStore();
        var first = Request();
        var tool = first.Tool with { Continuation = RuntimeToolContinuations.KnowledgeQuery };
        const string handle = "p_AAAAAAAAAAAAAAAAAAAAAA";
        var legacy = JsonSerializer.SerializeToElement(new
        {
            Owner = new
            {
                Workspace = first.WorkspaceId,
                Tenant = first.TenantId,
                Principal = first.PrincipalId,
                Consumer = first.ExecutionScopeRef,
                Agent = first.Agent.AgentId,
                Participant = first.Agent.ParticipantId,
                Step = first.StepExecutionId,
                Tool = tool.Id,
                ToolUid = tool.Uid,
                ToolGeneration = tool.Generation
            },
            Cursor = "legacy-provider-cursor",
            ExpiresAt = clock.Now.AddMinutes(1)
        });
        var record = new RuntimeExecutionState(first.ExecutionScopeRef, first.RunId, "data-source-query-continuation", handle, legacy, clock.Now);
        persisted.Add((record.ScopeRef, record.RunId, record.RuntimeType, record.StateId), record);
        using var continuations = new RuntimeToolContinuations(states.Object, clock, new EphemeralDataProtectionProvider());
        var request = first with { Tool = tool, Arguments = JsonSerializer.SerializeToElement(new { request = new { cursor = handle } }) };
        var expanded = await continuations.ResolveAsync(request, default);
        Assert.AreEqual("legacy-provider-cursor", expanded.Arguments?.GetProperty("request").GetProperty("cursor").GetString());
        await AssertUnavailableAsync(continuations, request with { PrincipalId = Guid.NewGuid() }, "data_source_query_cursor_unavailable");
    }

    [TestMethod]
    public async Task UndeclaredFieldsAreUntouchedAndAmbiguousDeclaredFieldsFail()
    {
        var states = new Mock<IRuntimeExecutionStateStore>(MockBehavior.Strict);
        using var continuations = new RuntimeToolContinuations(states.Object, new TestClock(), null);
        var request = Request();
        var ordinary = JsonSerializer.Deserialize<JsonElement>("""{"nextCursor":"keep-me","paging":{"token":"also-keep-me"}}""");
        var undeclared = request with { Tool = request.Tool with { Continuation = null }, Arguments = GenericArguments("unsupported") };
        Assert.IsTrue(JsonElement.DeepEquals(ordinary, (await continuations.ShortenAsync(undeclared, ordinary, default))!.Value));
        Assert.IsTrue(JsonElement.DeepEquals(undeclared.Arguments!.Value, (await continuations.ResolveAsync(undeclared, default)).Arguments!.Value));

        var ambiguous = JsonSerializer.Deserialize<JsonElement>("""{"paging":{"token":"first","token":"second"}}""");
        await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => continuations.ShortenAsync(request, ambiguous, default));
        states.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task DuplicatePublicationPreservesExistingHandlesAndRunSlotsAreBounded()
    {
        var clock = new TestClock();
        var (states, persisted) = StateStore();
        using var continuations = new RuntimeToolContinuations(states.Object, clock, new EphemeralDataProtectionProvider());
        var request = Request() with { Arguments = JsonSerializer.SerializeToElement(new { filter = "news" }) };
        var handles = new List<string>();
        for (var i = 0; i < RuntimeToolContinuations.MaximumSlots; i++)
        {
            var result = (await continuations.ShortenAsync(request, GenericPage(), default))!.Value;
            handles.Add(result.GetProperty("paging").GetProperty("token").GetString()!);
        }
        var error = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => continuations.ShortenAsync(request, GenericPage(), default));
        Assert.AreEqual("tool_continuation_limit", error.Code);
        Assert.HasCount(RuntimeToolContinuations.MaximumSlots, persisted);
        foreach (var handle in new[] { handles[0], handles[^1] })
        {
            var expanded = await continuations.ResolveAsync(request with { Arguments = GenericArguments(handle) }, default);
            Assert.AreEqual("provider-cursor", expanded.Arguments?.GetProperty("paging").GetProperty("after").GetString());
        }
    }

    [TestMethod]
    public async Task PersistenceFailureOrCancellationPreventsResultPublication()
    {
        var failure = new IOException();
        var clock = new TestClock();
        var states = new Mock<IRuntimeExecutionStateStore>(MockBehavior.Strict);
        using var protection = new CancellationTokenSource();
        states.Setup(store => store.TryCreateAsync(It.IsAny<RuntimeExecutionState>(), default)).ThrowsAsync(failure);
        states.Setup(store => store.TryCreateAsync(It.IsAny<RuntimeExecutionState>(), protection.Token))
            .Callback(() => protection.Cancel()).ReturnsAsync(true);
        using var continuations = new RuntimeToolContinuations(states.Object, clock, new EphemeralDataProtectionProvider());
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<IOException>(() => continuations.ShortenAsync(Request(), GenericPage(), default)));
        await Assert.ThrowsAsync<OperationCanceledException>(() => continuations.ShortenAsync(Request(), GenericPage(), protection.Token));
    }

    [TestMethod]
    public async Task TransientExecutionKeepsItsCursorOnlyInTheCurrentCore()
    {
        var clock = new TestClock();
        var states = new Mock<IRuntimeExecutionStateStore>(MockBehavior.Strict);
        var request = Request() with { TransientPayloads = true, Arguments = JsonSerializer.SerializeToElement(new { filter = "news" }) };
        using var original = new RuntimeToolContinuations(states.Object, clock, null);
        var shortened = (await original.ShortenAsync(request, GenericPage(), default))!.Value;
        var continuation = request with { Arguments = GenericArguments(shortened.GetProperty("paging").GetProperty("token").GetString()!) };
        Assert.AreEqual("provider-cursor", (await original.ResolveAsync(continuation, default)).Arguments?
            .GetProperty("paging").GetProperty("after").GetString());
        using var restarted = new RuntimeToolContinuations(states.Object, clock, null);
        await AssertUnavailableAsync(restarted, continuation);
        states.VerifyNoOtherCalls();
    }

    private static (Mock<IRuntimeExecutionStateStore> Store, Dictionary<(ResourceScopeRef, string, string, string), RuntimeExecutionState> Values) StateStore()
    {
        var states = new Mock<IRuntimeExecutionStateStore>(MockBehavior.Strict);
        var persisted = new Dictionary<(ResourceScopeRef, string, string, string), RuntimeExecutionState>();
        states.Setup(store => store.TryCreateAsync(It.IsAny<RuntimeExecutionState>(), default))
            .ReturnsAsync((RuntimeExecutionState entry, CancellationToken _) =>
                persisted.TryAdd((entry.ScopeRef, entry.RunId, entry.RuntimeType, entry.StateId), entry));
        states.Setup(store => store.GetExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync((ResourceScopeRef scope, string run, string type, string id, CancellationToken _) =>
                persisted.GetValueOrDefault((scope, run, type, id)));
        return (states, persisted);
    }

    private static async Task AssertUnavailableAsync(RuntimeToolContinuations continuations, RuntimeGovernedToolRequest request,
        string code = "tool_continuation_unavailable")
    {
        var error = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => continuations.ResolveAsync(request, default));
        Assert.AreEqual(code, error.Code);
    }

    private static JsonElement GenericPage() => JsonSerializer.SerializeToElement(new
    {
        items = new[] { "first" },
        paging = new { token = "provider-cursor" }
    });

    private static JsonElement GenericArguments(string after, string filter = "news") =>
        JsonSerializer.SerializeToElement(new { paging = new { after }, filter });

    private static RuntimeGovernedToolRequest Request()
    {
        var agent = new RuntimeExecutionAgentMaterial("material", "worker-agent", Guid.NewGuid(), "agent", 1,
            "revision", "digest", "handler", "Agent", "", "", "model", ResourceNamespace.Default, []);
        var tool = new RuntimeExecutionToolMaterial("bound-query", ResourceNamespace.Default, "query", null,
            JsonSerializer.SerializeToElement(new { type = "object" }), null, false, "provider", ResourceNamespace.Default, "query")
        { Uid = Guid.NewGuid(), Generation = 1, Continuation = Generic, ContinuationPublicationUid = Guid.NewGuid() };
        return new(agent, tool, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new WorkspaceId(Guid.NewGuid()), Guid.NewGuid(), "run", null, null)
        { ExecutionAssignmentId = new(Guid.NewGuid()) };
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
