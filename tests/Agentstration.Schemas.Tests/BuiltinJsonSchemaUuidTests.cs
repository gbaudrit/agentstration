using System.Text.Json;
using Agentstration.Schemas;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class BuiltinJsonSchemaUuidTests
{
    [TestMethod]
    [DataRow("123e4567-e89b-12d3-a456-426614174000", true)]
    [DataRow("123E4567-E89B-12D3-A456-426614174000", true)]
    [DataRow("00000000-0000-0000-0000-000000000000", true)]
    [DataRow("123e4567e89b12d3a456426614174000", false)]
    [DataRow("{123e4567-e89b-12d3-a456-426614174000}", false)]
    [DataRow("not-an-id", false)]
    [DataRow("", false)]
    public async Task UuidDefinitionAndInstanceValidationUseTheAssertedStandardFormat(string value, bool valid)
    {
        var handler = new BuiltinJsonSchemaFormatHandler();
        var schema = Json("""{"type":"string","format":"uuid"}""");
        Assert.IsTrue((await handler.ValidateDefinitionAsync(schema, null, default)).IsValid);
        var result = await handler.ValidateInstanceAsync(schema, JsonSerializer.SerializeToElement(value), null, default);
        Assert.AreEqual(valid, result.IsValid);
        if (!valid)
        {
            Assert.AreEqual("json_schema_instance_format", result.Issues[0].Code);
            if (value.Length > 0) Assert.DoesNotContain(value, result.Issues[0].Message);
        }
    }

    [TestMethod]
    [DataRow("string", "reference", true)]
    [DataRow("string", "value", true)]
    [DataRow("string", "auto", true)]
    [DataRow("integer", "reference", false)]
    [DataRow("string", "other", false)]
    public async Task PresentationHintsAreStrictStringAnnotations(string type, string hint, bool valid)
    {
        var handler = new BuiltinJsonSchemaFormatHandler();
        var schema = Json($$"""{"type":"{{type}}","x-agentstration.presentation":"{{hint}}"}""");
        Assert.AreEqual(valid, (await handler.ValidateDefinitionAsync(schema, null, default)).IsValid);
    }

    [TestMethod]
    public async Task QueryFilterCompositionAcceptsTheUuidBranchAndRetainsOtherBranchConstraints()
    {
        var handler = new BuiltinJsonSchemaFormatHandler();
        var schema = Json("""
            {"type":"object","properties":{"request":{"type":"object","properties":{"filters":{"type":"array","maxItems":16,"items":{"oneOf":[
              {"type":"object","additionalProperties":false,"required":["field","operator","value"],"properties":{"field":{"type":"string","enum":["title"]},"operator":{"type":"string","enum":["eq","contains"]},"value":{"type":["string","null"]}}},
              {"type":"object","additionalProperties":false,"required":["field","operator","value"],"properties":{"field":{"type":"string","enum":["publishedAt"]},"operator":{"type":"string","enum":["eq","gt"]},"value":{"type":["string","null"],"format":"date-time"}}},
              {"type":"object","additionalProperties":false,"required":["field","operator","value"],"properties":{"field":{"type":"string","enum":["Id"]},"operator":{"type":"string","enum":["eq","ne"]},"value":{"type":"string","format":"uuid"}}}
            ]}}}}}}
            """);
        Assert.IsTrue((await handler.ValidateDefinitionAsync(schema, null, default)).IsValid);
        foreach (var filter in new[]
        {
            """{"field":"title","operator":"eq","value":""}""",
            """{"field":"title","operator":"contains","value":null}""",
            """{"field":"publishedAt","operator":"gt","value":"2026-12-04T14:00:00+01:00"}""",
            """{"field":"Id","operator":"eq","value":"123e4567-e89b-12d3-a456-426614174000"}"""
        })
            Assert.IsTrue((await handler.ValidateInstanceAsync(schema, Query(filter), null, default)).IsValid, filter);
        foreach (var filter in new[]
        {
            """{"field":"Id","operator":"contains","value":"123e4567-e89b-12d3-a456-426614174000"}""",
            """{"field":"Id","operator":"eq","value":"bad"}""",
            """{"field":"Id","operator":"eq","value":null}""",
            """{"field":"publishedAt","operator":"gt","value":"2026-12-04"}"""
        })
            Assert.IsFalse((await handler.ValidateInstanceAsync(schema, Query(filter), null, default)).IsValid, filter);
    }

    [TestMethod]
    public async Task NullableUuidAcceptsExplicitNullAndUnknownFormatsRemainUnsupported()
    {
        var handler = new BuiltinJsonSchemaFormatHandler();
        Assert.IsTrue((await handler.ValidateInstanceAsync(Json("""{"type":["string","null"],"format":"uuid"}"""), Json("null"), null, default)).IsValid);
        Assert.IsFalse((await handler.ValidateDefinitionAsync(Json("""{"type":"string","format":"unknown"}"""), null, default)).IsValid);
    }

    private static JsonElement Query(string filter) => Json("{\"request\":{\"filters\":[" + filter + "]}}");
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
