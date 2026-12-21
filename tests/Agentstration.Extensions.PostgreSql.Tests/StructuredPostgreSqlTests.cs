using Agentstration.Asc.Abstractions;
using Agentstration.Extensions.PostgreSql;

namespace Agentstration.Extensions.PostgreSql.Tests;

[TestClass]
[TestCategory("Component")]
public sealed partial class StructuredPostgreSqlTests
{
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
}
