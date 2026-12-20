using System.Text.Json;
using Agentstration.Functions;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Builtins;
using Agentstration.Functions.Contracts;
using Agentstration.Infrastructure.Functions;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class JsonProjectTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static readonly JsonElement Item = Json("""{"type":"object","properties":{"id":{"type":"integer"},"title":{"type":"string"},"description":{"type":"string"},"metadata":{"type":"object","properties":{"author":{"type":"string"},"category":{"type":"string"}},"required":["author"]}},"required":["id","title"]}""");

    [TestMethod]
    public async Task ProjectionKeepsEveryItemAndNestedTypesWithoutInventingAbsentProperties()
    {
        var engine = new JsonProjectFunction();
        var output = await engine.ExecuteAsync(Json("""{"value":[{"id":2,"title":"first","description":"text","metadata":{"author":"A","category":"news"}},{"id":1,"title":"second"}],"paths":["/title","/description","/metadata/author"]}"""), default);
        Assert.AreEqual(2, output.GetArrayLength());
        Assert.AreEqual("first", output[0].GetProperty("title").GetString());
        Assert.AreEqual("second", output[1].GetProperty("title").GetString());
        Assert.AreEqual("A", output[0].GetProperty("metadata").GetProperty("author").GetString());
        Assert.IsFalse(output[0].TryGetProperty("id", out _));
        Assert.IsFalse(output[0].GetProperty("metadata").TryGetProperty("category", out _));
        Assert.IsFalse(output[1].TryGetProperty("description", out _));
        Assert.IsFalse(output[1].TryGetProperty("metadata", out _));
    }

    [TestMethod]
    public async Task EscapedNamesAndWholeObjectsStayLiteralAndCancellationIsObserved()
    {
        var engine = new JsonProjectFunction();
        var input = Json("""{"value":{"a/b":{"~field":true,"other":1},"discard":9},"paths":["/a~1b/~0field"]}""");
        var output = await engine.ExecuteAsync(input, default);
        Assert.IsTrue(output.GetProperty("a/b").GetProperty("~field").GetBoolean());
        Assert.HasCount(1, output.GetProperty("a/b").EnumerateObject());
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => engine.ExecuteAsync(input, cancellation.Token).AsTask());
    }

    [TestMethod]
    [DataRow("[]")]
    [DataRow("[\"\"]")]
    [DataRow("[\"/title\",\"/title\"]")]
    [DataRow("[\"/bad~2path\"]")]
    public async Task InvalidSelectionsFailExplicitly(string paths)
    {
        var input = Json("{\"value\":{},\"paths\":" + paths + "}");
        var error = await Assert.ThrowsExactlyAsync<TransformationFunctionException>(() => new JsonProjectFunction().ExecuteAsync(input, default).AsTask());
        Assert.AreEqual("function_projection_paths_invalid", error.Code);
    }

    [TestMethod]
    public void DerivedSchemaPreservesOptionalityAndExactDeclaredOriginWithoutClaimingAPublishedAlias()
    {
        var source = new SchemaBindingSnapshot("declared/items", SchemaFormatIds.JsonSchema, null, Item,
            JsonSchemaSelection.DefinitionHash(SchemaFormatIds.JsonSchema, null, Item),
            new() { Name = "rss", Version = "1.2.3", ScopeRef = ResourceScopeRef.Instance, Namespace = ResourceNamespace.Default, SchemaPath = "/properties/items/items" }, Guid.NewGuid(), 7);
        var projected = JsonProjectionContracts.Project(source, Json("""{"paths":["/title","/description","/metadata/author"]}"""));
        Assert.IsNull(projected.Source);
        Assert.AreEqual("rss", projected.Derivation!.InputSchema!.Name);
        Assert.AreEqual("1.2.3", projected.Derivation.InputSchema.Version);
        Assert.AreEqual("/properties/items/items", projected.Derivation.InputSchema.SchemaPath);
        Assert.AreEqual(source.DefinitionHash, projected.ParentDefinitionHash);
        Assert.HasCount(1, projected.Content.GetProperty("required").EnumerateArray());
        Assert.AreEqual("title", projected.Content.GetProperty("required")[0].GetString());
        Assert.AreEqual("author", projected.Content.GetProperty("properties").GetProperty("metadata").GetProperty("required")[0].GetString());
        DataContracts.Validate(DataContracts.Declared(projected.Content, "projected"), Json("""{"title":"valid"}"""), "test");
        Assert.AreNotEqual(JsonProjectionContracts.InputIdentityHash(source), JsonProjectionContracts.InputIdentityHash(source with { Source = source.Source! with { Version = "2.0.0" } }));
    }

    [TestMethod]
    public async Task RecordProjectionRetainsAProjectedContractAndNeverBecomesAnOrdinaryWrapperObject()
    {
        var declared = DataContracts.Declared(Item, "declared/rss", "application/json")!;
        var records = new JsonRecordProjection { Value = Json("""[{"id":1,"title":"one"},{"id":2,"title":"two","description":"optional"}]"""), SelectionPath = "/items", RecordContract = declared };
        var context = new NativeFunctionExecutionContext();
        using var invocation = context.Enter("projection", null);
        var handler = new JsonProjectContentFunction(null!, null!, null!, null!, context);
        var output = await handler.ExecuteAsync(JsonSerializer.SerializeToElement(new { value = records, paths = new[] { "/title", "/description" } }, JsonSerializerOptions.Web), default);
        var result = JsonRecordProjection.Parse(output)!;
        Assert.AreEqual(2, result.Value.GetArrayLength());
        Assert.AreEqual("two", result.Value[1].GetProperty("title").GetString());
        Assert.IsFalse(result.Value[0].TryGetProperty("description", out _));
        Assert.IsFalse(result.RecordContract.Schema!.Value.GetProperty("properties").TryGetProperty("id", out _));
        Assert.AreEqual("json.project", result.RecordContract.Derivation!.Operation);
        Assert.IsNull(result.RecordContract.SchemaEvidence);
        Assert.AreEqual("/items", result.SelectionPath);
    }

    [TestMethod]
    public void AmbiguousContractsAndUnknownPathsDoNotProduceAnInventedSchema()
    {
        var ambiguous = new SchemaBindingSnapshot("declared", SchemaFormatIds.JsonSchema, null,
            Json("""{"oneOf":[{"type":"object"},{"type":"array"}]}"""), "hash");
        Assert.IsEmpty(JsonProjectionContracts.Discover(ambiguous).Properties);
        Assert.IsNotNull(JsonProjectionContracts.Discover(ambiguous).Diagnostic);
        var incomplete = ambiguous with { Content = Json("""{"type":"object","properties":{"$agentstration":{"enum":["json.records/v1"]}},"required":["$agentstration"]}""") };
        Assert.IsEmpty(JsonProjectionContracts.Discover(incomplete).Properties);
        Assert.IsFalse(JsonProjectionContracts.IsCollection(incomplete));
        Assert.ThrowsExactly<SchemaSelectionException>(() => JsonProjectionContracts.Project(incomplete, Json("""{"paths":["/title"]}""")));
        var known = ambiguous with { Content = Item };
        Assert.ThrowsExactly<SchemaSelectionException>(() => JsonProjectionContracts.Project(known, Json("""{"paths":["/unknown"]}""")));
    }

    [TestMethod]
    public async Task OrdinaryArtifactNamedPropertiesRemainLiteralUnlessContentProcessingIsExplicit()
    {
        var handler = new JsonProjectContentFunction(null!, null!, null!, null!, new NativeFunctionExecutionContext());
        var output = await handler.ExecuteAsync(Json("""{"value":{"artifacts":[{"id":"ordinary-business-data"}]},"paths":["/artifacts"]}"""), default);
        Assert.AreEqual("ordinary-business-data", output.GetProperty("artifacts")[0].GetProperty("id").GetString());
        var invalid = await Assert.ThrowsExactlyAsync<TransformationFunctionException>(() => handler.ExecuteAsync(
            Json("""{"value":{"title":"not-a-manifest"},"target":"contents","paths":["/title"]}"""), default).AsTask());
        Assert.AreEqual("function_projection_contract_invalid", invalid.Code);
    }

    [TestMethod]
    public async Task DisabledUnsupportedFlowsPassThroughWithoutResolutionOrExecution()
    {
        var service = new Agentstration.Flows.Application.SourceSequenceService(null!, null!, null!);
        var value = Json("""{"unchanged":true}""");
        var request = new Agentstration.Flows.SourceSequenceRequest(ResourceScopeRef.Instance, ResourceNamespace.Default,
            [new() { Disabled = true, Flow = new("unavailable-side-effects", ScopeRef: ResourceScopeRef.Instance) }]);
        var output = await service.ReplayAsync(request, value, "existing-sample", default);
        Assert.IsNull(output.ErrorCode);
        Assert.HasCount(2, output.Values);
        Assert.IsTrue(JsonElement.DeepEquals(value, output.Values[1]));
    }
}
