using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Functions.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Web.FlowDesigner.Backend;
using Agentstration.Web.FlowDesigner.Components;
using Agentstration.Web.FlowDesigner.Components.Functions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.FlowDesigner.Tests;

public sealed partial class FlowDesignerReadOnlyTests
{
    [TestMethod]
    public void WholeContentCanBeSelectedExplicitlyAndReadOnlyPreventsChanges()
    {
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var reference = new FunctionReference("select", "1.0.0", TestScope);
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"value":{},"path":{"type":"string"}},"required":["value","path"]}""");
        var function = new ResolvedTransformationFunction(reference, new("native", "1.0.0", TestScope), "json.select", "1.0.0", schema, JsonSerializer.Deserialize<JsonElement>("{}"));
        var call = new FlowCompositionCall { Function = reference };
        var rendered = context.Render<ContentPathEditor>(parameters => parameters.Add(value => value.Function, function)
            .Add(value => value.Value, call).Add(value => value.ValueChanged, value => call = value));
        Assert.IsFalse(rendered.Find("input[type=checkbox]").HasAttribute("disabled"));
        rendered.Find("input[type=checkbox]").Change(true);
        Assert.AreEqual("", call.Parameters.GetProperty("path").GetString());
        rendered.Render(parameters => parameters.Add(value => value.Value, call).Add(value => value.ReadOnly, true));
        Assert.IsTrue(rendered.Find("input[type=checkbox]").HasAttribute("disabled"));
        Assert.IsTrue(rendered.Find("input:not([type=checkbox])").HasAttribute("disabled"));
    }

    [TestMethod]
    [DataRow("en-US", "unavailable in this context")]
    [DataRow("fr-FR", "indisponible dans ce contexte")]
    public void UnavailableContentFunctionPreservesItsConfigurationWithoutExposingInvocationMapping(string culture, string explanation)
    {
        using var locale = new CultureScope(culture);
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var step = new TransformFlowStepDefinition
        {
            Name = "convert",
            Mode = "Content",
            Function = new("missing", "1.0.0", TestScope),
            Mapping = JsonSerializer.SerializeToElement("${transition.output}"),
            FunctionParameters = JsonSerializer.Deserialize<JsonElement>("""{"path":"/items"}""")
        };
        var rendered = context.Render<FlowTransformInspector>(parameters => parameters.Add(value => value.Step, step)
            .Add(value => value.ActiveTab, FlowStepSettingsTab.Configuration));
        Assert.Contains(explanation, rendered.Find("[role=status]").TextContent);
        Assert.IsEmpty(rendered.FindAll("[data-testid=transform-mapping]"));
        Assert.AreEqual("/items", step.FunctionParameters!.Value.GetProperty("path").GetString());
    }

    [TestMethod]
    [DataRow("en-US", "Collection to extract")]
    [DataRow("fr-FR", "Collection à extraire")]
    public void ContentFunctionUsesTheSharedRequiredCollectionPickerAndKeepsExactContentEvidence(string culture, string label)
    {
        using var locale = new CultureScope(culture);
        using var context = CreateContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var content = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"title":{"type":"string"}}}}},"required":["items"]}""");
        var input = new SchemaBindingSnapshot("declared", "json-schema", null, content, "input-hash",
            new() { Name = "news", Version = "1.0.0", ScopeRef = TestScope, Namespace = ResourceNamespace.Default }, Guid.NewGuid(), 1);
        var collections = JsonCollectionContracts.Discover(input).Collections;
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"value":{},"path":{"type":"string"},"itemSchema":{"type":"object","x-agentstration-schema-binding":true}},"required":["value","path"]}""");
        var reference = new FunctionReference("extract", "1.0.0", TestScope);
        var function = new ResolvedTransformationFunction(reference, new("native", "1.0.0", TestScope), "json.explode", "1.0.0", schema, JsonSerializer.Deserialize<JsonElement>("{}"));
        TransformFlowStepDefinition step = new() { Name = "extract", Function = reference, Mode = "Content" };
        var contract = new SequenceStepContract(1, input, input with { Content = FunctionContentSchemas.Records(collections[0].Item.Content), Source = null }, SequenceCompatibility.Verified, collections);
        var editor = context.Render<FlowTransformInspector>(parameters => parameters.Add(value => value.Step, step)
            .Add(value => value.Functions, [new FlowDesignerFunction("Extract", function)])
            .Add(value => value.ContentContract, contract).Add(value => value.ActiveTab, FlowStepSettingsTab.Configuration)
            .Add(value => value.Changed, value => step = (TransformFlowStepDefinition)value));
        Assert.IsNotNull(editor.FindComponent<JsonExplodeEditor>());
        Assert.AreEqual("false", editor.Find("[data-testid=function-content-contracts]").GetAttribute("aria-busy"));
        Assert.Contains(label, editor.FindComponent<JsonExplodeEditor>().Find("label").TextContent);
        Assert.IsEmpty(editor.FindAll("[data-testid=transform-mapping]"));
        Assert.DoesNotContain("json.records/v1", editor.Markup);
        Assert.Contains("JSON ·", editor.Find("[data-testid=function-content-contracts]").TextContent);
        var picker = editor.Find("[data-testid=source-collection-path]");
        Assert.IsTrue(picker.HasAttribute("required"));
        picker.Change("path:/items");
        Assert.AreEqual("Content", step.Mode);
        Assert.AreEqual("${transition.output}", step.Mapping!.Value.GetString());
        Assert.AreEqual("/items", step.FunctionParameters!.Value.GetProperty("path").GetString());
        Assert.AreEqual("input-hash", step.DerivedItemSchemaParentHash);
        var binding = step.FunctionParameters.Value.GetProperty("itemSchema").Deserialize<SchemaBinding>(JsonSerializerOptions.Web)!;
        Assert.AreEqual("1.0.0", binding.Reference!.Version);
        Assert.AreEqual("/properties/items/items", binding.Reference.SchemaPath);
        editor.Render(parameters => parameters.Add(value => value.Step, step).Add(value => value.ReadOnly, true));
        Assert.IsTrue(editor.Find("[data-testid=source-collection-path]").HasAttribute("disabled"));
    }

    [TestMethod]
    [DataRow("RSS conversion")]
    [DataRow("Invoice conversion")]
    public void XmlEditorIsSelectedByTheGenericEngineRatherThanTheInputFormatName(string displayName)
    {
        using var context = CreateContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var input = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"value":{"type":"string"}},"required":["value"]}""");
        var function = new ResolvedTransformationFunction(new(displayName.Replace(' ', '-').ToLowerInvariant(), "1.0.0", TestScope),
            new("native", "1.0.0", TestScope), "xml.to_json", "1.0.0", input, JsonSerializer.Deserialize<JsonElement>("{}"));
        var component = context.Render<FunctionContentEditor>(parameters => parameters.Add(value => value.Function, function)
            .Add(value => value.Value, new FlowCompositionCall { Function = function.Reference }));
        Assert.IsNotNull(component.FindComponent<XmlToJsonEditor>());
    }
}
