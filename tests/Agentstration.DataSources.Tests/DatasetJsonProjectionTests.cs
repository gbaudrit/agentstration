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
