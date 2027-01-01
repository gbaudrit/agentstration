using System.Text.Json;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Microsoft.Extensions.AI;

namespace Agentstration.Runtime.Tests;

[TestClass]
public sealed class ModelOutputFormatSelectorTests
{
    [TestMethod]
    [DataRow("ollama", """{"type":"object"}""", false, false, "jsonObject")]
    [DataRow("ollama", """{"type":"object"}""", true, false, "jsonObject")]
    [DataRow("ollama", """{"type":"object"}""", false, true, "portable")]
    [DataRow("ollama", """{"type":"array","items":{"type":"string"}}""", false, false, "portable")]
    [DataRow("llamacpp", """{"type":"array","items":{"type":"string"}}""", false, false, "jsonSchema")]
    [DataRow("llamacpp", """{"type":"integer"}""", false, false, "jsonSchema")]
    [DataRow("llamacpp", """{"type":"object","anyOf":[{"type":"object"}]}""", false, false, "portable")]
    [DataRow("localai", """{"type":"object"}""", false, false, "portable")]
    public void EffectiveFormatUsesTheExactAdapterAndCallCapabilities(string provider, string schema, bool streaming, bool tools, string expected)
    {
        var contract = DataContracts.Declared(JsonSerializer.Deserialize<JsonElement>(schema), "agent:example", "application/json")!;
        var options = new ChatOptions();
        var result = ModelOutputFormatSelector.Apply(options, contract, Model(provider), streaming, tools);

        Assert.AreEqual(expected, result.Format);
        Assert.AreEqual(contract.Digest, result.ContractDigest);
        Assert.AreEqual(expected is "jsonObject" or "jsonSchema", options.ResponseFormat is not null);
        if (expected == "jsonSchema")
        {
            var actual = (ChatResponseFormatJson)options.ResponseFormat!;
            Assert.IsTrue(JsonElement.DeepEquals(contract.Schema!.Value, actual.Schema!.Value));
        }
    }

    [TestMethod]
    [DataRow(ModelFeatureSupport.Unknown)]
    [DataRow(ModelFeatureSupport.Emulated)]
    [DataRow(ModelFeatureSupport.Partial)]
    public void PartialOrUnknownSupportRetainsPortableValidation(ModelFeatureSupport support)
    {
        var contract = DataContracts.Declared(JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}"""), "agent:example")!;
        var options = new ChatOptions { ResponseFormat = ChatResponseFormat.Json };
        var result = ModelOutputFormatSelector.Apply(options, contract, Model("ollama", support), false, false);

        Assert.AreEqual("portable", result.Format);
        Assert.IsNull(options.ResponseFormat);
        Assert.ThrowsExactly<DataContractException>(() => DataContracts.ReadText(contract, "invalid JSON", "agent-output"));
    }

    [TestMethod]
    public void SharedProfileUsesTheInvocationContractAndRecognizesPlainText()
    {
        var model = Model("llamacpp");
        var options = new ChatOptions();
        Assert.AreEqual("text", ModelOutputFormatSelector.Apply(options, null, model, false, false).Format);
        var text = DataContracts.Declared(JsonSerializer.Deserialize<JsonElement>("""{"type":"string"}"""), "agent:text");
        Assert.AreEqual("text", ModelOutputFormatSelector.Apply(options, text, model, false, false).Format);
        foreach (var keyword in new[] { "title", "message" })
        {
            var schema = JsonSerializer.Deserialize<JsonElement>($$"""
                {"type":"object","properties":{"{{keyword}}":{"type":"string"} },"required":["{{keyword}}"]}
                """);
            var parent = DataContracts.Declared(schema, "flow:parent");
            var dynamicContract = DataContracts.Resolve(new() { Mode = DataContractMode.Dynamic, Source = "parent" }, null, parent, "agent:dynamic");
            var effective = ModelOutputFormatSelector.Apply(options, dynamicContract, model, false, false);
            Assert.AreEqual("jsonSchema", effective.Format);
            Assert.AreEqual(parent!.Digest, effective.ContractDigest);
            Assert.IsTrue(JsonElement.DeepEquals(schema, ((ChatResponseFormatJson)options.ResponseFormat!).Schema!.Value));
        }
        Assert.AreEqual("text", ModelOutputFormatSelector.Apply(options, null, model, false, false).Format);
        Assert.IsNull(options.ResponseFormat);
    }

    private static ModelChatClientMetadata Model(string provider, ModelFeatureSupport support = ModelFeatureSupport.Native)
    {
        var capabilities = new AgentRuntimeCapabilities
        {
            Streaming = new(CapabilitySupport.Native),
            StructuredOutput = new(CapabilitySupport.Native)
        };
        return new("shared", "shared", provider, provider, "test", ProviderCapabilities: capabilities,
            AdapterCapabilities: capabilities, Specification: new()
            {
                Features = new()
                {
                    Streaming = new() { Support = ModelFeatureSupport.Native },
                    StructuredOutput = new()
                    {
                        Support = support,
                        Formats = new Dictionary<ModelStructuredOutputFormat, ModelStructuredOutputFormatSpecification>
                        {
                            [ModelStructuredOutputFormat.JsonObject] = new(),
                            [ModelStructuredOutputFormat.JsonSchema] = new() { SupportsStrict = true }
                        }
                    }
                }
            });
    }
}
