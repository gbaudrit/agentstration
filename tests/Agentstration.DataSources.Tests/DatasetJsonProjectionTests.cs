using System.Text.Json;
using Agentstration.Functions;
using Agentstration.Functions.Builtins;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSources.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class DatasetJsonProjectionTests
{
    [TestMethod]
    public async Task NestedPropertyMappingPublishesOnlyTheSelectedRecordsInOrder()
    {
        var envelope = JsonSerializer.Deserialize<JsonElement>("""
            {"results":{"items":[{"id":"alert-2"},{"id":"alert-1"}]},"ignored":"envelope"}
            """);
        var function = new JsonProjectContentFunction(
            artifacts: null!, durable: null!, current: null!, scopes: null!, execution: new NativeFunctionExecutionContext());
        var input = JsonSerializer.SerializeToElement(new
        {
            value = envelope,
            properties = new[] { new { name = "results", path = "/results/items" } }
        });

        var projected = await function.ExecuteAsync(input, default);
        var records = JsonRecordProjection.Normalize(projected, rootContract: null);
        var bytes = StorageRecordSets.Encode(records.Value.EnumerateArray().ToArray());

        using var published = JsonDocument.Parse(bytes);
        var expected = JsonSerializer.Deserialize<JsonElement>("""[{"results":[{"id":"alert-2"},{"id":"alert-1"}]}]""");
        Assert.IsTrue(JsonElement.DeepEquals(expected, published.RootElement), published.RootElement.GetRawText());
    }

    [TestMethod]
    [DataRow("/results/items", false, """[{"selected":[{"id":"a","active":true},{"id":"b","active":false}]}]""")]
    [DataRow("/name", false, """[{"selected":"alerts"}]""")]
    [DataRow("/results", false, """[{"selected":{"total":2,"items":[{"id":"a","active":true},{"id":"b","active":false}]}}]""")]
    [DataRow("/results/total", false, """[{"selected":2}]""")]
    [DataRow("/results/items", true, """[{"selected":[{"id":"a","active":true}]}]""")]
    public async Task SelectedValuesBecomeOneObjectRecord(string path, bool filterActiveItems, string expectedRecords)
    {
        using var response = JsonDocument.Parse("""
            {
              "name": "alerts",
              "results": {
                "total": 2,
                "items": [ { "id": "a", "active": true }, { "id": "b", "active": false } ]
              }
            }
            """);
        // Value projection has no artifact inputs. Use the same registered handler as the workflow.
        var projector = new JsonProjectContentFunction(
            artifacts: null!, durable: null!, current: null!, scopes: null!, execution: new NativeFunctionExecutionContext());
        var functions = new NativeFunctionRegistry([new JsonSelectFunction(), new CollectionFilterFunction(), projector]);

        var selected = await functions.Resolve("json.select", "1.0.0").ExecuteAsync(
            JsonSerializer.SerializeToElement(new { value = response.RootElement, path }), default);
        if (filterActiveItems)
        {
            selected = await functions.Resolve("collection.filter", "1.0.0").ExecuteAsync(
                JsonSerializer.SerializeToElement(new { value = selected, path = "/active", equals = true }), default);
        }
        var projected = await functions.Resolve("json.project", "1.0.0").ExecuteAsync(
            JsonSerializer.SerializeToElement(new { value = selected, properties = new[] { new { name = "selected", path = "" } } }), default);
        var records = JsonRecordProjection.Normalize(projected, rootContract: null);
        var payload = StorageRecordSets.Encode(records.Value.EnumerateArray().ToArray());

        using var actual = JsonDocument.Parse(payload);
        using var expected = JsonDocument.Parse(expectedRecords);
        Assert.IsTrue(JsonElement.DeepEquals(expected.RootElement, actual.RootElement),
            $"Expected {expectedRecords}, got {actual.RootElement.GetRawText()}.");
    }
}
