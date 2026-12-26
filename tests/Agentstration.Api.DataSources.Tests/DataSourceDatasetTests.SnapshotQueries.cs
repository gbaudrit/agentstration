using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.Tools.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    private sealed record NewsQuery(DataSourceQueryReference Query, KnowledgeVersionResource Release);

    private static async Task<NewsQuery> PublishNewsQueryAsync(IServiceProvider services, ProjectionId projection,
        ProjectionResource source, string etag, DataSourceAcquisitionResource acquisition)
    {
        var knowledge = services.GetRequiredService<KnowledgeDefinitionService>();
        var draft = await knowledge.CreateAsync(new("nantes-news", new("Nantes news",
            [new("articles", "News articles", true, new([new("query")]))]), Owner), default);
        var address = new ScopedResourceAddress(Owner, draft.Value.Namespace, KnowledgeKinds.Knowledge, draft.Value.Name);
        var queries = services.GetRequiredService<DataSourceQueryService>();
        var selection = (await services.GetRequiredService<DataSourceDocumentAccessService>()
            .DescribeAsync(acquisition.Namespace, acquisition.Name, default)).Selection;
        var created = await queries.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceQuery,
            ScopeRef = Owner,
            Metadata = new() { Name = "nantes-headlines" },
            Definition = new()
            {
                DisplayName = "Headlines",
                Selection = selection,
                Fields = [new("title", Filter: true, Sort: true)],
                Query = StructuredStorageFixture.Json("""{"$orderby":"title asc"}"""),
                Snapshot = new(draft.Value.Name, "articles", 1, ["actualites"], true, true)
                {
                    KnowledgeUid = draft.Value.Uid,
                    Projection = source.Name,
                    ProjectionUid = source.Uid,
                    Discovery = true
                }
            }
        }, default);
        var version = await queries.PublishAsync(Owner, created.Value.Namespace, created.Value.Name, "1.0.0", created.ETag, default);
        var operation = new KnowledgeReleaseOperation("articles", version.QueryName, version.Version, version.DefinitionDigest,
            version.ContractDigest, KnowledgeDefinitionService.ModelDigest(version), version.Definition.Fields!, ["actualites"], true, true,
            [new("search-articles", "1.0.0", "", true, true), new("fixed-articles", "1.0.0", "", false, false, true),
             new("list-snapshots", "1.0.0", "", false, false) { Discovery = true }])
        { Discovery = true };
        var updated = await knowledge.UpdateAsync(address, draft.Value.Definition with { Manifest = new([operation]) }, draft.ETag, default);
        var release = (await knowledge.PublishAsync(address, "1.0.0", updated.ETag, default)).Value;
        await services.GetRequiredService<ProjectionCompositionService>().PutAsync(projection,
            source.Definition with { KnowledgeVersion = KnowledgeDefinitionService.Reference(release) }, etag, default);
        return new(new() { Query = new(version.QueryName, Owner, version.Namespace), QueryUid = version.QueryUid, Version = version.Version }, release);
    }

    private static async Task VerifyNewsQueryAsync(IServiceProvider services, HttpClient client, NewsQuery news,
        KnowledgeSnapshotResource snapshot, ProjectionId id)
    {
        var queries = services.GetRequiredService<DataSourceQueryService>();
        var tools = services.GetRequiredService<DataSourceQueryToolService>();
        var request = new DataSourceQueryExecutionRequest { SnapshotId = snapshot.Name, Contribution = "actualites", PageSize = 1 };
        var member = snapshot.Artifacts.Single(a => a.Contribution?.BindingName == "actualites");
        var first = await queries.ExecuteAsync(news.Query, request, null, null, default);
        Assert.AreEqual("A latest", first.Result.Page.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsFalse(first.Result.Page.Documents.Single().Value.TryGetProperty("publishedAt", out _));
        Assert.AreEqual(member.ArtifactId, first.Snapshot!.ArtifactId);
        Assert.AreEqual(member.Content!.Store!.PublicationDigest, first.Snapshot.PublicationDigest);
        Assert.IsNotNull(first.NextCursor);
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            queries.ExecuteAsync(news.Query, request with { Contribution = "alertes" }, null, null, default));
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            queries.ExecuteAsync(news.Query, new() { Cursor = first.NextCursor, SnapshotId = snapshot.Name }, null, null, default));
        var empty = await queries.ExecuteAsync(news.Query, request with
        { Filters = [new("title", "eq", JsonSerializer.SerializeToElement("missing"))] }, null, null, default);
        Assert.IsEmpty(empty.Result.Page.Documents);
        Assert.AreEqual(snapshot.Name, empty.Snapshot!.SnapshotId);

        Task<ResourceReference> Publish(DataSourceSnapshotTool offer) => tools.PublishAsync(news.Query,
            new(offer.Name, offer.Name, offer.Version, news.Query.Version) { Snapshot = offer }, default);
        var fixedTool = await Publish(new("fixed-articles", "1.0.0", "1.0.0", ["actualites"], false, false)
        { FixedSnapshotId = snapshot.Name });
        var fixedRead = await RunNamedQueryToolAsync(client, fixedTool);
        Assert.AreEqual(snapshot.Name, fixedRead.Snapshot!.SnapshotId);
        using var rejected = await client.PostAsJsonAsync($"/api/tools/{fixedTool.Name}/run?scopeRef=/instance",
            new RunToolRequest(JsonSerializer.SerializeToElement(new { request = new { snapshotId = "foreign" } }), ToolRunMode.Execute));
        Assert.IsFalse(rejected.IsSuccessStatusCode);
        var discovery = await Publish(new("list-snapshots", "1.0.0", "1.0.0", ["actualites"], false, false)
        { Discovery = true });
        using var history = await client.PostAsJsonAsync($"/api/tools/{discovery.Name}/run?scopeRef=/instance",
            new RunToolRequest(Empty, ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.OK, history.StatusCode, await history.Content.ReadAsStringAsync());
        var listing = (await history.Content.ReadFromJsonAsync<RunToolResponse>())!.Output!.Value;
        Assert.AreEqual(snapshot.Name, listing.GetProperty("items")[0].GetProperty("snapshotId").GetString());
        Assert.DoesNotContain("alertes", listing.GetRawText());
        var search = await Publish(new("search-articles", "1.0.0", "1.0.0", ["actualites"], true, true));
        await VerifySnapshotFlowAsync(services, client, search, snapshot.Name);

        var refresh = await services.GetRequiredService<KnowledgeProjectionService>()
            .StartAsync(id, new() { IdempotencyKey = "retained-news-successor" }, default);
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, refresh.Value.State, refresh.Value.ErrorMessage);
        Assert.AreNotEqual(snapshot.Name, refresh.Value.SnapshotName);
        var second = await queries.ExecuteAsync(news.Query, new() { Cursor = first.NextCursor }, null, null, default);
        Assert.AreEqual(snapshot.Name, second.Snapshot!.SnapshotId);
        Assert.AreEqual("Z earlier", second.Result.Page.Documents.Single().Value.GetProperty("title").GetString());
        var live = await queries.ExecuteAsync(news.Query, new(), null, null, default);
        Assert.AreEqual(refresh.Value.SnapshotName, live.Snapshot!.SnapshotId);
        var definitions = services.GetRequiredService<KnowledgeDefinitionService>();
        var active = await definitions.GetAsync(news.Release.Knowledge, default);
        await definitions.SetMajorStateAsync(news.Release.Knowledge, 1, KnowledgeMajorState.Historical, active.ETag, default);
    }

    private static async Task VerifyHistoricalQueryAsync(IServiceProvider services, NewsQuery news, KnowledgeSnapshotResource snapshot)
    {
        var definitions = services.GetRequiredService<KnowledgeDefinitionService>();
        var historical = await definitions.GetAsync(news.Release.Knowledge, default);
        var queries = services.GetRequiredService<DataSourceQueryService>();
        var request = new DataSourceQueryExecutionRequest { SnapshotId = snapshot.Name, Contribution = "actualites", PageSize = 1 };
        var exact = await queries.ExecuteAsync(news.Query, request, null, null, default);
        var retained = snapshot.Artifacts.Single(a => a.Contribution?.BindingName == "actualites");
        Assert.AreEqual(snapshot.Name, exact.Snapshot!.SnapshotId);
        Assert.AreEqual(retained.ArtifactId, exact.Snapshot.ArtifactId);
        Assert.AreEqual(retained.Content!.Store!.PublicationDigest, exact.Snapshot.PublicationDigest);
        Assert.AreEqual("A latest", exact.Result.Page.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsNotNull(exact.NextCursor);
        await definitions.SetMajorStateAsync(news.Release.Knowledge, 1, KnowledgeMajorState.Retired, historical.ETag, default);
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            queries.ExecuteAsync(news.Query, new() { Cursor = exact.NextCursor }, null, null, default));
    }

    private static async Task VerifySnapshotFlowAsync(IServiceProvider services, HttpClient client, ResourceReference search, string snapshotId)
    {
        var flows = services.GetRequiredService<FlowService>();
        var arguments = JsonSerializer.SerializeToElement(new { request = new { snapshotId, contribution = "actualites", pageSize = 1 } });
        var flow = await flows.CreateExactAsync(Owner, new CreateFlowCommand("news-report", null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []), Graph: new()
            {
                EntryStep = "input",
                InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }),
                Steps = [new InputFlowStepDefinition { Name = "input" },
                    new ToolFlowStepDefinition { Name = "invoke", Tool = new(search.Name, ScopeRef: Owner), ArgumentsMapping = arguments },
                    new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.invoke.output}") }],
                Transitions = [new("input-tool", "input", "completed", "invoke"), new("tool-output", "invoke", "success", "output")]
            }), default, default);
        await flows.PublishVersionExactAsync(Owner, flow.Value.Id, "1.0.0", true, default);
        using var response = await client.PostAsJsonAsync("/api/flows/news-report/runs?scopeRef=/instance",
            new CreateFlowRunRequest(Empty, "1.0.0") { DefinitionScopeRef = Owner, ExecutionScopeRef = Owner });
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        var run = (await response.Content.ReadFromJsonAsync<FlowRun>())!;
        for (var i = 0; i < 600 && run.Status is FlowRunStatus.Pending or FlowRunStatus.Running; i++)
        {
            await Task.Delay(20);
            run = (await client.GetFromJsonAsync<FlowRun>($"/api/flowRuns/{run.Id}"))!;
        }
        Assert.AreEqual(FlowRunStatus.Succeeded, run.Status, run.Id);
        var result = run.Output!.Value.Deserialize<DataSourceQueryExecutionResult>(JsonSerializerOptions.Web)!;
        Assert.AreEqual(snapshotId, result.Snapshot!.SnapshotId);
        Assert.AreEqual("A latest", result.Result.Page.Documents.Single().Value.GetProperty("title").GetString());
    }
}
