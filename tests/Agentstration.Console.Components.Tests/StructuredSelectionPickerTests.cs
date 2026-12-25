using System.Text.Json;
using Agentstration.JsonSchemaToEdm;
using Agentstration.Web.Components.Pages;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class StructuredSelectionPickerTests
{
    [TestMethod]
    public void OffersBothCollectionsAndTheirEnclosingObjectWithoutGuessing()
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","required":["chapters","appendices"],"properties":{
                "chapters":{"type":"array","items":{"type":"object","properties":{"name":{"type":"string"}}}},
                "appendices":{"type":"array","items":{"type":"object","properties":{"title":{"type":"string"}}}}
            }}
            """);
        var choices = JsonSchemaConverter.Recommend(schema, new(JsonSchemaConverter.Draft202012));
        Assert.IsNull(choices.Recommended);
        StructuralSelection? selection = null;
        var rendered = context.Render<StructuredSelectionPicker>(parameters => parameters
            .Add(view => view.Schema, schema)
            .Add(view => view.Candidates, choices.Candidates)
            .Add(view => view.ValueChanged, value => selection = value));
        var picker = rendered.Find("[data-testid='structured-materialization-node']");
        CollectionAssert.AreEquivalent(new[] { "", "/chapters", "/appendices" },
            picker.QuerySelectorAll("option:not([disabled])").Select(option => option.GetAttribute("value")!).ToArray());
        foreach (var path in new[] { "/chapters", "/appendices", "" })
        {
            picker.Change(path);
            Assert.AreEqual(choices.Candidates.Single(item => item.Selection.SourcePointer == path).Selection, selection);
            rendered.Render(parameters => parameters.Add(view => view.Value, selection));
        }
    }

    [TestMethod]
    [DataRow("en-US", "Root object")]
    [DataRow("fr-FR", "Objet racine")]
    public void SelectsNestedFieldsFromACollectionAndDropsUnselectedSiblings(string culture, string rootLabel)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        using var schema = JsonDocument.Parse("""
            {
              "type":"object",
              "properties":{
                "out/items":{"type":"array","items":{"$ref":"#/$defs/Entry"}}
              },
              "$defs":{"Entry":{"type":"object","properties":{
                "title":{"type":"string"},
                "author":{"type":"object","properties":{"name":{"type":"string"},"email":{"type":"string"}}},
                "tags":{"type":"array","items":{"type":"object","properties":{"tag":{"type":"string"}}}}
              }}}
            }
            """);
        StructuralSelection? selection = null;
        var rendered = context.Render<StructuredSelectionPicker>(parameters => parameters
            .Add(view => view.Schema, schema.RootElement)
            .Add(view => view.Value, new StructuralSelection("", []))
            .Add(view => view.ValueChanged, value => selection = value));

        var picker = rendered.Find("[data-testid='structured-materialization-node']");
        StringAssert.Contains(picker.TextContent, rootLabel);
        Assert.HasCount(2, picker.QuerySelectorAll("option"));
        picker.Change("/out~1items");
        Assert.IsNotNull(selection);
        Assert.AreEqual("/out~1items", selection.SourcePointer);
        rendered.Render(parameters => parameters.Add(view => view.Value, selection));
        rendered.Find("[data-field-path='/out~1items/author/name']").Change(true);
        Assert.IsNotNull(selection);
        rendered.Render(parameters => parameters.Add(view => view.Value, selection));
        rendered.Find("[data-field-path='/out~1items/tags/tag']").Change(true);

        Assert.IsNotNull(selection);
        Assert.HasCount(2, selection.Properties);
        Assert.AreEqual("author", selection.Properties[0].SourceName);
        Assert.AreEqual("name", selection.Properties[0].Children!.Single().SourceName);
        Assert.AreEqual("tag", selection.Properties[1].Children!.Single().SourceName);
        rendered.Render(parameters => parameters.Add(view => view.Value, selection));
        rendered.Find("[data-field-path='/out~1items/author/name']").Change(false);
        Assert.AreEqual("tags", selection!.Properties.Single().SourceName);
    }
}
