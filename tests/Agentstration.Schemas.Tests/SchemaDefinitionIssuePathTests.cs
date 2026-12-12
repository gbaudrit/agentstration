using System.Text.Json;
using Agentstration.Schemas;

namespace Agentstration.Schemas.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class SchemaDefinitionIssuePathTests
{
    [TestMethod]
    public async Task BuiltinJsonSchemaValidationReturnsPathSpecificDefinitionAndInstanceIssues()
    {
        var handler = new BuiltinJsonSchemaFormatHandler();
        var invalidDefinition = JsonDocument.Parse(
            "{\"type\":\"object\",\"properties\":{\"age\":{\"type\":\"integer\",\"oneOf\":[]}}}").RootElement;

        var definitionResult = await handler.ValidateDefinitionAsync(invalidDefinition,
            BuiltinJsonSchemaFormatHandler.Draft202012, default);

        Assert.IsFalse(definitionResult.IsValid);
        Assert.IsTrue(definitionResult.Issues.Any(issue => issue.Code == "json_schema_union_invalid"
            && issue.Path == "$.properties.age.oneOf"));

        var definition = JsonDocument.Parse(
            "{\"type\":\"object\",\"properties\":{\"age\":{\"type\":\"integer\",\"minimum\":18}},\"required\":[\"age\"],\"additionalProperties\":false}").RootElement;
        var instance = JsonDocument.Parse("{\"age\":16,\"hidden\":true}").RootElement;
        var instanceResult = await handler.ValidateInstanceAsync(definition, instance,
            BuiltinJsonSchemaFormatHandler.Draft202012, default);

        Assert.IsFalse(instanceResult.IsValid);
        Assert.IsTrue(instanceResult.Issues.Any(issue => issue.Code == "json_schema_instance_minimum"
            && issue.Path == "$.age"));
        Assert.IsTrue(instanceResult.Issues.Any(issue => issue.Code == "json_schema_instance_additional_property"
            && issue.Path == "$.hidden"));
    }
}
