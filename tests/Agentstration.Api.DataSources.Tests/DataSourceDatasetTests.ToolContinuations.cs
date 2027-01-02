using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Notifications;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task PublishedRelayContinuationsReachTheModelThroughAwp(bool deferred, bool capture)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var directory = Directory.CreateTempSubdirectory("agentstration-tool-pagination-");
        using var model = new PaginatedToolModel(deferred);
        using var probe = new DeferredKnowledgeProbe();
        var provider = new PaginatedToolFixture();
        WebApplicationFactory<Program> CreateFactory() => DeferredFlowFactory(probe, directory.FullName, model,
            persistToolPayloadsByDefault: capture).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IInternalMcpToolDefinitionProvider>(provider);
            services.AddSingleton<IInternalMcpToolHandler>(provider);
        }));

        try
        {
            RuntimeRun run;
            Guid? firstWorker = null;
            Guid? secondApproval = null;
            await using (var factory = CreateFactory())
            {
                await using var worker = await AwpTestWorker.StartAsync(factory);
                var fixture = await PrepareAsync(factory.Services);
                var services = factory.Services;
                using var scope = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
                var tool = await PublishPaginatedToolAsync(services, deferred, ct);
                var agent = await CreateDeferredKnowledgeAgentAsync(services, "paginated-agent", [tool], ct);

                if (!deferred)
                {
                    run = await RunKnowledgeAgentAsync(factory, agent, "Read both pages", Owner);
                    await VerifyPaginationAsync(factory, run, model, provider, capture, ct);
                    return;
                }

                using var client = factory.CreateClient();
                SelectConsoleContext(client, Owner);
                using var submitted = await client.PostAsJsonAsync("/api/runtime/runs", KnowledgeAgentRunRequest(agent, "Read both pages", Owner), ct);
                Assert.AreEqual(HttpStatusCode.Accepted, submitted.StatusCode, await submitted.Content.ReadAsStringAsync(ct));
                run = (await submitted.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
                var first = await PendingApprovalAsync(client, run.Id, null, ct);
                await ApprovePageAsync(client, run.Id, first.Id, ct);
                await model.FirstPageReceived.Task.WaitAsync(ct);
                var assignments = services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
                var firstBatch = (await assignments.GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun,
                    run.Id, ct))!.Value;
                var firstResult = firstBatch.DeferredBatch!.Calls.Single();
                Assert.AreEqual("page-one", firstResult.CallId);
                var retained = services.GetRequiredService<IRuntimeDeferredPayloadProtector>().Unprotect(run.ExecutionScopeRef,
                    firstBatch.Id, $"{firstResult.CheckpointId}/{firstResult.Id:N}/result", firstResult.ProtectedResult!);
                Assert.IsTrue(JsonElement.DeepEquals(model.Pages.Single(), retained));
                Assert.DoesNotContain(PaginatedToolFixture.Cursor, retained.GetRawText());
                model.RequestNextPage.TrySetResult();
                var next = await PendingApprovalAsync(client, run.Id, first.Id, ct);
                secondApproval = next.Id;
                Assert.HasCount(1, provider.Cursors);
                var assignment = (await services.GetRequiredService<IRuntimeWorkerAssignmentStore>().GetByTargetExactAsync(run.ExecutionScopeRef,
                    RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
                firstWorker = assignment.Attempts[^1].WorkerId.Value;
                var state = services.GetRequiredService<IRuntimeExecutionStateStore>();
                var mappings = await state.ListExactAsync(run.ExecutionScopeRef, run.Id, "tool-continuation-v1", null, ct);
                Assert.HasCount(1, mappings);
                Assert.DoesNotContain(PaginatedToolFixture.Cursor, mappings[0].Payload.GetRawText());
            }

            // The second batch already contains the handle when Core and the worker are replaced.
            await using var restarted = CreateFactory();
            await using var replacement = await AwpTestWorker.StartAsync(restarted);
            using var operatorClient = restarted.CreateClient();
            SelectConsoleContext(operatorClient, Owner);
            Assert.AreEqual(secondApproval, (await PendingApprovalAsync(operatorClient, run.Id, null, ct)).Id);
            await ApprovePageAsync(operatorClient, run.Id, secondApproval!.Value, ct);
            var runs = restarted.Services.GetRequiredService<IRuntimeRunStore>();
            while (!run.Status.State.IsTerminal())
            {
                await Task.Delay(50, ct);
                run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
            }
            Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, JsonSerializer.Serialize(run.Status));
            var final = (await restarted.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>().GetByTargetExactAsync(run.ExecutionScopeRef,
                RuntimeAssignmentTargetKind.RuntimeRun, run.Id, ct))!.Value;
            Assert.AreNotEqual(firstWorker, final.Attempts[^1].WorkerId.Value);
            await VerifyPaginationAsync(restarted, run, model, provider, capture, ct);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static async Task<ResourceReference> PublishPaginatedToolAsync(IServiceProvider services, bool deferred, CancellationToken ct)
    {
        await services.GetRequiredService<InternalMcpToolProjectionService>().EnsureAsync(Owner, default, ct);
        var source = (await services.GetRequiredService<IResourceStore>().GetExactAsync<ToolResource>(
            new(Owner, ResourceNamespace.Default, ToolResourceKinds.Tool, "agentstration.pagination-fixture.read"), ct))!.Value;
        var definition = new RelayToolDefinitionProperties
        {
            DisplayName = "Paginated fixture",
            Target = new() { Name = source.Name, Namespace = source.Namespace, ScopeRef = Owner, Uid = source.Uid, Generation = source.Generation },
            Continuation = new(1, "/paging/after", "/paging/token") { LifetimeSeconds = 120 },
            RequiresApproval = deferred,
            Execution = new() { Mode = deferred ? ToolExecutionMode.Deferred : ToolExecutionMode.Immediate }
        };
        var service = services.GetRequiredService<ToolDefinitionService>();
        var draft = new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = "paginated-fixture" },
            ScopeRef = Owner,
            Definition = definition
        };
        var invalid = await Assert.ThrowsExactlyAsync<ToolDefinitionValidationException>(() => service.PutAsync(draft with
        {
            Definition = definition with { Continuation = definition.Continuation! with { InputPath = "/undeclared" } }
        }, null, true, ct));
        Assert.AreEqual("tool_continuation_contract_invalid", invalid.Code);
        await service.PutAsync(draft, null, true, ct);
        var publication = await service.PublishAsync(Owner, draft.Name, draft.Namespace, definition.Version, ct);
        Assert.AreEqual(definition.Continuation, publication.Definition.Continuation);
        return new(AgentstrationToolProvider.ToolResourceName(publication.Name), Owner);
    }

    private static async Task<RuntimeToolApprovalInput> PendingApprovalAsync(HttpClient client, string runId, Guid? previous, CancellationToken ct)
    {
        while (true)
        {
            var inputs = await client.GetFromJsonAsync<RuntimeToolApprovalInput[]>($"/api/runtime/runs/{runId}/inputs", ct);
            var pending = inputs?.SingleOrDefault(input => input.Id != previous && input.Decision is null);
            if (pending is not null) return pending;
            await Task.Delay(50, ct);
        }
    }

    private static async Task ApprovePageAsync(HttpClient client, string runId, Guid approval, CancellationToken ct)
    {
        using var result = await client.PostAsJsonAsync($"/api/runtime/runs/{runId}/inputs/{approval}/response", new { value = true }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, result.StatusCode, await result.Content.ReadAsStringAsync(ct));
    }

    private static async Task VerifyPaginationAsync(WebApplicationFactory<Program> factory, RuntimeRun run, PaginatedToolModel model,
        PaginatedToolFixture provider, bool capture, CancellationToken ct)
    {
        CollectionAssert.AreEqual(new[] { "", PaginatedToolFixture.Cursor }, provider.Cursors.ToArray());
        var pages = model.Pages.ToArray();
        CollectionAssert.AreEqual(new[] { "first", "second" }, pages.Select(page => page.GetProperty("item").GetString()).ToArray());
        var handle = pages[0].GetProperty("paging").GetProperty("token").GetString()!;
        Assert.AreEqual(24, handle.Length);
        StringAssert.StartsWith(handle, "p_");
        Assert.IsTrue(pages.All(page => !page.GetRawText().Contains(PaginatedToolFixture.Cursor, StringComparison.Ordinal)));

        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var route = $"/api/tool-governance/runtime/{run.Id}";
        var ledger = factory.Services.GetRequiredService<IRuntimeRunStore>();
        var events = await ledger.ListEventsExactAsync(run.ExecutionScopeRef, run.Id, 0, ct);
        var firstId = RuntimeToolCallIdentity.FromModelCallId("page-one");
        var firstTool = events.Single(entry => entry.Kind == RuntimeRunEventKind.ToolCallCompleted
            && entry.ToolCall is { } call && !call.InvocationId.Contains(":relay:", StringComparison.Ordinal)
            && (call.ModelToolCallId == firstId || call.Id == firstId.ToString("D"))).ToolCall!;
        var secondId = RuntimeToolCallIdentity.FromModelCallId("page-two");
        var secondTool = events.Single(entry => entry.Kind == RuntimeRunEventKind.ToolCallCompleted
            && entry.ToolCall is { } call && !call.InvocationId.Contains(":relay:", StringComparison.Ordinal)
            && (call.ModelToolCallId == secondId || call.Id == secondId.ToString("D"))).ToolCall!;
        var query = $"?toolCallId={firstTool.Id}&invocationId={Uri.EscapeDataString(firstTool.InvocationId)}";
        using var raw = await client.GetAsync($"{route}/response{query}", ct);
        using var effective = await client.GetAsync($"{route}/effective-response{query}", ct);
        var receivedPage = events.First(entry => entry.ModelCall?.ReceivedToolCallIds.Contains(firstId) == true).ModelCall!;
        using var input = await client.GetAsync($"{route}/model-calls/{receivedPage.Id}/tool-input", ct);
        if (!capture)
        {
            Assert.AreEqual(HttpStatusCode.NotFound, raw.StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, effective.StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, input.StatusCode);
            Assert.IsNull(secondTool.ModelArguments);
            Assert.IsNull(secondTool.Arguments);
            return;
        }

        Assert.Contains(handle, secondTool.ModelArguments!);
        Assert.Contains(PaginatedToolFixture.Cursor, secondTool.Arguments!);
        var rawCapture = (await raw.Content.ReadFromJsonAsync<ToolResponseCapture>(ct))!;
        var effectiveCapture = (await effective.Content.ReadFromJsonAsync<ToolResponseCapture>(ct))!;
        var inputCapture = (await input.Content.ReadFromJsonAsync<ToolResponseCapture>(ct))!;
        Assert.Contains(PaginatedToolFixture.Cursor, rawCapture.Content);
        Assert.Contains(handle, effectiveCapture.Content);
        Assert.Contains(handle, inputCapture.Content);
        Assert.DoesNotContain(PaginatedToolFixture.Cursor, effectiveCapture.Content);
        Assert.DoesNotContain(PaginatedToolFixture.Cursor, inputCapture.Content);
    }

    private sealed class PaginatedToolFixture : IInternalMcpToolHandler
    {
        internal static readonly string Cursor = "offline-provider-cursor-" + new string('C', 512);
        public ConcurrentQueue<string> Cursors { get; } = new();

        public InternalMcpToolDefinition Definition { get; } = new("pagination-fixture.read", "Paginated read", null,
            JsonSerializer.Deserialize<JsonElement>("""
                {"type":"object","properties":{"filter":{"type":"string"},"paging":{"type":"object","properties":{"after":{"type":"string"}}}},"required":["filter"]}
                """),
            JsonSerializer.Deserialize<JsonElement>("""
                {"type":"object","properties":{"item":{"type":"string"},"paging":{"type":"object","properties":{"token":{"type":["string","null"]}}}}}
                """));

        public Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.AreEqual("fixture", invocation.Arguments.GetProperty("filter").GetString());
            var cursor = invocation.Arguments.TryGetProperty("paging", out var paging) ? paging.GetProperty("after").GetString() : null;
            if (cursor is not null) Assert.AreEqual(Cursor, cursor);
            Cursors.Enqueue(cursor ?? "");
            return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new
            {
                item = cursor is null ? "first" : "second",
                paging = new { token = cursor is null ? Cursor : null }
            }));
        }
    }

    private sealed class PaginatedToolModel(bool parkAfterFirstPage) : IChatClientResolver, IChatClient
    {
        private readonly ConcurrentDictionary<string, JsonElement> pages = new(StringComparer.Ordinal);

        public TaskCompletionSource FirstPageReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RequestNextPage { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IEnumerable<JsonElement> Pages => pages.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value);

        public ValueTask<IChatClient> ResolveAsync(string name, CancellationToken ct = default) => ValueTask.FromResult<IChatClient>(this);

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var results = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToArray();
            foreach (var result in results)
                pages.TryAdd(result.CallId, JsonSerializer.SerializeToElement(result.Result));
            if (results.Length == 2)
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Read both pages.")) { FinishReason = ChatFinishReason.Stop };

            var arguments = new Dictionary<string, object?> { ["filter"] = "fixture" };
            if (results.Length == 1)
            {
                if (parkAfterFirstPage)
                {
                    FirstPageReceived.TrySetResult();
                    await RequestNextPage.Task.WaitAsync(ct);
                }
                var page = pages[results[0].CallId];
                arguments["paging"] = new { after = page.GetProperty("paging").GetProperty("token").GetString() };
            }
            var name = options!.Tools!.OfType<AIFunctionDeclaration>().Single().Name;
            var id = results.Length == 0 ? "page-one" : "page-two";
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(id, name, arguments)]))
                { FinishReason = ChatFinishReason.ToolCalls };
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();

        public object? GetService(Type type, object? key = null) => type.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
