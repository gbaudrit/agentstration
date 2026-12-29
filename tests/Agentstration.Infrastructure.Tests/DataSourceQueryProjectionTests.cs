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
    public void PresentationBelongsToThePublishedResultAndCannotExpandTheQuery()
    {
        var (profile, definition, model) = TitlesQuery();
        var original = profile.Describe(definition, model);
        var configured = definition with { Fields = [new("title", Filter: true) { Presentation = "reference" }] };
        var shape = profile.Describe(configured, model);
        Assert.IsTrue(JsonElement.DeepEquals(original.Query, shape.Query));
        Assert.DoesNotContain("x-agentstration.presentation", shape.MaterializedSchema.GetRawText());
        Assert.DoesNotContain("x-agentstration.presentation", shape.RequestSchema.GetRawText());
        Assert.AreEqual("reference", shape.RowSchema.GetProperty("properties").GetProperty("title")
            .GetProperty("x-agentstration.presentation").GetString());
        Assert.Contains("x-agentstration.presentation", shape.ResultSchema.GetRawText());
        var offer = new DataSourceSnapshotTool("titles", "1.0.0", "1.0.0", ["news"], true, false);
        var snapshot = SnapshotQueryToolDefinitionProvider.Output(shape, offer);
        Assert.Contains("x-agentstration.presentation", snapshot.GetRawText());
        Assert.DoesNotContain("privateNote", snapshot.GetRawText());
        Assert.DoesNotContain("title", SnapshotQueryToolDefinitionProvider.Output(shape,
            offer with { FieldRights = [new("title", Return: false, Filter: true)] }).GetRawText());
        Assert.DoesNotContain("title", SnapshotQueryToolDefinitionProvider.Output(shape, offer with { Discovery = true }).GetRawText());
        Assert.DoesNotContain("privateNote", shape.ResultSchema.GetRawText());
        Assert.ThrowsExactly<DataSourceValidationException>(() => profile.Describe(definition with
            { Fields = [new("title"), new("score") { Presentation = "reference" }] }, model));
        Assert.ThrowsExactly<DataSourceValidationException>(() => profile.Describe(definition with
            { Fields = [new("title"), new("privateNote", Return: false) { Presentation = "value" }] }, model));
        Assert.ThrowsExactly<DataSourceValidationException>(() => profile.Describe(definition with
            { Fields = [new("title") { Presentation = "unknown" }] }, model));
    }

    [TestMethod]
    public void TypedFiltersNarrowTheFixedPredicateAndPreserveThePublishedProjection()
    {
        var (profile, definition, model) = TitlesQuery();
        definition = definition with { Query = Json("""{"$filter":"title ne 'excluded'"}""") };
        var shape = profile.Describe(definition, model);
        var effective = profile.Apply(definition, shape, new()
        {
            Filters = [new("title", "contains", Json("\"e\""))],
            Orderby = [new("score", "desc")]
        });
        var rows = Json("""
            [{"title":"excluded","score":4,"privateNote":"a"},{"title":"other","score":3,"privateNote":"b"},
             {"title":"one","score":2,"privateNote":"c"},{"title":"two","score":1,"privateNote":"d"}]
            """);
        var page = profile.Evaluate(model, effective, rows, 0, 4);
        CollectionAssert.AreEqual(new[] { "other", "one" },
            page.Documents.Select(row => row.Value.GetProperty("title").GetString()).ToArray());
        Assert.IsTrue(page.Documents.All(row => row.Value.EnumerateObject().Single().Name == "title"));
        var invalid = Assert.ThrowsExactly<DataSourceValidationException>(() => profile.Apply(definition, shape,
            new() { Filters = [new("title", "eq", Json("12"))] }));
        Assert.AreEqual("data_source_query_invalid", invalid.Code);
        var fixedOnly = definition with { Fields = null };
        var fixedShape = profile.Describe(fixedOnly, model);
        Assert.HasCount(3, profile.Evaluate(model, profile.Apply(fixedOnly, fixedShape, new()), rows, 0, 4).Documents);
        invalid = Assert.ThrowsExactly<DataSourceValidationException>(() => profile.Apply(fixedOnly, fixedShape,
            new() { Orderby = [new("title", "asc")] }));
        Assert.AreEqual("data_source_query_invalid", invalid.Code);
    }

    [TestMethod]
    [DataRow("privateNote")]
    [DataRow("title/privateNote")]
    [DataRow("privateNote as title")]
    [DataRow("@privateNote")]
    public void DirectQueryRejectsUnconfiguredFilterAndSortFields(string field)
    {
        var (profile, definition, model) = TitlesQuery();
        var shape = profile.Describe(definition, model);

        var sort = Assert.ThrowsExactly<DataSourceValidationException>(() => profile.Apply(definition, shape,
            new() { Orderby = [new(field, "asc")] }));
        var filter = Assert.ThrowsExactly<DataSourceValidationException>(() => profile.Apply(definition, shape,
            new() { Filters = [new(field, "eq", Json("\"value\""))] }));

        Assert.AreEqual("data_source_query_invalid", sort.Code);
        Assert.AreEqual("data_source_query_invalid", filter.Code);
    }

    [TestMethod]
    public void DirectQueryRejectsAggregatesOutsideTheProjectedContract()
    {
        var (profile, definition, model) = TitlesQuery();
        var aggregate = definition with { Query = Json("""{"$apply":"aggregate(score with sum as title)"}""") };
        var error = Assert.ThrowsExactly<DataSourceValidationException>(() => profile.Describe(aggregate, model));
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
