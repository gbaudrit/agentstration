using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Asc.OData;
using Agentstration.JsonSchemaToEdm;
using Npgsql;
using Host = Agentstration.Extensions.PostgreSql.Tests.DocumentConformanceTests.Host;

namespace Agentstration.Extensions.PostgreSql.Tests;

public sealed partial class StructuredPostgreSqlTests
{
    [TestMethod]
    public async Task GeneratedKeysAndExactEvidenceSurviveAnUnacknowledgedSealAndConcurrentReplay()
    {
        var binding = GeneratedBinding() with
        {
            Adaptation = Native("fixture", "1", Json("""{"transform":"rss-to-items"}"""))
        };
        var context = Context(binding);
        // Only logical JSON and the original source evidence cross the provider boundary.
        var request = Ingest(LogicalInput("pair")) with
        {
            Input = new("application/rss+xml", AscValidation.Digest("<rss><item>A</item><item>B</item></rss>"u8),
                binding.Adaptation.Digest)
        };
        AscIngestionReceipt staged;
        using var loss = new LoseSealResponse();
        await using (var original = await Host.StartAsync(true, structured: context, handler: loss))
        {
            Assert.IsTrue((await original.Client.CheckModelAsync("check")).Accepted);
            staged = await original.Client.IngestAsync(request);
            AssertPair(staged, binding, request);
            var retained = await ExactAsync(original, context, staged.Publication);
            var before = new AscDocumentQuery("before", retained.Description.QueryProfiles.Single().Reference, Json("{}"));
            await RefusedAsync("version_unavailable", () => retained.QueryAsync(before));
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                retained.SealAsync(new("seal", staged.Publication.Id, staged.Publication.Digest)));
            Assert.IsTrue(loss.Dropped);
        }

        await using var recovered = await Host.StartAsync(true, structured: context);
        var retries = await Task.WhenAll(recovered.Client.IngestAsync(request), recovered.Client.IngestAsync(request));
        foreach (var replay in retries)
        {
            Assert.AreEqual(staged.Publication, replay.Publication);
            Assert.AreEqual(staged.Input, replay.Input);
            CollectionAssert.AreEqual(staged.Members.ToArray(), replay.Members.ToArray());
        }
        var exact = await ExactAsync(recovered, context, retries[0].Publication);
        var proof = new AscDocumentPublicationRequest("seal", staged.Publication.Id, staged.Publication.Digest);
        Assert.AreEqual(staged.Publication, await exact.InspectAsync(proof));
        Assert.AreEqual(staged.Publication, await exact.SealAsync(proof));
        var profile = SharedFixture.GetProperty("readProfile").Deserialize<AscQueryProfileReference>(AscContract.JsonOptions)!;
        Assert.AreEqual(profile with { ModelDigest = binding.Target.ModelDigest }, exact.Description.QueryProfiles.Single().Reference);
        var query = new AscDocumentQuery("query", exact.Description.QueryProfiles.Single().Reference,
            Json("""{"$orderby":"title"}"""), 1);
        var page = await exact.QueryAsync(query);
        Assert.IsNotNull(page.Cursor);

        var newer = await recovered.Client.IngestAsync(Ingest(LogicalInput("empty")) with
        {
            RequestId = "new",
            PublicationId = "empty",
            Input = request.Input with { Digest = AscValidation.Digest("<rss/>"u8) }
        });
        var empty = await ExactAsync(recovered, context, newer.Publication);
        await empty.SealAsync(new("seal-empty", newer.Publication.Id, newer.Publication.Digest));
        Assert.IsEmpty((await empty.QueryAsync(query)).Documents);
        await RefusedAsync("invalid_reference", () => empty.QueryAsync(query with { Cursor = page.Cursor }));
        var next = await exact.QueryAsync(query with { Cursor = page.Cursor });
        Assert.IsNull(next.Cursor);
        var rows = new[] { page.Documents.Single(), next.Documents.Single() };
        CollectionAssert.AreEqual(new[] { "A", "B" }, rows.Select(row => row.Value.GetProperty("title").GetString()).ToArray());
        Assert.AreNotEqual(rows[0].Value.GetProperty("Id").GetGuid(), rows[1].Value.GetProperty("Id").GetGuid());
        foreach (var row in rows)
        {
            Assert.IsFalse(row.Value.TryGetProperty("discard", out _));
            Assert.AreEqual(row.Id, AscStructuredEvidence.Digest(row.Value.GetProperty("Id")));
            var member = staged.Members.Single(item => item.RecordId == row.Id);
            Assert.AreEqual(AscStructuredEvidence.Digest(row.Value), member.ContentDigest);
            var retained = await exact.GetAsync(new("get", member.RecordId));
            Assert.IsTrue(JsonElement.DeepEquals(row.Value, retained.Value));
        }
    }

    [TestMethod]
    public async Task BusinessKeyFailuresLeaveNoStagedDataAndTheSameKeyIsIsolatedBySpace()
    {
        var binding = GeneratedBinding("title");
        var first = Context(binding);
        await using var host = await Host.StartAsync(true, structured: first);
        await RefusedAsync("invalid_input", () => host.Client.IngestAsync(Ingest("""{"items":[{"title":"A"},{"title":"A"}]}""")));
        await RefusedAsync("schema_validation", () => host.Client.IngestAsync(Ingest("""{"items":[{"title":"A"},{"title":null}]}""")));
        await AssertNoPublicationAsync(first, "publication");
        var a = await host.Client.IngestAsync(Ingest(LogicalInput("pair")));
        var readA = await ExactAsync(host, first, a.Publication);
        await readA.SealAsync(new("seal", a.Publication.Id, a.Publication.Digest));

        var other = binding with { Target = binding.Target with { DataSpaceId = Guid.NewGuid().ToString("N") } };
        var second = Context(other) with { Store = first.Store };
        var provider = new PostgreSqlDocumentProvider(Connection(), other);
        var request = Ingest("""{"items":[{"title":"A"}]}""");
        var prepared = await PrepareAsync(provider, second, request);
        Assert.AreEqual(a.Members[0].RecordId, prepared.Documents.Single().Id);
        var b = await provider.PrepareAsync(second, prepared, default);
        second = Retained(second, b);
        await provider.SealAsync(second, new("seal", b.Id, b.Digest), default);
        var query = new AscDocumentQuery("query", provider.QueryProfiles.Single().Reference, Json("{}"));
        Assert.HasCount(2, (await readA.QueryAsync(query)).Documents);
        Assert.HasCount(1, (await provider.QueryAsync(second, query, null, default)).Documents);

        var recreated = other with { Target = other.Target with { DataSpaceId = Guid.NewGuid().ToString("N") } };
        var newContext = Retained(Context(recreated) with { Store = first.Store }, b);
        var newProvider = new PostgreSqlDocumentProvider(Connection(), recreated);
        await RefusedAsync("version_unavailable", () => newProvider.QueryAsync(newContext, query, null, default).AsTask());
        foreach (var wrong in new[]
        {
            second with { Store = second.Store with { StoreId = Guid.NewGuid().ToString("N") } },
            second with { Selection = second.Selection with { Publication = "other" } },
            Retained(second, a.Publication)
        })
            await RefusedAsync("version_unavailable", () => provider.QueryAsync(wrong, query, null, default).AsTask());
        var wrongSet = other with { Target = other.Target with { EntitySetId = "other" } };
        var setContext = Retained(Context(wrongSet) with { Store = second.Store }, b);
        await RefusedAsync("version_unavailable", () =>
            new PostgreSqlDocumentProvider(Connection(), wrongSet).QueryAsync(setContext, query, null, default).AsTask());
    }

    [TestMethod]
    public async Task CancellationAfterFirstInsertRollsBackAndAllowsTheOriginalRequestToResume()
    {
        var binding = GeneratedBinding();
        var provider = new PostgreSqlDocumentProvider(Connection(), binding);
        await provider.InitializeAsync(default);
        using var interrupted = new CancellationTokenSource();
        var context = Context(binding) with
        {
            ReportPublicationProgress = async (count, _, _) =>
            {
                if (count == 1) await interrupted.CancelAsync();
            }
        };
        var prepare = await PrepareAsync(provider, context, Ingest(LogicalInput("pair")));
        await Assert.ThrowsAsync<OperationCanceledException>(() => provider.PrepareAsync(context, prepare, interrupted.Token).AsTask());
        Assert.IsTrue(interrupted.IsCancellationRequested);
        await AssertNoPublicationAsync(context, prepare.PublicationId);
        var resumed = context with { ReportPublicationProgress = null };
        var publications = await Task.WhenAll(provider.PrepareAsync(resumed, prepare, default).AsTask(),
            provider.PrepareAsync(resumed, prepare, default).AsTask());
        Assert.AreEqual(publications[0], publications[1]);
        Assert.AreEqual(2, publications[0].Count);
        var exact = Retained(resumed, publications[0]);
        await provider.SealAsync(exact, new("seal", publications[0].Id, publications[0].Digest), default);
        var query = new AscDocumentQuery("query", provider.QueryProfiles.Single().Reference, Json("{}"));
        Assert.HasCount(2, (await provider.QueryAsync(exact, query, null, default)).Documents);
    }

    private sealed class LoseSealResponse : DelegatingHandler
    {
        public bool Dropped { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var seal = request.Content is { } content &&
                (await content.ReadAsStringAsync(cancellationToken)).Contains("ascdoc_seal", StringComparison.Ordinal);
            var response = await base.SendAsync(request, cancellationToken);
            if (!seal) return response;
            using (response)
            {
                response.EnsureSuccessStatusCode();
                // Wait for the real MCP server to finish before simulating a lost acknowledgement.
                await response.Content.CopyToAsync(Stream.Null, cancellationToken);
                Dropped = true;
                throw new HttpRequestException("Lost seal response.");
            }
        }
    }

    private static AscModelBinding GeneratedBinding(string? businessKey = null)
    {
        var source = Json("""
            {"type":"object","required":["items"],"properties":{
              "items":{"type":"array","items":{"type":"object","required":["title"],"properties":{
                "title":{"type":"string"},"discard":{"type":"integer"}}}}
            }}
            """);
        var converted = JsonSchemaConverter.Convert(source, new("/items", [new("title")]),
            new(JsonSchemaConverter.Draft202012, BusinessKeySourceName: businessKey));
        Assert.IsTrue(converted.Succeeded);
        var model = Native(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, converted.Csdl!.Value);
        return new(new(Guid.NewGuid().ToString("N"), "records", "revision", model.Digest),
            converted.Mapping!.TargetEntitySet, model, Native("json-schema", "2020-12", source),
            Native("structural-selection", "1", JsonSerializer.SerializeToElement(converted.Mapping, JsonSerializerOptions.Web)),
            CsdlDocumentModel.Ingestion);
    }

    private static Task<AscDocumentClient> ExactAsync(Host host, AscDocumentContext context, AscDocumentPublication publication) =>
        AscDocumentClient.ConnectAsync(host.Mcp, "ascdoc", context.Store, Retained(context, publication).Selection);

    private static async Task RefusedAsync(string expected, Func<Task> operation)
    {
        var error = await Assert.ThrowsAsync<AscException>(operation);
        Assert.AreEqual(expected, error.Code, error.Message);
    }

    private static string Connection()
    {
        var connection = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES");
        if (string.IsNullOrWhiteSpace(connection))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_ASC_POSTGRES for the local PostgreSQL lane.");
        return connection;
    }

    private static async Task AssertNoPublicationAsync(AscDocumentContext context, string id)
    {
        await using var connection = new NpgsqlConnection(Connection());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM asc_jsonb.documents WHERE space_id=@space AND publication_id=@publication)
                 + (SELECT count(*) FROM asc_jsonb.publications WHERE space_id=@space AND publication_id=@publication)
                 + (SELECT count(*) FROM asc_jsonb.related_groups WHERE space_id=@space AND publication_id=@publication)
            """, connection);
        command.Parameters.AddWithValue("space", context.Selection.Target!.DataSpaceId);
        command.Parameters.AddWithValue("publication", id);
        Assert.AreEqual(0L, await command.ExecuteScalarAsync());
    }

    private static readonly JsonElement SharedFixture = JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "StructuredFixture.json")));

    private static string LogicalInput(string name) => JsonSerializer.Serialize(SharedFixture.GetProperty(name));

    private static void AssertPair(AscIngestionReceipt receipt, AscModelBinding binding, AscStructuredIngest request)
    {
        // The same logical input has one contract across different models, keys and input evidence.
        var sample = SharedFixture.GetProperty("receipt").Deserialize<AscIngestionReceipt>(AscContract.JsonOptions)!;
        Assert.AreEqual(sample.LogicalDigest, receipt.LogicalDigest);
        Assert.AreEqual(sample.Publication.Contract, receipt.Publication.Contract);
        Assert.AreEqual(sample.Publication.Count, receipt.Publication.Count);
        Assert.AreEqual(binding.Target, receipt.Target);
        Assert.AreEqual(binding.Source!.Digest, receipt.SourceDigest);
        Assert.AreEqual(binding.Mapping!.Digest, receipt.MappingDigest);
        Assert.AreEqual(binding.IngestionProfile, receipt.Profile);
        Assert.AreEqual(request.Input, receipt.Input);
        Assert.AreEqual(AscStructuredEvidence.Digest(request.LogicalData), receipt.LogicalDigest);
        Assert.AreEqual(AscDocuments.PublicationContract, receipt.Publication.Contract);
        Assert.AreEqual(request.PublicationId, receipt.Publication.Id);
        Assert.AreEqual(binding.Target.ModelDigest, receipt.Publication.SchemaDigest);
        Assert.AreEqual(2, receipt.Publication.Count);
        Assert.HasCount(2, receipt.Members);
        Assert.AreNotEqual(receipt.Members[0].RecordId, receipt.Members[1].RecordId);
        Assert.IsTrue(receipt.Members.All(member => member.EntitySetId == binding.Target.EntitySetId));
    }
}
