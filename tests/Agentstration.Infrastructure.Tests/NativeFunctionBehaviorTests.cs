using System.Text.Json;
using Agentstration.Functions;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Builtins;
using Agentstration.Functions.Contracts;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class NativeFunctionBehaviorTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public async Task NativeFunctionsUseExactJsonPointersAndSemanticDeduplication()
    {
        var selected = await new JsonSelectFunction().ExecuteAsync(Json("""{"value":{"a/b":{"~":[1,2]}},"path":"/a~1b/~0/1"}"""), default);
        Assert.AreEqual(2, selected.GetInt32());
        var bad = Assert.ThrowsExactly<TransformationFunctionException>(() => FunctionJsonPointer.Select(Json("[1]"), "/00"));
        Assert.AreEqual("function_path_not_found", bad.Code);
        Assert.ThrowsExactly<TransformationFunctionException>(() => FunctionJsonPointer.Select(Json("{}"), "/~2"));
        var distinct = await new CollectionDistinctFunction().ExecuteAsync(Json("""{"value":[{"key":{"a":1,"b":2},"n":1},{"key":{"b":2,"a":1},"n":2}],"path":"/key"}"""), default);
        Assert.AreEqual(1, distinct.GetArrayLength());
        Assert.AreEqual(1, distinct[0].GetProperty("n").GetInt32());
        var filtered = await new CollectionFilterFunction().ExecuteAsync(Json("""{"value":[{"ok":false},{"ok":true}],"path":"/ok","equals":true}"""), default);
        Assert.AreEqual(1, filtered.GetArrayLength());
        var projection = await new JsonProjectFunction().ExecuteAsync(Json("""{"value":{"id":"a","title":"Title"},"properties":[{"name":"code","path":"/id"},{"name":"label","path":"/title"}]}"""), default);
        Assert.AreEqual("a", projection.GetProperty("code").GetString());
    }

    [TestMethod]
    [TestCategory("Component")]
    public void EveryRegisteredPureFunctionHasExecutableSupportedContracts()
    {
        INativeTransformationFunction[] functions = [new JsonSelectFunction(), new JsonProjectFunction(), new CollectionFilterFunction(), new CollectionDistinctFunction()];
        foreach (var function in functions)
        {
            _ = Agentstration.Schemas.DataContracts.Declared(function.Descriptor.InputSchema, function.Descriptor.Id);
            _ = Agentstration.Schemas.DataContracts.Declared(function.Descriptor.OutputSchema, function.Descriptor.Id);
        }
        Assert.ThrowsExactly<TransformationFunctionException>(() => new NativeFunctionRegistry([new JsonSelectFunction(), new JsonSelectFunction()]));
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
