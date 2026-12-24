using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;

namespace Agentstration.Extensions.PostgreSql.Tests;

public sealed partial class StructuredPostgreSqlTests
{
    [TestMethod]
    public async Task HistoricalPagesPreserveExplicitNullAndApplyOnlyMissingDefaultsWithoutRewritingThePublication()
    {
        var binding = Binding();
        var source = binding.Source!;
        binding = binding with
        {
            Source = Native(source.Format, source.Dialect, Json(source.Content.GetRawText().Replace(
                "\"type\":\"integer\"", "\"type\":[\"integer\",\"null\"]", StringComparison.Ordinal)))
        };
        var original = new PostgreSqlDocumentProvider(Connection(), binding);
        await original.InitializeAsync(default);
        var context = Context(binding);
        var input = Ingest("""{"items":[{"title":"b","score":null},{"title":"a","score":null},{"title":"c","score":6}]}""");
        var prepared = await PrepareAsync(original, context, input);
        var publication = await original.PrepareAsync(context, prepared, default);
        context = Retained(context, publication);
        await original.SealAsync(context, new("seal", publication.Id, publication.Digest), default);
        var explicitNull = prepared.Documents.First().Id;
        var before = await original.GetAsync(context, new("before", explicitNull), default);
        Assert.AreEqual(JsonValueKind.Null, before.Value.GetProperty("score").ValueKind);
        Assert.IsFalse(before.Value.TryGetProperty("rank", out _));
        Assert.IsFalse(before.Value.TryGetProperty("note", out _));

        var definition = Json(Definition.GetRawText().Replace("\"title\":", """
            "rank":{"$Type":"Edm.Int64","$DefaultValue":7},"note":{"$Type":"Edm.String","$Nullable":true},"title":
            """, StringComparison.Ordinal));
        var model = Native(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, definition);
        var newer = new AscModelBinding(binding.Target with { AdoptionId = "second", ModelDigest = model.Digest },
            binding.EntitySetName, model, null, null, null)
        { PublishedModel = binding.Model };
        var evolved = new PostgreSqlDocumentProvider(Connection(), newer);
        var historical = context with { Selection = context.Selection with { Target = newer.Target }, ModelBinding = newer };
        var profile = evolved.QueryProfiles.Single().Reference;
        const string filter = "rank eq 7 and score eq null and note eq null";
        var query = new AscDocumentQuery("query", profile, Json($$"""
            {"$select":"title,rank,score,note","$filter":"{{filter}}","$orderby":"rank,score,title"}
            """), 1);
        var first = await evolved.QueryAsync(historical, query, null, default);
        Assert.IsNotNull(first.Position);
        var restarted = new PostgreSqlDocumentProvider(Connection(), newer);
        var second = await restarted.QueryAsync(historical, query, first.Position, default);
        Assert.IsNull(second.Position);
        var rows = new[] { first.Documents.Single().Value, second.Documents.Single().Value };
        CollectionAssert.AreEqual(new[] { "a", "b" }, rows.Select(row => row.GetProperty("title").GetString()).ToArray());
        foreach (var row in rows)
        {
            Assert.AreEqual(7L, row.GetProperty("rank").GetInt64());
            Assert.AreEqual(JsonValueKind.Null, row.GetProperty("note").ValueKind);
            Assert.AreEqual(JsonValueKind.Null, row.GetProperty("score").ValueKind);
        }
        var totals = await restarted.QueryAsync(historical, new("total", profile, Json($$"""
            {"$filter":"{{filter}}","$apply":"aggregate(rank with sum as Total)"}
            """), 5), null, default);
        Assert.AreEqual(14L, totals.Groups.Single().GetProperty("Total").GetInt64());

        var after = await original.GetAsync(context, new("after", explicitNull), default);
        Assert.AreEqual(before.Revision, after.Revision);
        Assert.IsTrue(JsonElement.DeepEquals(before.Value, after.Value));
        Assert.AreEqual(publication, await original.InspectAsync(context, new("inspect", publication.Id, publication.Digest), default));
    }
}
