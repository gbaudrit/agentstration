using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Asc.Samples.StructuredDocuments;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Agentstration.Asc.Tests;

[TestClass]
public sealed class AscStructuredConformanceTests
{
    private static readonly AscDocumentSelection Target = new("sample") { Target = StructuredSampleAccess.ModelBinding.Target };
    private static readonly AscStoreRef Store = StructuredSampleAccess.Store;
    private static readonly JsonElement EmptyQuery = JsonSerializer.SerializeToElement(new { });

    [TestMethod]
    public void ProtectedBindingRoundTripsWithoutIngestionDefinitions()
    {
        var binding = StructuredSampleAccess.ModelBinding with { Source = null, Mapping = null, IngestionProfile = null };
        var materialized = AscValidation.Parse<AscModelBinding>(JsonSerializer.SerializeToElement(binding, AscContract.JsonOptions));
        AscStructuredEvidence.ValidateBinding(materialized, Target);
        Assert.AreEqual(binding.Model.Digest, materialized.Model.Digest);
        Assert.IsNull(materialized.Mapping);
    }

    [TestMethod]
    public async Task MaterializesSelectedRowsWithExactReceiptsAndHistoricalContinuation()
    {
        await using var host = new WebApplicationFactory<StructuredSampleAccess>();
        using var http = host.CreateClient();
        var access = host.Services.GetRequiredService<StructuredSampleAccess>();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access.Token);
        await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new("http://localhost/mcp") }, http));
        var ingestion = await AscDocumentClient.ConnectAsync(mcp, "ascdoc", Store, Target);
        Assert.IsTrue((await ingestion.CheckModelAsync("check")).Accepted);
        var request = Input("pub-a", """{"items":[{"title":"A","discard":1},{"title":"B","discard":2}]}""");
        var first = await ingestion.IngestAsync(request);
        var replay = await ingestion.IngestAsync(request);
        Assert.AreEqual(first.Publication, replay.Publication);
        CollectionAssert.AreEqual(first.Members.ToArray(), replay.Members.ToArray());
        Assert.AreEqual(2, first.Publication.Count);
        await AscTestHost.Error("idempotency_conflict", () => ingestion.IngestAsync(request with
        {
            Input = request.Input with { Digest = AscValidation.Digest("different source bytes"u8) }
        }));

        var exact = await RetainedAsync(mcp, first);
        var pageQuery = new AscDocumentQuery("query", exact.Description.QueryProfiles[0].Reference, EmptyQuery, 1);
        await AscTestHost.Error("version_unavailable", () => exact.QueryAsync(pageQuery));
        await exact.SealAsync(new("seal", first.Publication.Id, first.Publication.Digest));
        var page = await exact.QueryAsync(pageQuery);
        Assert.IsNotNull(page.Cursor);
        Assert.HasCount(1, page.Documents);
        Assert.IsFalse(page.Documents[0].Value.TryGetProperty("discard", out _));

        var empty = await ingestion.IngestAsync(Input("pub-empty", """{"items":[]}"""));
        Assert.AreEqual(0, empty.Publication.Count);
        var subsequent = await RetainedAsync(mcp, empty);
        await subsequent.SealAsync(new("seal-empty", empty.Publication.Id, empty.Publication.Digest));
        Assert.IsEmpty((await subsequent.QueryAsync(pageQuery)).Documents);
        await AscTestHost.Error("invalid_reference", () => subsequent.QueryAsync(pageQuery with { Cursor = page.Cursor }));
        var next = await exact.QueryAsync(pageQuery with { Cursor = page.Cursor });
        Assert.HasCount(1, next.Documents);
        Assert.AreNotEqual(page.Documents[0].Id, next.Documents[0].Id);
        access.Enabled = false;
        await AscTestHost.Error("forbidden", () => exact.QueryAsync(pageQuery with { Cursor = page.Cursor }));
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

        var valid = await ingestion.IngestAsync(Input("atomic", """{"items":[{"title":"valid"}]}"""));
        Assert.HasCount(1, valid.Members);
        await AscTestHost.Error("forbidden", () => AscDocumentClient.ConnectAsync(mcp, "ascdoc", Store,
            Target with { Target = Target.Target! with { DataSpaceId = "foreign" } }));
        await AscTestHost.Error("forbidden", () => AscDocumentClient.ConnectAsync(mcp, "ascdoc", Store,
            Target with { Collection = "foreign", Target = Target.Target! with { EntitySetId = "foreign" } }));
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
