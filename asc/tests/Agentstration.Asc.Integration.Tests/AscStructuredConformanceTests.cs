using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Asc.Samples.StructuredDocuments;
using Json.Schema;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Tests;

[TestClass]
public sealed class AscStructuredConformanceTests
{
    private static readonly AscDocumentSelection Target = new("sample") { Target = StructuredSampleAccess.ModelBinding.Target };
    private static readonly AscStoreRef Store = StructuredSampleAccess.Store;
    private static readonly JsonElement EmptyQuery = JsonSerializer.SerializeToElement(new { });

    [TestMethod]
    public async Task MaterializesSelectedRowsWithExactReceiptsAndHistoricalContinuation()
    {
        var clock = new AscTestHost.TestClock { Now = DateTimeOffset.UnixEpoch };
        await using var application = new WebApplicationFactory<StructuredSampleAccess>();
        await using var host = application.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<TimeProvider>(clock)));
        using var http = host.CreateClient();
        var access = host.Services.GetRequiredService<StructuredSampleAccess>();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access.Token);
        await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new("http://localhost/mcp") }, http));
        var ingestion = await AscDocumentClient.ConnectAsync(mcp, "ascdoc", Store, Target);
        Assert.IsTrue((await ingestion.CheckModelAsync("check")).Accepted);
        var request = Input("pub-a", StructuredFixture.Pair) with { NotAfter = clock.Now.AddMinutes(2) };
        var first = await ingestion.IngestAsync(request);
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(StructuredFixture.PairReceipt(), AscContract.JsonOptions),
            JsonSerializer.SerializeToElement(first, AscContract.JsonOptions)));
        Assert.AreEqual(StructuredFixture.ReadProfile, ingestion.Description.QueryProfiles.Single().Reference);
        var replay = await ingestion.IngestAsync(request);
        Assert.AreEqual(first.Publication, replay.Publication);
        CollectionAssert.AreEqual(first.Members.ToArray(), replay.Members.ToArray());
        Assert.AreEqual(request.Input, first.Input);
        await AscTestHost.Error("idempotency_conflict", () => ingestion.IngestAsync(request with
        {
            Input = request.Input with { Digest = AscValidation.Digest("different source bytes"u8) }
        }));

        var exact = await RetainedAsync(mcp, first);
        var pageQuery = new AscDocumentQuery("query", StructuredFixture.ReadProfile, EmptyQuery, 1);
        await AscTestHost.Error("version_unavailable", () => exact.QueryAsync(pageQuery));
        var proof = new AscDocumentPublicationRequest("seal", first.Publication.Id, first.Publication.Digest);
        Assert.AreEqual(first.Publication, await exact.SealAsync(proof));
        var retained = await RetainedAsync(mcp, StructuredFixture.PairReceipt());
        Assert.AreEqual(first.Publication, await retained.InspectAsync(proof with { RequestId = "inspect" }));
        foreach (var member in first.Members)
        {
            var record = await retained.GetAsync(new("read", member.RecordId, first.Publication.Digest));
            Assert.AreEqual(member.ContentDigest, AscStructuredEvidence.Digest(record.Value));
        }
        await AscTestHost.Error("version_unavailable", () =>
            retained.GetAsync(new("read", first.Members[0].RecordId, "different-revision")));
        await AscTestHost.Error("forbidden", () => retained.IngestAsync(request));
        await AscTestHost.Error("unsupported_query", () => exact.QueryAsync(pageQuery with
        {
            Query = JsonSerializer.Deserialize<JsonElement>("""{"$expand":"other"}""")
        }));
        var page = await exact.QueryAsync(pageQuery);
        Assert.IsNotNull(page.Cursor);
        Assert.HasCount(1, page.Documents);
        Assert.IsFalse(page.Documents[0].Value.TryGetProperty("discard", out _));

        var empty = await ingestion.IngestAsync(Input("pub-empty", StructuredFixture.Empty) with { NotAfter = request.NotAfter });
        Assert.AreEqual(0, empty.Publication.Count);
        var subsequent = await RetainedAsync(mcp, empty);
        await subsequent.SealAsync(new("seal-empty", empty.Publication.Id, empty.Publication.Digest));
        Assert.IsEmpty((await subsequent.QueryAsync(pageQuery)).Documents);
        await AscTestHost.Error("invalid_reference", () => subsequent.QueryAsync(pageQuery with { Cursor = page.Cursor }));
        var continuation = pageQuery with { Cursor = page.Cursor };
        await AscTestHost.Error("invalid_reference", () => exact.QueryAsync(continuation with { Cursor = page.Cursor + "!" }));
        await AscTestHost.Error("invalid_reference", () => exact.QueryAsync(continuation with { PageSize = 2 }));
        await AscTestHost.Error("invalid_reference", () => exact.QueryAsync(continuation with
        {
            Query = JsonSerializer.SerializeToElement(new { changed = true })
        }));
        await AscTestHost.Error("unsupported_capability", () => exact.QueryAsync(continuation with
        {
            Profile = pageQuery.Profile with { Version = "other" }
        }));
        await AscTestHost.Error("unsupported_capability", () => exact.QueryAsync(continuation with
        {
            Profile = pageQuery.Profile with { ModelDigest = empty.Publication.Digest }
        }));
        var next = await exact.QueryAsync(continuation);
        Assert.HasCount(1, next.Documents);
        Assert.AreNotEqual(page.Documents[0].Id, next.Documents[0].Id);
        CollectionAssert.AreEquivalent(first.Members.Select(member => member.RecordId).ToArray(),
            new[] { page.Documents[0].Id, next.Documents[0].Id });
        access.Revision = "changed";
        await AscTestHost.Error("invalid_reference", () => exact.QueryAsync(continuation));
        access.Revision = "initial";
        clock.Now = clock.Now.AddMinutes(6);
        await AscTestHost.Error("invalid_reference", () => exact.QueryAsync(continuation));
        var live = await exact.QueryAsync(pageQuery);
        Assert.IsNotNull(live.Cursor);
        access.Enabled = false;
        await AscTestHost.Error("forbidden", () => exact.QueryAsync(pageQuery with { Cursor = live.Cursor }));
        access.Enabled = true;
        access.Policy = access.Policy with
        {
            Publish = false,
            Delete = false,
            Put = false,
            DocumentIds = [first.Members[0].RecordId]
        };
        await AscTestHost.Error("forbidden", () => retained.GetAsync(new("read", first.Members[1].RecordId)));
        Assert.AreEqual(first.Members[0].RecordId, (await retained.GetAsync(new("read", first.Members[0].RecordId))).Id);
    }

    [TestMethod]
    public async Task InvalidInputAndForeignTargetsCannotCreateVisibleMembers()
    {
        await using var host = new WebApplicationFactory<StructuredSampleAccess>();
        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            host.Services.GetRequiredService<StructuredSampleAccess>().Token);
        await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new("http://localhost/mcp") }, http));
        var ingestion = await AscDocumentClient.ConnectAsync(mcp, "ascdoc", Store, Target);
        await AscTestHost.Error("invalid_input", () => ingestion.IngestAsync(Input("atomic", """{"items":[{"title":"valid"},{"title":false}]}""")));
        var schemaFailure = await Assert.ThrowsExactlyAsync<AscException>(() =>
            ingestion.IngestAsync(Input("atomic", """{"items":[{}, "fixture-invalid-record"]}""")));
        Assert.AreEqual("schema_validation", schemaFailure.Code);
        Assert.AreEqual(new AscSchemaViolation("/items/1", "type"), schemaFailure.SchemaViolation);
        Assert.DoesNotContain("fixture-invalid-record", schemaFailure.Message);

        await AscTestHost.Error("unsupported_capability", () => ingestion.IngestRelatedAsync(Input("atomic", StructuredFixture.Pair)));
        var valid = await ingestion.IngestAsync(Input("atomic", """{"items":[{"title":"valid"}]}"""));
        Assert.HasCount(1, valid.Members);
        var exact = await RetainedAsync(mcp, valid);
        var proof = new AscDocumentPublicationRequest("seal", valid.Publication.Id, valid.Publication.Digest);
        await AscTestHost.Error("invalid_reference", () => exact.SealAsync(proof with { Digest = valid.MappingDigest }));
        await AscTestHost.Error("forbidden", () => exact.SealAsync(proof with { PublicationId = "other" }));
        await AscTestHost.Error("version_unavailable", () => exact.GetAsync(new("read", valid.Members[0].RecordId)));
        await exact.SealAsync(proof);
        var visible = await exact.QueryAsync(new("query", exact.Description.QueryProfiles[0].Reference, EmptyQuery));
        Assert.AreEqual(valid.Members[0].RecordId, visible.Documents.Single().Id);
        await AscTestHost.Error("forbidden", () => AscDocumentClient.ConnectAsync(mcp, "ascdoc", Store,
            Target with { Target = Target.Target! with { DataSpaceId = "foreign" } }));
        await AscTestHost.Error("forbidden", () => AscDocumentClient.ConnectAsync(mcp, "ascdoc", Store,
            Target with { Collection = "foreign", Target = Target.Target! with { EntitySetId = "foreign" } }));
    }

    [TestMethod]
    public async Task InterruptedInlineIngestionCannotExposeAStagedRecordBeforeExactSeal()
    {
        // Cancel the first seal at the MCP dispatch boundary after the real provider staged the records.
        var interrupt = true;
        await using var application = new WebApplicationFactory<StructuredSampleAccess>();
        await using var host = application.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.PostConfigure<McpServerOptions>(options =>
            {
                var call = options.Handlers.CallToolHandler!;
                options.Handlers.CallToolHandler = async (request, ct) =>
                {
                    var operation = request.Params!.Name["ascdoc_".Length..];
                    if (operation == "seal" && interrupt)
                    {
                        interrupt = false;
                        ct = new CancellationToken(canceled: true);
                    }
                    var result = await call(request, ct);
                    if (operation is "ingest" or "seal" or "inspect" or "get" or "query")
                    {
                        var arguments = JsonSerializer.SerializeToElement(request.Params.Arguments);
                        Assert.IsTrue(JsonSchema.Build(AscDocumentSchemas.Input(operation)).Evaluate(arguments).IsValid, operation);
                        Assert.IsNotNull(result.StructuredContent);
                        Assert.IsTrue(JsonSchema.Build(AscDocumentSchemas.Output(operation))
                            .Evaluate(result.StructuredContent.Value).IsValid, operation);
                    }
                    return result;
                };
            })));
        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            host.Services.GetRequiredService<StructuredSampleAccess>().Token);
        await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new("http://localhost/mcp") }, http));
        var ingestion = await AscDocumentClient.ConnectAsync(mcp, "ascdoc", Store, Target);
        var input = Input("pub-a", StructuredFixture.Pair);
        var invocation = new AscDocumentInvocation<AscStructuredIngest>(Store, Target, input);

        // A truncated inline body must fail at the HTTP/MCP boundary, even with one complete item.
        var message = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "ascdoc_ingest", arguments = invocation }
        }, AscContract.JsonOptions);
        using var upload = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        upload.Headers.Accept.ParseAdd("application/json, text/event-stream");
        upload.Headers.Add("MCP-Protocol-Version", AscContract.McpProtocolVersion);
        upload.Content = new StringContent(message[..message.IndexOf("discard\":2", StringComparison.Ordinal)], Encoding.UTF8, "application/json");
        using var rejected = await http.SendAsync(upload);
        Assert.AreEqual(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
        using var rejectedBody = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.AreEqual(-32600, rejectedBody.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        var exact = await RetainedAsync(mcp, StructuredFixture.PairReceipt());
        var query = new AscDocumentQuery("query", StructuredFixture.ReadProfile, EmptyQuery);
        await AscTestHost.Error("version_unavailable", () => exact.QueryAsync(query));

        var staged = await ingestion.IngestAsync(input);
        var proof = new AscDocumentPublicationRequest("seal", staged.Publication.Id, staged.Publication.Digest);
        await AscTestHost.Error("cancelled", () => exact.SealAsync(proof));
        await AscTestHost.Error("version_unavailable", () => exact.InspectAsync(proof));
        await AscTestHost.Error("version_unavailable", () => exact.GetAsync(new("get", staged.Members[0].RecordId)));
        await AscTestHost.Error("version_unavailable", () => exact.QueryAsync(query));

        var retry = await ingestion.IngestAsync(input);
        Assert.AreEqual(staged.Publication, retry.Publication);
        CollectionAssert.AreEqual(staged.Members.ToArray(), retry.Members.ToArray());
        Assert.AreEqual(staged.Publication, await exact.SealAsync(proof));
        Assert.AreEqual(staged.Publication, await exact.InspectAsync(proof with { RequestId = "inspect" }));
        var row = await exact.GetAsync(new("get", staged.Members[0].RecordId));
        Assert.AreEqual(staged.Members[0].ContentDigest, AscStructuredEvidence.Digest(row.Value));
        Assert.HasCount(2, (await exact.QueryAsync(query)).Documents);
    }

    private static Task<AscDocumentClient> RetainedAsync(McpClient client, AscIngestionReceipt receipt) =>
        AscDocumentClient.ConnectAsync(client, "ascdoc", Store, Target with
        {
            Publication = receipt.Publication.Id,
            PublicationDigest = receipt.Publication.Digest
        });

    private static AscStructuredIngest Input(string id, string json)
    {
        using var document = JsonDocument.Parse(json);
        return new(id, DateTimeOffset.UtcNow.AddMinutes(2), id, document.RootElement.Clone(),
            new("application/json", AscValidation.Digest(Encoding.UTF8.GetBytes(json))));
    }
}
