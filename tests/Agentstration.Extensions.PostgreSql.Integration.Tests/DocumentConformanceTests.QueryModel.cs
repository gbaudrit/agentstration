using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;

namespace Agentstration.Extensions.PostgreSql.Tests;

public sealed partial class DocumentConformanceTests
{
    [TestMethod]
    public async Task ArrayPredicatesSelectWholeEnvelopesWhileRecordQueriesFilterIndividualItems()
    {
        var record = Json("""
            {"id":"fixture-alert","titre":"Synthetic notification","debut":"2026-11-10T08:00:00+00:00",
            "fin":"2026-11-17T18:00:00+00:00","status":"EN COURS","lieu_nom_complet":"Fixture place",
            "lieu_ville":"Fixture city","importance":"haute"}
            """);
        await using (var envelopes = await Host.StartAsync(false, schema: AlertEnvelopeModel))
        {
            var value = JsonSerializer.Serialize(new { total_count = 1, results = new[] { record } });
            await envelopes.Client.PutAsync(envelopes.Put("envelope", value));
            await Error("unsupported_query", () => envelopes.Client.QueryAsync(envelopes.Query(AlertQuery)));
            var selected = await envelopes.Client.QueryAsync(envelopes.Query("""{"$filter":"results/any(a: a/status eq 'EN COURS')"}"""));
            Assert.HasCount(1, selected.Documents);
            Assert.AreEqual(1, selected.Documents.Single().Value.GetProperty("results").GetArrayLength());
        }
        await using var records = await Host.StartAsync(false, schema: AlertRecordModel);
        await records.Client.PutAsync(records.Put("record", record.GetRawText()));
        Assert.IsEmpty((await records.Client.QueryAsync(records.Query(AlertQuery))).Documents);
        var correctStatus = await records.Client.QueryAsync(records.Query(AlertQuery.Replace("'open'", "'EN COURS'", StringComparison.Ordinal)));
        Assert.AreEqual("fixture-alert", correctStatus.Documents.Single().Value.GetProperty("id").GetString());
        Assert.IsFalse(correctStatus.Documents.Single().Value.TryGetProperty("results", out _));
    }
}
