using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task SnapshotQueryReferencesRemainPinnedAcrossHeadChangesAndHideRetiredReleases()
    {
        var model = new SnapshotReferenceModel();
        await using var factory = Factory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost");
            builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(model)));
        });
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var schema = StructuredStorageFixture.Json("""
            {"type":"object","properties":{"results":{"type":"array","items":{"type":"object","required":["title","private"],
                "properties":{"title":{"type":"string"},"private":{"type":"string"}}}}}}
            """);
        var fixture = await PrepareAsync(services, declareAcquisitionOutput: false, operationResult: StructuredStorageFixture.Json("""
            {"results":[{"title":"https://example.test/first","private":"hidden"},{"title":"https://example.test/second","private":"hidden"}]}
            """), operationOutputSchema: schema);
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, false, legacyCollections: false);
        var design = await storage.AdoptAsync(services, Owner, "snapshot-links", StructuredStorageFixture.InlineSchema(schema),
            ["title", "private"], "/results");
        var desired = Source("snapshot-query-input", fixture, JsonSerializer.SerializeToElement(new { dataset = "actualites" }));
        var source = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
        { Definition = desired.Definition with { Dataset = desired.Definition.Dataset! with { Storage = null, Structured = design } } }, default);
        var acquired = await AcquireAsync(client, source.Value.Name);
        var projection = await services.GetRequiredService<ProjectionCompositionService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.Projection,
            ScopeRef = Owner,
            Metadata = new() { Name = "links-projection" },
            Definition = new()
            {
                DisplayName = "Links",
                DataSources = [new() { Name = "actualites", DataSource = new(source.Value.Name, Owner), MaximumAge = TimeSpan.FromHours(1) }],
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner }
            }
        }, default);
        var id = new ProjectionId(projection.Value.Name, ScopeRef: Owner);
        var news = await PublishNewsQueryAsync(services, id, projection.Value, projection.ETag, acquired);
        var projections = services.GetRequiredService<KnowledgeProjectionService>();
        var first = await projections.StartAsync(id, new() { IdempotencyKey = "snapshot-links-first" }, default);
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, first.Value.State, first.Value.ErrorMessage);
        var offer = new DataSourceSnapshotTool("search-articles", "1.0.0", "1.0.0", ["actualites"], true, true);
        var tool = await services.GetRequiredService<DataSourceQueryToolService>().PublishAsync(news.Query,
            new(offer.Name, offer.Name, offer.Version, news.Query.Version) { Snapshot = offer }, default);
        var agent = await CreateDeferredKnowledgeAgentAsync(services, "snapshot-links-reader", [tool], default);
        var run = await RunKnowledgeAgentAsync(factory, agent, "Read the links.", Owner);
        Assert.HasCount(2, model.Pages);
        foreach (var page in model.Pages)
        {
            Assert.AreEqual(first.Value.SnapshotName, page.GetProperty("snapshot").GetProperty("snapshotId").GetString());
            Assert.DoesNotContain("https://example.test/", page.GetRawText());
            Assert.DoesNotContain("hidden", page.GetRawText());
            var document = page.GetProperty("result").GetProperty("page").GetProperty("documents")[0];
            Assert.DoesNotContain("[[", document.GetProperty("id").GetString()!);
            Assert.DoesNotContain("[[", document.GetProperty("revision").GetString()!);
            Assert.StartsWith("[[d:", SnapshotReferenceModel.Title(page));
            Assert.EndsWith("/title]]", SnapshotReferenceModel.Title(page));
        }
        Assert.AreEqual(string.Join(" ", model.Pages.Select(SnapshotReferenceModel.Title)), run.Status.Response);
        var uri = $"/api/runtime/runs/{run.Id}?scopeRef=/instance";
        var before = (await client.GetFromJsonAsync<RuntimeRun>(uri))!.Status.Response;
        Assert.AreEqual("https://example.test/first https://example.test/second", before);
        var next = await projections.StartAsync(id, new() { IdempotencyKey = "snapshot-links-successor" }, default);
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, next.Value.State, next.Value.ErrorMessage);
        Assert.AreNotEqual(first.Value.SnapshotName, next.Value.SnapshotName);
        Assert.AreEqual(before, (await client.GetFromJsonAsync<RuntimeRun>(uri))!.Status.Response);
        var definitions = services.GetRequiredService<KnowledgeDefinitionService>();
        var active = await definitions.GetAsync(news.Release.Knowledge, default);
        await definitions.SetMajorStateAsync(news.Release.Knowledge, 1, KnowledgeMajorState.Historical, active.ETag, default);
        var historical = await definitions.GetAsync(news.Release.Knowledge, default);
        await definitions.SetMajorStateAsync(news.Release.Knowledge, 1, KnowledgeMajorState.Retired, historical.ETag, default);
        var mask = RuntimeReferenceDelivery.UnavailableValue;
        Assert.AreEqual($"{mask} {mask}", (await client.GetFromJsonAsync<RuntimeRun>(uri))!.Status.Response);
    }

    private sealed class SnapshotReferenceModel : IChatClientResolver, IChatClient
    {
        public JsonElement[] Pages { get; private set; } = [];
        public static string Title(JsonElement page) => page.GetProperty("result").GetProperty("page")
            .GetProperty("documents")[0].GetProperty("value").GetProperty("title").GetString()!;

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Pages = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                .Select(result => JsonSerializer.SerializeToElement(result.Result)).ToArray();
            if (Pages.Length == 0) return Call("first", new { contribution = "actualites", pageSize = 1 });
            if (Pages.Length == 1 && Pages[0].TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String)
                return Call("second", new { cursor = next.GetString() });
            var reply = Pages.All(p => p.TryGetProperty("result", out _)) ? string.Join(" ", Pages.Select(Title)) : "No results";
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)) { FinishReason = ChatFinishReason.Stop });

            Task<ChatResponse> Call(string id, object request) =>
                Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(id,
                    options!.Tools!.OfType<AIFunctionDeclaration>().Single().Name, new Dictionary<string, object?> { ["request"] = request })]))
                { FinishReason = ChatFinishReason.ToolCalls });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
