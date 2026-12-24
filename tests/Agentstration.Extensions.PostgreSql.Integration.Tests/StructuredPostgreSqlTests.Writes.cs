using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Host = Agentstration.Extensions.PostgreSql.Tests.DocumentConformanceTests.Host;

namespace Agentstration.Extensions.PostgreSql.Tests;

public sealed partial class StructuredPostgreSqlTests
{
    [TestMethod]
    public async Task CompetingWritesPreserveTheWinningReceiptAndTheEarlierCursor()
    {
        var scope = Context(Binding());
        var context = scope with { Policy = scope.Policy with { WriteModes = AscDataSpaceWriteModes.All } };
        await using var host = await Host.StartAsync(true, structured: context);
        var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
        static JsonElement Row(int id, string title) =>
            JsonSerializer.SerializeToElement(new { Id = new Guid(id, 0, 0, new byte[8]), title });
        var initial = new AscDataSpaceWrite("initial", deadline, "append", null, [Row(1, "A"), Row(2, "B")]);
        Assert.IsTrue(host.Client.Description.ImmutablePublications);
        CollectionAssert.AreEquivalent(AscDataSpaceWriteModes.All.ToArray(), host.Client.Description.Structured!.WriteModes!.ToArray());
        await RefusedAsync("unsupported_capability", () => host.Client.WriteAsync(initial with { Mode = "merge" }));
        var receipt = await host.Client.WriteAsync(initial);
        Assert.AreEqual(context.Subject, receipt.Producer);
        Assert.AreEqual(context.Selection.Target, receipt.Target);
        Assert.AreEqual(receipt.Target.ModelDigest, receipt.Publication.SchemaDigest);
        Assert.HasCount(2, receipt.AffectedRecords);
        var history = await ExactAsync(host, context, receipt.Publication);
        var query = host.Query("""{"$orderby":"title"}""", 1);
        var first = await history.QueryAsync(query);
        Assert.AreEqual("A", first.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsNotNull(first.Cursor);

        var head = receipt.Publication.Digest;
        await RefusedAsync("invalid_input", () => host.Client.WriteAsync(
            new("duplicates", deadline, "append", head, [Row(3, "C"), Row(3, "D")])));
        await RefusedAsync("idempotency_conflict", () => host.Client.WriteAsync(initial with { Records = [Row(4, "E")] }));
        async Task<AscDataSpaceWriteReceipt?> CompeteAsync(string name)
        {
            try
            {
                return await host.Client.WriteAsync(new(name, deadline, "upsert", head, [Row(2, name)]));
            }
            catch (AscException error) when (error.Code == "conflict")
            {
                return null;
            }
        }

        var attempts = await Task.WhenAll(CompeteAsync("left"), CompeteAsync("right"));
        var winner = attempts.OfType<AscDataSpaceWriteReceipt>().Single();
        Assert.AreEqual(head, winner.PreviousHead);
        Assert.AreEqual(2, winner.Publication.Count);
        var latest = await ExactAsync(host, context, winner.Publication);
        var current = await latest.GetAsync(new("read", winner.AffectedRecords.Single()));
        var title = current.Value.GetProperty("title").GetString()!;
        Assert.AreEqual(attempts[0] is null ? "right" : "left", title);
        var replay = await host.Client.WriteAsync(new(title, deadline, "upsert", head, [Row(2, title)]));
        Assert.AreEqual(winner.Publication, replay.Publication);
        CollectionAssert.AreEqual(winner.AffectedRecords.ToArray(), replay.AffectedRecords.ToArray());
        var continued = await history.QueryAsync(query with { Cursor = first.Cursor });
        Assert.AreEqual("B", continued.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsNull(continued.Cursor);
    }
}
