using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.JsonSchemaToEdm;
using Host = Agentstration.Extensions.PostgreSql.Tests.DocumentConformanceTests.Host;

namespace Agentstration.Extensions.PostgreSql.Tests;

public sealed partial class StructuredPostgreSqlTests
{
    [TestMethod]
    public async Task ChangedGeneratedDefaultAppliesOnlyToTheSelectedReadRevisionAcrossProtectedPages()
    {
        var original = GeneratedBinding();
        var context = Context(original);
        await using var a = await Host.StartAsync(true, structured: context);
        var receipt = await a.Client.IngestAsync(Ingest(LogicalInput("pair")));
        var exact = await ExactAsync(a, context, receipt.Publication);
        var proof = new AscDocumentPublicationRequest("seal", receipt.Publication.Id, receipt.Publication.Digest);
        await exact.SealAsync(proof);
        var queryA = a.Query("""{"$orderby":"title"}""", 1);
        var before = await OriginalPagesAsync();

        var second = Revision("2.0.0", 7);
        await using var b = await Host.StartAsync(true, structured: ReadAs(second));
        var queryB = b.Query("""
            {"$select":"title,rank,label,score,active,published,note","$orderby":"rank,note,title",
             "$filter":"rank eq 7 and active eq true and note eq null"}
            """, 1);
        Assert.AreEqual(second.Model.Digest, queryB.Profile.ModelDigest);
        var first = await b.Client.QueryAsync(queryB);
        Assert.IsNotNull(first.Cursor);

        var third = Revision("3.0.0", 8);
        new CsdlDocumentModel(third).EnsureAdditiveFrom(new(second));
        await using var c = await Host.StartAsync(true, structured: ReadAs(third));
        var queryC = c.Query("""{"$orderby":"rank,title"}""");
        Assert.AreEqual(third.Model.Digest, queryC.Profile.ModelDigest);
        Assert.AreNotEqual(queryB.Profile.ModelDigest, queryC.Profile.ModelDigest);
        var fresh = await c.Client.QueryAsync(queryC);
        Assert.HasCount(2, fresh.Documents);
        Assert.IsTrue(fresh.Documents.All(row => row.Value.GetProperty("rank").GetInt64() == 8));
        await RefusedAsync("invalid_reference", () => b.Client.QueryAsync(queryB with
        {
            Query = Json("""{"$orderby":"title"}"""),
            Cursor = first.Cursor
        }));

        var next = await b.Client.QueryAsync(queryB with { Cursor = first.Cursor });
        Assert.IsNull(next.Cursor);
        var continued = new[] { first.Documents.Single(), next.Documents.Single() };
        CollectionAssert.AreEqual(before.Select(row => row.Id).ToArray(), continued.Select(row => row.Id).ToArray());
        foreach (var row in continued)
        {
            Assert.AreEqual(7L, row.Value.GetProperty("rank").GetInt64());
            Assert.AreEqual("valid", row.Value.GetProperty("label").GetString());
            Assert.AreEqual(12.125m, row.Value.GetProperty("score").GetDecimal());
            Assert.IsTrue(row.Value.GetProperty("active").GetBoolean());
            Assert.AreEqual("2026-03-01T10:20:30.123+01:00", row.Value.GetProperty("published").GetString());
            Assert.AreEqual(JsonValueKind.Null, row.Value.GetProperty("note").ValueKind);
        }
        var totals = await b.Client.QueryAsync(b.Query("""{"$apply":"aggregate(rank with sum as Total)"}"""));
        Assert.AreEqual(14L, totals.Groups.Single().GetProperty("Total").GetInt64());

        Assert.AreEqual(receipt.Publication, await exact.InspectAsync(proof));
        foreach (var (prior, current) in before.Zip(await OriginalPagesAsync()))
        {
            Assert.AreEqual(prior.Id, current.Id);
            Assert.AreEqual(prior.Revision, current.Revision);
            Assert.IsTrue(JsonElement.DeepEquals(prior.Value, current.Value));
            Assert.IsFalse(current.Value.TryGetProperty("rank", out _));
            Assert.AreEqual(receipt.Members.Single(member => member.RecordId == current.Id).ContentDigest,
                AscStructuredEvidence.Digest(current.Value));
        }

        async Task<AscDocument[]> OriginalPagesAsync()
        {
            var one = await exact.QueryAsync(queryA);
            Assert.IsNotNull(one.Cursor);
            var two = await exact.QueryAsync(queryA with { Cursor = one.Cursor });
            Assert.IsNull(two.Cursor);
            return [one.Documents.Single(), two.Documents.Single()];
        }

        AscDocumentContext ReadAs(AscModelBinding model) => Retained(context, receipt.Publication) with
        {
            ModelBinding = model with { PublishedModel = original.Model },
            Selection = Retained(context, receipt.Publication).Selection with { Target = model.Target }
        };

        AscModelBinding Revision(string version, int rank)
        {
            var source = Json($$$"""
                {"type":"object","required":["title"],"properties":{
                  "title":{"type":"string"},"rank":{"type":"integer","default":{{{rank}}}},
                  "label":{"type":"string","default":"valid"},"score":{"type":"number","default":12.125},
                  "active":{"type":"boolean","default":true},"note":{"type":"string"},
                  "published":{"type":"string","format":"date-time","default":"2026-03-01T10:20:30.123+01:00"}
                }}
                """);
            var converted = JsonSchemaConverter.Convert(source, new("", [new("title"), new("rank"), new("label"),
                new("score"), new("active"), new("note"), new("published")]), new(JsonSchemaConverter.Draft202012));
            Assert.IsTrue(converted.Succeeded);
            var model = Native(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, converted.Csdl!.Value) with { Version = version };
            return new(original.Target with { AdoptionId = version, ModelDigest = model.Digest }, original.EntitySetName, model);
        }
    }

    [TestMethod]
    public async Task ExplicitRemappingPreservesStoredZeroNullAndAbsenceWhenADefaultChanges()
    {
        var target = Binding().Target;
        var a = Generate("A", 7, includeRank: false);
        var b = Generate("B", 7, includeRank: true);
        var c = Generate("C", 8, includeRank: true);
        new CsdlDocumentModel(b).EnsureAdditiveFrom(new(a));
        new CsdlDocumentModel(c).EnsureAdditiveFrom(new(b));
        var context = Context(a);
        var input = Ingest("""{"items":[{"title":"a","rank":0},{"title":"b","rank":null},{"title":"c"}]}""");
        var first = new PostgreSqlDocumentProvider(Connection(), a);
        await first.InitializeAsync(default);
        var original = await first.PrepareAsync(context, await PrepareAsync(first, context, input), default);
        var exact = Retained(context, original);
        await first.SealAsync(exact, new("seal-a", original.Id, original.Digest), default);
        var query = new AscDocumentQuery("query", first.QueryProfiles.Single().Reference, Json("""{"$orderby":"title"}"""));
        Assert.IsTrue((await first.QueryAsync(exact, query, null, default)).Documents.All(row => !row.Value.TryGetProperty("rank", out _)));

        var second = new PostgreSqlDocumentProvider(Connection(), b);
        var writing = Context(b) with { Store = context.Store };
        var invalid = Ingest("""{"items":[{"title":"bad","rank":"7"}]}""");
        await RefusedAsync("schema_validation", () => second.MaterializeAsync(writing, invalid, default).AsTask());
        var revised = input with { PublicationId = "second", RequestId = "ingest-b" };
        var published = await second.PrepareAsync(writing, await PrepareAsync(second, writing, revised), default);
        var retained = Retained(writing, published);
        await second.SealAsync(retained, new("seal-b", published.Id, published.Digest), default);
        var rows = (await second.QueryAsync(retained, query with { Profile = second.QueryProfiles.Single().Reference }, null, default)).Documents;
        Assert.AreEqual(0L, rows[0].Value.GetProperty("rank").GetInt64());
        Assert.AreEqual(JsonValueKind.Null, rows[1].Value.GetProperty("rank").ValueKind);
        Assert.IsFalse(rows[2].Value.TryGetProperty("rank", out _));

        var read = new AscModelBinding(c.Target, c.EntitySetName, c.Model) { PublishedModel = b.Model };
        var later = new PostgreSqlDocumentProvider(Connection(), read);
        var historical = retained with { ModelBinding = read, Selection = retained.Selection with { Target = read.Target } };
        var profile = later.QueryProfiles.Single().Reference;
        var effective = (await later.QueryAsync(historical, query with { Profile = profile }, null, default)).Documents;
        Assert.AreEqual(0L, effective[0].Value.GetProperty("rank").GetInt64());
        Assert.AreEqual(JsonValueKind.Null, effective[1].Value.GetProperty("rank").ValueKind);
        Assert.AreEqual(8L, effective[2].Value.GetProperty("rank").GetInt64());
        Assert.AreEqual(original, await first.InspectAsync(exact, new("inspect", original.Id, original.Digest), default));
        Assert.IsFalse((await second.GetAsync(retained, new("get", rows[2].Id), default)).Value.TryGetProperty("rank", out _));

        AscModelBinding Generate(string version, int rank, bool includeRank)
        {
            var schema = Json($$$"""
                {"type":"object","properties":{"items":{"type":"array","items":{
                  "type":"object","required":["title"],"properties":{
                    "title":{"type":"string"},"rank":{"type":["integer","null"],"default":{{{rank}}}}
                  }
                } } } }
                """);
            var converted = JsonSchemaConverter.Convert(schema, new("/items", includeRank
                ? [new("title"), new("rank")] : [new("title")]), new(JsonSchemaConverter.Draft202012));
            Assert.IsTrue(converted.Succeeded);
            var model = Native(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, converted.Csdl!.Value) with { Version = version };
            return new(target with { AdoptionId = version, ModelDigest = model.Digest }, converted.Mapping!.TargetEntitySet,
                model, Native("json-schema", "2020-12", schema),
                Native("structural-selection", "1", JsonSerializer.SerializeToElement(converted.Mapping, JsonSerializerOptions.Web)),
                CsdlDocumentModel.Ingestion);
        }
    }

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
