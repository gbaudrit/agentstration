using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.JsonSchemaToEdm;
using Host = Agentstration.Extensions.PostgreSql.Tests.DocumentConformanceTests.Host;

namespace Agentstration.Extensions.PostgreSql.Tests;

public sealed partial class StructuredPostgreSqlTests
{
    [TestMethod]
    public async Task RelatedParentInsertFailureRollsBackBothSetsAndContinuationKeepsEarlierChildren()
    {
        var binding = RelatedBinding();
        var context = Context(binding);
        await using var host = await Host.StartAsync(true, structured: context);
        var valid = Ingest("""
            {"parents":[{"id":"p","label":"original","hidden":"private"}],
             "children":[{"id":"a","parentId":"p"},{"id":"b","parentId":"p"}]}
            """);
        // The provider stages children first. Occupy only the second set's publication key with an
        // unsealed, empty stage to force a deterministic conflict inside the publication transaction.
        var parent = binding.RelatedSet!;
        var parentBinding = binding with
        {
            Target = binding.Target with { EntitySetId = parent.EntitySetId },
            EntitySetName = parent.EntitySetName,
            Mapping = parent.Mapping,
            RelatedSet = null
        };
        AssertMapping(binding, new("/children", [new("id"), new("parentId")]));
        AssertMapping(parentBinding, new("/parents", [new("id"), new("label"), new("hidden")]));
        var parentContext = Context(parentBinding) with { Store = context.Store };
        var provider = new PostgreSqlDocumentProvider(Connection(), parentBinding);
        var reservation = await provider.PrepareAsync(parentContext, new("reserve", valid.NotAfter, valid.PublicationId, []), default);
        var proof = new AscDocumentPublicationRequest("inspect", reservation.Id, reservation.Digest);
        var staged = Retained(parentContext, reservation);
        await RefusedAsync("conflict", () => host.Client.IngestRelatedAsync(valid));
        await RefusedAsync("version_unavailable", () => provider.InspectAsync(staged, proof, default).AsTask());
        await provider.RetireAsync(staged, proof with { RequestId = "release" }, default);
        await AssertNoPublicationAsync(context, valid.PublicationId);

        var first = await host.Client.IngestRelatedAsync(valid);
        Assert.AreEqual(first.ChildPublication.Digest, first.ParentPublication.Digest);
        Assert.AreEqual(2, first.ChildPublication.Count);
        Assert.AreEqual(1, first.ParentPublication.Count);
        var replay = await host.Client.IngestRelatedAsync(valid);
        Assert.AreEqual(first.ChildPublication, replay.ChildPublication);
        Assert.AreEqual(first.ParentPublication, replay.ParentPublication);
        CollectionAssert.AreEqual(first.Members.ToArray(), replay.Members.ToArray());
        var retained = await ExactAsync(host, context, first.ChildPublication);
        var parentOnly = first.Members.Single(member => member.EntitySetId == parent.EntitySetId);
        await RefusedAsync("not_found", () => retained.GetAsync(new("wrong-set", parentOnly.RecordId)));
        var query = new AscDocumentQuery("query", retained.Description.QueryProfiles.Single().Reference,
            Json("""{"$orderby":"id"}"""), 1);
        var page = await retained.QueryAsync(query);
        Assert.AreEqual("a", page.Documents.Single().Value.GetProperty("id").GetString());
        Assert.IsNotNull(page.Cursor);

        var newer = await host.Client.IngestRelatedAsync(Ingest("""
            {"parents":[{"id":"p","label":"new","hidden":"private"}],"children":[]}
            """) with { RequestId = "new", PublicationId = "newer" });
        Assert.AreEqual(0, newer.ChildPublication.Count);
        Assert.AreEqual(1, newer.ParentPublication.Count);
        var empty = await ExactAsync(host, context, newer.ChildPublication);
        Assert.IsEmpty((await empty.QueryAsync(query)).Documents);
        await RefusedAsync("invalid_reference", () => empty.QueryAsync(query with { Cursor = page.Cursor }));
        var next = await retained.QueryAsync(query with { Cursor = page.Cursor });
        Assert.AreEqual("b", next.Documents.Single().Value.GetProperty("id").GetString());
        Assert.IsNull(next.Cursor);
    }

    private static void AssertMapping(AscModelBinding binding, StructuralSelection selection)
    {
        var converted = JsonSchemaConverter.MapToExisting(binding.Source!.Content, selection,
            new(JsonSchemaConverter.Draft202012, BusinessKeySourceName: "id"), new CsdlDocumentModel(binding).EntitySet);
        Assert.IsNotNull(converted.Mapping);
        var mapping = JsonSerializer.SerializeToElement(converted.Mapping, JsonSerializerOptions.Web);
        Assert.AreEqual(binding.Mapping!.Digest, AscStructuredEvidence.Digest(mapping));
    }
}
