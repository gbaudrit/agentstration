using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Host = Agentstration.Extensions.PostgreSql.Tests.DocumentConformanceTests.Host;

namespace Agentstration.Extensions.PostgreSql.Tests;

public sealed partial class StructuredPostgreSqlTests
{
    [TestMethod]
    public async Task RejectedSealAfterAdoptionChangeMustLeaveV1Unsealed()
    {
        var binding = Binding();
        var context = Context(binding);
        await using var original = await Host.StartAsync(true, structured: context);
        var receipt = await original.Client.IngestAsync(Ingest("""{"items":[{"title":"A"},{"title":"B"}]}"""));
        var proof = new AscDocumentPublicationRequest("seal", receipt.Publication.Id, receipt.Publication.Digest);
        var first = await ExactAsync(original, context, receipt.Publication);
        var query = original.Query("""{"$orderby":"title"}""");
        await RefusedAsync("version_unavailable", () => first.QueryAsync(query));

        var newer = WithNullableRank(binding);
        var changed = context with { Selection = context.Selection with { Target = newer.Target }, ModelBinding = newer };
        await using var updated = await Host.StartAsync(true, structured: changed);
        Assert.IsTrue((await updated.Client.CheckModelAsync("check")).Accepted);
        var second = await ExactAsync(updated, changed, receipt.Publication);

        await RefusedAsync("version_unavailable", () => second.SealAsync(proof));
        await RefusedAsync("version_unavailable", () => first.QueryAsync(query));
        await RefusedAsync("version_unavailable", () => first.InspectAsync(proof));
        await RefusedAsync("version_unavailable", () => first.GetAsync(new("get", receipt.Members[0].RecordId)));

        var seals = await Task.WhenAll(first.SealAsync(proof), first.SealAsync(proof));
        foreach (var publication in seals)
            Assert.AreEqual(receipt.Publication, publication);
        Assert.AreEqual(receipt.Publication, await first.InspectAsync(proof));
        var visible = await first.QueryAsync(query);
        CollectionAssert.AreEqual(new[] { "A", "B" }, visible.Documents.Select(row => row.Value.GetProperty("title").GetString()).ToArray());
        CollectionAssert.AreEquivalent(receipt.Members.Select(member => member.RecordId).ToArray(),
            visible.Documents.Select(row => row.Id).ToArray());
    }

    [TestMethod]
    public async Task HistoricalReadBindingCannotSealTheOriginalStage()
    {
        var binding = Binding();
        var context = Context(binding);
        var original = new PostgreSqlDocumentProvider(Connection(), binding);
        await original.InitializeAsync(default);
        var prepare = await PrepareAsync(original, context, Ingest("""{"items":[{"title":"A"}]}"""));
        var stage = await original.PrepareAsync(context, prepare, default);
        var proof = new AscDocumentPublicationRequest("seal", stage.Id, stage.Digest);
        var exact = Retained(context, stage);
        var newer = WithNullableRank(binding);
        var historical = new AscModelBinding(newer.Target, newer.EntitySetName, newer.Model, null, null, null)
        { PublishedModel = binding.Model };
        var reader = new PostgreSqlDocumentProvider(Connection(), historical);
        var read = exact with { Selection = exact.Selection with { Target = historical.Target }, ModelBinding = historical };

        await RefusedAsync("forbidden", () => reader.SealAsync(read, proof, default).AsTask());
        await RefusedAsync("forbidden", () => original.SealAsync(read, proof, default).AsTask());
        var wrong = exact with { Selection = exact.Selection with { PublicationDigest = AscValidation.Digest("other"u8) } };
        await RefusedAsync("invalid_reference", () => original.SealAsync(wrong, proof, default).AsTask());
        await RefusedAsync("version_unavailable", () => original.InspectAsync(exact, proof, default).AsTask());

        Assert.AreEqual(stage, await original.SealAsync(exact, proof, default));
        Assert.AreEqual(stage, await reader.InspectAsync(read, proof, default));
    }

    private static AscModelBinding WithNullableRank(AscModelBinding binding)
    {
        var definition = Json(Definition.GetRawText().Replace("\"title\":", """
            "rank":{"$Type":"Edm.Int64","$Nullable":true},"title":
            """, StringComparison.Ordinal));
        var model = Native(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, definition);
        var newer = binding with { Target = binding.Target with { AdoptionId = "second", ModelDigest = model.Digest }, Model = model };
        new CsdlDocumentModel(newer).EnsureAdditiveFrom(new(binding));
        return newer;
    }
}
