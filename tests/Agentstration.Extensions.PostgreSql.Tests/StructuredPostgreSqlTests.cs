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

    [TestMethod]
    public async Task RequiredReferenceAndDeniedNavigationAreValidatedBeforeOpeningPostgreSql()
    {
        var binding = RelatedBinding();
        var provider = new PostgreSqlDocumentProvider("", binding);
        var context = Context(binding);
        Assert.IsEmpty(provider.WriteModes);
        var write = await Assert.ThrowsAsync<AscException>(() => provider.WriteAsync(
            context with { Policy = context.Policy with { WriteModes = AscDataSpaceWriteModes.All } },
            new("denied", DateTimeOffset.UtcNow.AddMinutes(2), "replace", null, []), default).AsTask());
        Assert.AreEqual("forbidden", write.Code);
        var duplicates = Ingest("""
            {"parents":[{"id":"p","label":"A","hidden":"one"},{"id":"p","label":"B","hidden":"two"}],
             "children":[{"id":"c","parentId":"p"}]}
            """);
        var collision = await Assert.ThrowsAsync<AscException>(() => provider.PublishRelatedAsync(context, duplicates, default).AsTask());
        Assert.AreEqual("invalid_relation", collision.Code);
        var invalid = Ingest("""
            {"parents":[{"id":"p","label":"A","hidden":"one"}],"children":[{"id":"c","parentId":null}]}
            """);
        var key = await Assert.ThrowsAsync<AscException>(() => provider.PublishRelatedAsync(context, invalid, default).AsTask());
        Assert.AreEqual("schema_validation", key.Code);
        var wrongPath = context with { ModelBinding = binding with { RelatedSet = binding.RelatedSet! with { Navigation = "undeclared" } } };
        var path = await Assert.ThrowsAsync<AscException>(() => provider.PublishRelatedAsync(wrongPath, invalid, default).AsTask());
        Assert.AreEqual("unsupported_relation", path.Code);

        var retained = context with
        {
            Selection = context.Selection with { Publication = "publication", PublicationDigest = AscValidation.Digest("seal"u8) },
            ModelBinding = binding with { RelatedSet = binding.RelatedSet! with { ParentReadProperties = ["label"] } }
        };
        foreach (var options in new[]
        {
            """{"$filter":"parent/hidden eq 'one'","$apply":"aggregate($count as Count)"}""",
            """{"$orderby":"parent/hidden"}""",
            """{"$apply":"aggregate(parent/hidden with max as Value)"}""",
            """{"$select":"parent/hidden"}"""
        })
        {
            var query = new AscDocumentQuery("query", provider.QueryProfiles.Single().Reference, Json(options));
            var denied = await Assert.ThrowsAsync<AscException>(() => provider.QueryAsync(retained, query, null, default).AsTask());
            Assert.IsTrue(denied.Code is "unsupported_query" or "invalid_query", $"{options}: {denied.Code}");
        }
    }
}
