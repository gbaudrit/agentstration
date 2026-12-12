using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;

namespace Agentstration.Flows.Tests;

[TestClass]
public sealed class FlowCompositionValueTests
{
    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(2 * 1024 * 1024)]
    [DataRow(17 * 1024 * 1024)]
    public void CompositionUsesTheConfiguredSerializedByteBudget(int contentBytes)
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "string" });
        var value = JsonSerializer.SerializeToElement(new string('x', contentBytes));
        var size = JsonSerializer.SerializeToUtf8Bytes(value).Length;
        FlowCompositionSchema.ValidateValue(schema, value, maximumValueBytes: size);
        var failure = Assert.ThrowsExactly<FlowValidationException>(() =>
            FlowCompositionSchema.ValidateValue(schema, value, maximumValueBytes: size - 1));
        Assert.AreEqual("flow_composition_value_too_large", failure.Code);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(65_537, true)]
    [DataRow(1_048_576, true)]
    [DataRow(1_048_577, false)]
    public void CompositionValuesHaveAnIndependentBoundedPayloadBudget(int length, bool accepted)
    {
        using var document = JsonDocument.Parse("{\"value\":\"" + new string('x', length - 12) + "\"}");
        Assert.AreEqual(length, document.RootElement.GetRawText().Length);
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        if (accepted) FlowCompositionSchema.ValidateValue(schema, document.RootElement, maximumValueBytes: 1_048_576);
        else
        {
            var error = Assert.ThrowsExactly<FlowValidationException>(() => FlowCompositionSchema.ValidateValue(schema, document.RootElement, maximumValueBytes: 1_048_576));
            Assert.AreEqual("flow_composition_value_too_large", error.Code);
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CompositionSchemaRejectsUnsupportedKeywordsAndChecksOptionalPropertyTypes()
    {
        Assert.IsFalse(FlowCompositionSchema.IsAssignable(JsonSerializer.SerializeToElement(new { type = "object" }),
            JsonSerializer.SerializeToElement(new { type = "object", properties = new { count = new { type = "integer" } } })));
        Assert.IsFalse(FlowCompositionSchema.IsSupported(JsonSerializer.SerializeToElement(new { type = new[] { "string", "null" } })));
        Assert.IsFalse(FlowCompositionSchema.IsSupported(JsonSerializer.SerializeToElement(new { type = "string", not = new { type = "string" } })));
        Assert.ThrowsExactly<FlowValidationException>(() => FlowCompositionSchema.ValidateValue(JsonSerializer.SerializeToElement(new { type = "string", pattern = "^[a-z]+$" }), JsonSerializer.SerializeToElement("42")));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void UnconstrainedOutputTargetsAndNativeParameterValuesRetainRuntimeValidation()
    {
        var any = JsonSerializer.SerializeToElement(new { });
        var objectSchema = JsonSerializer.SerializeToElement(new { type = "object" });
        Assert.IsTrue(FlowCompositionSchema.IsAssignable(objectSchema, any));
        Assert.IsTrue(FlowCompositionSchema.IsAssignable(any, any));
        Assert.IsFalse(FlowCompositionSchema.IsAssignable(any, objectSchema));
        var openApiObject = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"value":{"type":["object","array","string","number","boolean","null"]},"number":{"type":"integer","format":"int64"}}}""");
        Assert.IsTrue(FlowCompositionSchema.IsAssignable(openApiObject, objectSchema));
        Assert.IsFalse(FlowCompositionSchema.IsAssignable(openApiObject, JsonSerializer.Deserialize<JsonElement>("""{"type":"object","required":["missing"]}""")));
        var parameters = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"equals":{}},"required":["equals"],"additionalProperties":false}""");
        var value = JsonSerializer.SerializeToElement(new { equals = new { active = true } });
        Assert.ThrowsExactly<FlowValidationException>(() => FlowCompositionSchema.ValidateValue(parameters, value));
        FlowCompositionSchema.ValidateValue(parameters, value, allowDynamicSchema: true);
        Assert.ThrowsExactly<FlowValidationException>(() => FlowCompositionSchema.ValidateValue(parameters, any, allowDynamicSchema: true));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ObjectWithoutBusinessContractStillRejectsTextAndTextIsNotParsedAsJson()
    {
        var graph = new FlowGraphDefinition { EntryStep = "input", Steps = [new InputFlowStepDefinition { Name = "input" }] };
        var text = JsonSerializer.SerializeToElement("{\"id\":1}");
        Assert.ThrowsExactly<FlowValidationException>(() => FlowRunService.ValidateInput(graph.ResolveInputSchema(), text));
        var unchanged = FlowInputValues.AdaptChildInput(text, FlowInputValues.ObjectSchema);
        Assert.AreEqual(JsonValueKind.String, unchanged.ValueKind);
        Assert.ThrowsExactly<FlowValidationException>(() => FlowRunService.ValidateInput(FlowInputValues.ObjectSchema, unchanged));
        Assert.ThrowsExactly<FlowValidationException>(() => FlowInputValues.AdaptChildInput(JsonSerializer.SerializeToElement(new { content = new string('x', 64) }), FlowInputValues.StringSchema, 16));
        Assert.AreEqual("object", graph.ResolveInputSchema()!.Value.GetProperty("type").GetString());
    }
}
