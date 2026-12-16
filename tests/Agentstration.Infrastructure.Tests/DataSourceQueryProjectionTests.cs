using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Infrastructure.DataSources;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class DataSourceQueryProjectionTests
{
    [TestMethod]
    public void DirectQueryDescribesOnlyReturnedFieldsAndCanSortOnAnUnreturnedField()
    {
        var (profile, definition, model) = TitlesQuery();
        var shape = profile.Describe(definition, model);
        var effective = profile.Apply(definition, shape, new() { Orderby = [new("score", "desc")] });
        var records = Json("""
            [{"title":"First","score":1,"privateNote":"a"},{"title":"Second","score":2,"privateNote":"b"}]
            """);
        var page = profile.Evaluate(model, effective, records, 0, 2);

        Assert.HasCount(3, shape.MaterializedSchema.GetProperty("properties").EnumerateObject().ToArray());
        Assert.AreEqual("title", shape.RowSchema.GetProperty("properties").EnumerateObject().Single().Name);
        Assert.AreEqual("title", effective.GetProperty("$select").GetString());
        CollectionAssert.AreEqual(new[] { "Second", "First" }, page.Documents.Select(row => row.Value.GetProperty("title").GetString()).ToArray());
        Assert.IsTrue(page.Documents.All(row => row.Value.EnumerateObject().Single().Name == "title"));
    }

    [TestMethod]
    public void DirectQueryRejectsSortingOnAnUnconfiguredField()
    {
        var (profile, definition, model) = TitlesQuery();
        var shape = profile.Describe(definition, model);

        var error = Assert.ThrowsExactly<DataSourceValidationException>(() => profile.Apply(definition, shape,
            new() { Orderby = [new("privateNote", "asc")] }));

        Assert.AreEqual("data_source_query_invalid", error.Code);
    }

    private static (ODataDataSourceQueryProfile Profile, DataSourceQueryProperties Definition, StorageDocumentDescription Model) TitlesQuery()
    {
        var pin = new StorageQueryProfilePin("odata/4.01", "1.0", "odata-options+json", "model");
        var model = new StorageDocumentDescription(new(true, false, false, true, true, [new(pin.Id, pin.Version, pin.Encoding)]), new(), [pin],
            Json("""{"type":"object","properties":{"title":{"type":"string"},"score":{"type":"integer"},"privateNote":{"type":"string"}},"required":["title","score","privateNote"]}"""), pin.ModelDigest);
        var definition = new DataSourceQueryProperties
        {
            DisplayName = "Titles",
            Selection = new()
            {
                Source = new("source", ResourceScopeRef.Instance, ResourceNamespace.Default),
                SourceUid = Guid.NewGuid(),
                AcquisitionScope = ResourceScopeRef.Instance,
                Contract = new(pin),
                Direct = true
            },
            Query = Json("{}"),
            Fields = [new("title", Filter: true), new("score", Return: false, Sort: true)]
        };
        return (new(), definition, model);
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
