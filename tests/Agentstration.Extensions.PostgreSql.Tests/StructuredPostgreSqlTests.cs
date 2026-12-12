using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.Extensions.PostgreSql;

namespace Agentstration.Extensions.PostgreSql.Tests;

[TestClass]
public sealed class StructuredPostgreSqlTests
{
    private static readonly JsonElement Definition = Json("""
        {
          "$Version":"4.01","$EntityContainer":"Fixture.Container",
          "Fixture":{
            "Entry":{"$Kind":"EntityType","$Key":["Id"],"Id":{"$Type":"Edm.Guid"},
              "title":{"$Type":"Edm.String"},"score":{"$Type":"Edm.Int64","$Nullable":true}},
            "Container":{"$Kind":"EntityContainer","Entries":{"$Collection":true,"$Type":"Fixture.Entry"}}
          }
        }
        """);

    [TestMethod]
    public async Task MapsCsdLWithStableKeysAndRejectsInvalidDomain()
    {
        var binding = Binding();
        var provider = new PostgreSqlDocumentProvider("", binding);
        var context = Context(binding);
        var input = Ingest("""{"items":[{"title":"first","score":123},{"title":"next","discard":true}]}""");
        var first = await provider.MaterializeAsync(context, input, default);
        var replay = await provider.MaterializeAsync(context, input, default);
        Assert.HasCount(2, first);
        Assert.AreEqual(first[0].Id, replay[0].Id);
        Assert.AreNotEqual(first[0].Id, first[1].Id);
        Assert.IsTrue(first[0].Value.GetProperty("Id").TryGetGuid(out _));
        Assert.IsFalse(first[1].Value.TryGetProperty("discard", out _));
        var error = await Assert.ThrowsAsync<AscException>(async () =>
            await provider.MaterializeAsync(context, Ingest("""{"items":[{"title":"bad","score":9223372036854775808}]}"""), default));
        Assert.AreEqual("invalid_input", error.Code);
    }

    [TestMethod]
    public async Task PostgreSqlKeepsSpacesAndEmptyPublicationsIndependent()
    {
        var connection = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES");
        if (string.IsNullOrEmpty(connection))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_ASC_POSTGRES for the local PostgreSQL lane.");
        var first = Binding();
        var second = first with { Target = first.Target with { DataSpaceId = Guid.NewGuid().ToString("N") } };
        var firstProvider = new PostgreSqlDocumentProvider(connection, first);
        var secondProvider = new PostgreSqlDocumentProvider(connection, second);
        await firstProvider.InitializeAsync(default);
        var a = Context(first);
        var b = Context(second) with { Store = a.Store };
        var firstRequest = Ingest("""{"items":[{"title":"a"},{"title":"b","score":12}]}""");
        var nextRequest = Ingest("""{"items":[]}""");
        var aStage = await firstProvider.PrepareAsync(a, await PrepareAsync(firstProvider, a, firstRequest), default);
        var bStage = await secondProvider.PrepareAsync(b, await PrepareAsync(secondProvider, b, nextRequest), default);
        a = Retained(a, aStage);
        b = Retained(b, bStage);
        await firstProvider.SealAsync(a, new("seal", aStage.Id, aStage.Digest), default);
        await secondProvider.SealAsync(b, new("seal", bStage.Id, bStage.Digest), default);
        var query = new AscDocumentQuery("query", firstProvider.QueryProfiles.Single().Reference,
            Json("""{"$orderby":"score"}"""), 1);
        var page = await firstProvider.QueryAsync(a, query, null, default);
        Assert.AreEqual("a", page.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsNotNull(page.Position);
        var next = await firstProvider.QueryAsync(a, query, page.Position, default);
        Assert.AreEqual("b", next.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsEmpty((await secondProvider.QueryAsync(b, query, null, default)).Documents);
        var wrong = await Assert.ThrowsAsync<AscException>(async () =>
            await secondProvider.InspectAsync(b, new("inspect", aStage.Id, aStage.Digest), default));
        Assert.AreEqual("version_unavailable", wrong.Code);
    }

    [TestMethod]
    public async Task NewerModelUsesTheSameEffectiveDefaultsForProjectionFilterSortAndAggregates()
    {
        var connection = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES");
        if (string.IsNullOrEmpty(connection))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_ASC_POSTGRES for the local PostgreSQL lane.");
        var binding = Binding();
        var original = new PostgreSqlDocumentProvider(connection, binding);
        await original.InitializeAsync(default);
        var context = Context(binding);
        var request = Ingest("""{"items":[{"title":"x"},{"title":"y"},{"title":"z"}]}""");
        var publication = await original.PrepareAsync(context, await PrepareAsync(original, context, request), default);
        context = Retained(context, publication);
        await original.SealAsync(context, new("seal", publication.Id, publication.Digest), default);
        var content = Json(Definition.GetRawText().Replace(
            "\"title\":{\"$Type\":\"Edm.String\"}",
            "\"rank\":{\"$Type\":\"Edm.Int64\",\"$DefaultValue\":7},\"title\":{\"$Type\":\"Edm.String\"}", StringComparison.Ordinal));
        var model = Native(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, content);
        var newer = new AscModelBinding(binding.Target with { AdoptionId = "updated", ModelDigest = model.Digest },
            binding.EntitySetName, model, null, null, null)
        { PublishedModel = binding.Model };
        var evolved = new PostgreSqlDocumentProvider(connection, newer);
        var historical = context with { Selection = context.Selection with { Target = newer.Target }, ModelBinding = newer };
        var profile = evolved.QueryProfiles.Single().Reference;
        var query = new AscDocumentQuery("query", profile,
            Json("""{"$select":"title,rank","$filter":"rank eq 7","$orderby":"rank,title"}"""), 1);
        var first = await evolved.QueryAsync(historical, query, null, default);
        Assert.AreEqual(7L, first.Documents.Single().Value.GetProperty("rank").GetInt64());
        Assert.AreEqual("x", first.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsNotNull(first.Position);
        var second = await evolved.QueryAsync(historical, query, first.Position, default);
        Assert.AreEqual("y", second.Documents.Single().Value.GetProperty("title").GetString());
        var aggregated = await evolved.QueryAsync(historical, new("aggregate", profile,
            Json("""{"$apply":"aggregate(rank with sum as Total)"}"""), 5), null, default);
        Assert.AreEqual(21L, aggregated.Groups.Single().GetProperty("Total").GetInt64());
        var originalRow = await original.GetAsync(context, new("get", first.Documents.Single().Id), default);
        Assert.IsFalse(originalRow.Value.TryGetProperty("rank", out _));
    }

    [TestMethod]
    public async Task MutableWritesUseExactHeadsAndRetainSealedHistory()
    {
        var connection = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES");
        if (string.IsNullOrEmpty(connection))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_ASC_POSTGRES for the local PostgreSQL lane.");
        var binding = Binding();
        var provider = new PostgreSqlDocumentProvider(connection, binding);
        await provider.InitializeAsync(default);
        var context = Context(binding);
        context = context with { Policy = context.Policy with { WriteModes = AscDataSpaceWriteModes.All } };
        var key = Guid.NewGuid();
        var other = Guid.NewGuid();
        var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
        JsonElement Record(Guid id, string title) => JsonSerializer.SerializeToElement(new { Id = id, title });
        var append = new AscDataSpaceWrite("append", deadline, "append", null, [Record(key, "first")]);
        var first = await provider.WriteAsync(context, append, default);
        var replay = await provider.WriteAsync(context, append with { NotAfter = deadline.AddSeconds(5) }, default);
        Assert.AreEqual(first.Publication, replay.Publication);
        var denied = await Assert.ThrowsAsync<AscException>(async () =>
            await provider.WriteAsync(context with { Policy = context.Policy with { WriteModes = ["append"] } },
                new("denied", deadline, "create", first.Publication.Digest, [Record(other, "second")]), default));
        Assert.AreEqual("forbidden", denied.Code);
        var created = await provider.WriteAsync(context, new("create", deadline, "create", first.Publication.Digest,
            [Record(other, "second")]), default);
        var record = await provider.GetAsync(Retained(context, created.Publication), new("get", first.AffectedRecords.Single()), default);
        var updated = await provider.WriteAsync(context, new("update", deadline, "update", created.Publication.Digest,
            [Record(key, "updated")], record.Id, record.Revision), default);
        var stale = await Assert.ThrowsAsync<AscException>(async () =>
            await provider.WriteAsync(context, new("stale", deadline, "replace", created.Publication.Digest, []), default));
        Assert.AreEqual("conflict", stale.Code);
        var upsert = await provider.WriteAsync(context, new("upsert", deadline, "upsert", updated.Publication.Digest,
            [Record(key, "merged")]), default);
        var current = await provider.GetAsync(Retained(context, upsert.Publication), new("get", record.Id), default);
        var deleted = await provider.WriteAsync(context, new("delete", deadline, "delete", upsert.Publication.Digest, [],
            current.Id, current.Revision), default);
        Assert.AreEqual(1, deleted.Publication.Count);
        var empty = await provider.WriteAsync(context, new("replace", deadline, "replace", deleted.Publication.Digest, []), default);
        Assert.AreEqual(0, empty.Publication.Count);
        var historical = await provider.GetAsync(Retained(context, first.Publication), new("get", record.Id), default);
        Assert.AreEqual("first", historical.Value.GetProperty("title").GetString());
    }

    [TestMethod]
    public async Task RelatedPublicationSealsBothSetsAndReturnsOnlyPermittedParentFields()
    {
        var connection = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES");
        if (string.IsNullOrEmpty(connection))
            Assert.Inconclusive("Set AGENTSTRATION_TEST_ASC_POSTGRES for the local PostgreSQL lane.");
        var model = Native(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, Json("""
            {"$Version":"4.01","$EntityContainer":"Fixture.Container","Fixture":{
              "Parent":{"$Kind":"EntityType","$Key":["id"],"id":{"$Type":"Edm.String","$Nullable":false},"label":{"$Type":"Edm.String"},"hidden":{"$Type":"Edm.String"}},
              "Child":{"$Kind":"EntityType","$Key":["id"],"id":{"$Type":"Edm.String","$Nullable":false},"parentId":{"$Type":"Edm.String","$Nullable":false},
                "parent":{"$Kind":"NavigationProperty","$Type":"Fixture.Parent","$Nullable":false,"$ReferentialConstraint":{"parentId":"id"}}},
              "Container":{"$Kind":"EntityContainer","Parents":{"$Collection":true,"$Type":"Fixture.Parent"},
                "Children":{"$Collection":true,"$Type":"Fixture.Child","$NavigationPropertyBinding":{"parent":"Parents"}}}
            }}
            """));
        var source = Native("json-schema", "2020-12", Json("""
            {"type":"object","required":["parents","children"],"properties":{
              "parents":{"type":"array","items":{"type":"object","required":["id","label","hidden"],"properties":{
                "id":{"type":"string"},"label":{"type":"string"},"hidden":{"type":"string"}}}},
              "children":{"type":"array","items":{"type":"object","required":["id","parentId"],"properties":{
                "id":{"type":"string"},"parentId":{"type":"string"}}}}
            }}
            """));
        static AscModelDefinition Mapping(string set, string pointer, params string[] properties) =>
            Native("structural-selection", "1", JsonSerializer.SerializeToElement(new
            {
                sourcePointer = pointer,
                targetEntitySet = set,
                key = new { targetName = "id", sourceName = "id", kind = 0 },
                properties = properties.Select(name => new { sourceName = name, targetName = name, children = Array.Empty<string>() })
            }));
        var target = new AscDataSpaceTarget(Guid.NewGuid().ToString("N"), "children", "adoption", model.Digest);
        var parent = new AscRelatedSetBinding("parents", "Parents", Mapping("Parents", "/parents", "id", "label", "hidden"), "parent");
        var binding = new AscModelBinding(target, "Children", model, source,
            Mapping("Children", "/children", "id", "parentId"), CsdlDocumentModel.Ingestion)
        { RelatedSet = parent };
        var provider = new PostgreSqlDocumentProvider(connection, binding);
        await provider.InitializeAsync(default);
        var context = Context(binding);
        var unmapped = Ingest("""{"parents":[],"children":[{"id":"c","parentId":"p"}]}""") with { PublicationId = "invalid" };
        var invalid = await Assert.ThrowsAsync<AscException>(async () => await provider.PublishRelatedAsync(context, unmapped, default));
        Assert.AreEqual("invalid_relation", invalid.Code);
        var input = Ingest("""{"parents":[{"id":"p","label":"visible","hidden":"secret"}],"children":[{"id":"c","parentId":"p"}]}""");
        var publication = await provider.PublishRelatedAsync(context, input, default);
        var replay = await provider.PublishRelatedAsync(context, input, default);
        Assert.AreEqual(publication.ChildPublication, replay.ChildPublication);
        Assert.AreEqual(publication.ChildPublication.Digest, publication.ParentPublication.Digest);
        var historical = Retained(context, publication.ChildPublication) with
        {
            ModelBinding = binding with { RelatedSet = parent with { ParentReadProperties = ["label"] } }
        };
        var member = publication.Members.Single(record => record.EntitySetId == "children");
        var followed = await provider.FollowRelatedAsync(historical, new("follow", member.RecordId), default);
        Assert.AreEqual("visible", followed.Record.Value.GetProperty("label").GetString());
        Assert.IsFalse(followed.Record.Value.TryGetProperty("hidden", out _));
        var denied = await Assert.ThrowsAsync<AscException>(async () =>
            await provider.FollowRelatedAsync(Retained(context, publication.ChildPublication), new("denied", member.RecordId), default));
        Assert.AreEqual("forbidden", denied.Code);
    }

    private static async Task<AscDocumentPrepare> PrepareAsync(PostgreSqlDocumentProvider provider, AscDocumentContext context, AscStructuredIngest request) =>
        new(request.RequestId, request.NotAfter, request.PublicationId, await provider.MaterializeAsync(context, request, default))
        { IngestionDigest = AscStructuredEvidence.Digest(request.LogicalData) };

    private static AscDocumentContext Retained(AscDocumentContext context, AscDocumentPublication publication) =>
        context with { Selection = context.Selection with { Publication = publication.Id, PublicationDigest = publication.Digest } };

    private static AscDocumentContext Context(AscModelBinding binding) =>
        new(new(Guid.NewGuid().ToString("N"), "binding", "revision"),
            new(binding.Target.EntitySetId) { Target = binding.Target },
            "test-user", "test-grant", new(binding.Target.EntitySetId, Publish: true, QueryProfiles: [ODataDocumentProfile.Id]))
        { ModelBinding = binding };

    private static AscModelBinding Binding()
    {
        var model = Native(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, Definition);
        return new(new(Guid.NewGuid().ToString("N"), "entries", "adoption", model.Digest), "Entries", model,
            Native("json-schema", "2020-12", Json("""
                {"type":"object","required":["items"],"properties":{
                  "items":{"type":"array","items":{"type":"object","required":["title"],"properties":{
                    "title":{"type":"string"},"score":{"type":"integer"}
                  }}}
                }}
                """)),
            Native("structural-selection", "1", Json("""
                {"sourcePointer":"/items","targetEntitySet":"Entries","properties":[
                  {"sourceName":"title","targetName":"title","children":[]},
                  {"sourceName":"score","targetName":"score","children":[]}
                ],"key":{"targetName":"Id","kind":1,"sourceName":null}}
                """)), CsdlDocumentModel.Ingestion);
    }

    private static AscModelDefinition Native(string format, string dialect, JsonElement content) =>
        new(format, dialect, "1", AscStructuredEvidence.Digest(content), content);

    private static AscStructuredIngest Ingest(string input) =>
        new("ingest", DateTimeOffset.UtcNow.AddMinutes(2), "publication", Json(input),
            new("application/json", AscValidation.Digest(Encoding.UTF8.GetBytes(input))));

    private static JsonElement Json(string input)
    {
        using var document = JsonDocument.Parse(input);
        return document.RootElement.Clone();
    }
}
