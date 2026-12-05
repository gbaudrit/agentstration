using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Functions.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSourceEditorTests
{
    [TestMethod]
    public async Task ContractRefreshKeepsTheGuidedControlMountedAndClearingARequiredCollectionRemovesItsDerivedBinding()
    {
        using var context = await PreviewContextAsync();
        context.Services.AddSingleton<ITransformationFunctionsClient>(new FunctionClientStub(explodeInput: true));
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"title":{"type":"string"}}}}}}""");
        var input = new SchemaBindingSnapshot("declared", SchemaFormatIds.JsonSchema, null, schema, "input-hash");
        var collections = JsonCollectionContracts.Discover(input).Collections;
        IReadOnlyList<FlowCompositionCall> calls = [PreviewCall("/items") with { DerivedItemSchemaParentHash = input.DefinitionHash,
            Parameters = JsonSerializer.SerializeToElement(new { path = "/items", itemSchema = collections[0].Binding }, JsonSerializerOptions.Web) }];
        var client = new PreviewClient
        {
            Analyze = request => Task.FromResult(new SourceSequenceAnalysis(request.Calls,
            [new(1, input, input, SequenceCompatibility.Verified, collections)]))
        };
        context.Services.AddSingleton<ISourceAuthoringClient>(client);
        var rendered = context.Render<FlowSequenceEditor>(p => p.Add(c => c.Value, calls).Add(c => c.ValueChanged, value => calls = value));
        var picker = rendered.Find("[data-testid=source-collection-path]");
        Assert.IsTrue(picker.HasAttribute("required"));
        var pending = new TaskCompletionSource<SourceSequenceAnalysis>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Analyze = _ => pending.Task;
        picker.Change("");
        Assert.IsFalse(calls[0].Parameters.TryGetProperty("path", out _));
        Assert.IsFalse(calls[0].Parameters.TryGetProperty("itemSchema", out _));
        Assert.IsNull(calls[0].DerivedItemSchemaParentHash);
        rendered.Render(p => p.Add(c => c.Value, calls));
        try
        {
            Assert.AreEqual(picker.Id, rendered.Find("[data-testid=source-collection-path]").Id);
            Assert.IsFalse(rendered.Find("[data-testid=source-collection-path]").HasAttribute("disabled"));
            Assert.AreEqual("updating", rendered.Find("[data-testid=flow-sequence-editor]").GetAttribute("data-contract-state"));
            Assert.IsEmpty(rendered.FindAll("[data-testid=sequence-compatibility]"));
        }
        finally { pending.SetResult(new(calls, [new(1, input, null, SequenceCompatibility.Verified, collections) { ConfigurationError = "required" }])); }
        rendered.WaitForAssertion(() => Assert.AreEqual("current", rendered.Find("[data-testid=flow-sequence-editor]").GetAttribute("data-contract-state")));
        Assert.AreEqual(picker.Id, rendered.Find("[data-testid=source-collection-path]").Id);
        Assert.IsEmpty(rendered.FindAll("[data-testid=sequence-compatibility]"));
    }

    [TestMethod]
    [DataRow("en-US", "Collapse all", "Expand all", "Disabled")]
    [DataRow("fr-FR", "Tout replier", "Tout déplier", "Désactivé")]
    public async Task CollapsingDoesNotSelectReplayOrEditAndDisabledCardsKeepTheirParameters(string locale, string collapseAll, string expandAll, string disabled)
    {
        using var culture = new TestCultureScope(locale);
        using var context = await PreviewContextAsync();
        var client = new PreviewClient { Sample = PreviewSample() };
        context.Services.AddSingleton<ISourceAuthoringClient>(client);
        IReadOnlyList<FlowCompositionCall> calls = [PreviewCall("/a"), PreviewCall("/b")];
        var edits = 0;
        var rendered = context.Render<FlowSequenceEditor>(p => p.Add(c => c.Value, calls).Add(c => c.PreparedSample, client.Sample)
            .Add(c => c.ValueChanged, value => { calls = value; edits++; }));
        rendered.FindAll("[data-testid=source-sequence-select]")[0].Click();
        rendered.FindAll("[data-testid=source-step-collapse]")[1].Click();
        Assert.AreEqual("1", rendered.Find("[data-testid=source-sequence-preview]").GetAttribute("data-selected-position"));
        Assert.AreEqual(0, edits);
        Assert.AreEqual(0, client.Replays);
        rendered.FindAll("[data-testid=source-step-enabled]")[0].Change(false);
        rendered.Render(p => p.Add(c => c.Value, calls));
        Assert.IsTrue(calls[0].Disabled);
        Assert.AreEqual("/a", calls[0].Parameters.GetProperty("path").GetString());
        Assert.Contains(disabled, rendered.FindAll("[data-testid=flow-sequence-call]")[0].TextContent);
        rendered.FindAll("button").Single(b => b.TextContent == collapseAll).Click();
        Assert.IsTrue(rendered.FindAll("[data-testid=flow-sequence-call] .source-step-editor").All(e => e.HasAttribute("hidden")));
        rendered.FindAll("button").Single(b => b.TextContent == expandAll).Click();
        Assert.IsTrue(rendered.FindAll("[data-testid=flow-sequence-call] .source-step-editor").All(e => !e.HasAttribute("hidden")));
        Assert.AreEqual(1, edits);
    }
}

[TestClass]
public sealed class JsonProjectionPropertyPickerTests
{
    [TestMethod]
    public void RapidSelectionsRetainEarlierChoicesBeforeTheParentRendersAgain()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(o => o.ResourcesPath = "Resources");
        IReadOnlyList<string> selected = [];
        var rendered = context.Render<JsonProjectionPropertyPicker>(p => p.Add(c => c.Options,
            [new("/title", "title", "string", 0, false, false), new("/link", "link", "string", 0, false, false)])
            .Add(c => c.PathsChanged, value => selected = value));
        rendered.Find("[data-property-path='/title'] input").Change(true);
        rendered.Find("[data-property-path='/link'] input").Change(true);
        CollectionAssert.AreEquivalent(new[] { "/title", "/link" }, selected.ToArray());
        rendered.Find("[data-property-path='/title'] input").Change(false);
        CollectionAssert.AreEqual(new[] { "/link" }, selected.ToArray());
    }

    [TestMethod]
    [DataRow("en-US", "Properties to keep")]
    [DataRow("fr-FR", "Propriétés à conserver")]
    public void RequiredPropertySelectionPreservesNestedSiblingsAndDoesNotChangeWithSearch(string locale, string label)
    {
        using var culture = new TestCultureScope(locale);
        using var context = new BunitContext();
        context.Services.AddLocalization(o => o.ResourcesPath = "Resources");
        IReadOnlyList<JsonProjectionProperty> options =
        [new("/title", "title", "string", 0, true, false), new("/metadata", "metadata", "object", 0, false, true),
         new("/metadata/author", "author", "string", 1, false, false), new("/metadata/category", "category", "string", 1, false, false)];
        IReadOnlyList<string> paths = ["/title", "/metadata"];
        var rendered = context.Render<JsonProjectionPropertyPicker>(p => p.Add(c => c.Options, options).Add(c => c.Paths, paths).Add(c => c.PathsChanged, value => paths = value));
        Assert.Contains(label, rendered.Find("label").TextContent);
        Assert.IsNotNull(rendered.Find(".field-required"));
        Assert.HasCount(options.Count, rendered.FindAll("input[type=checkbox]").Select(input => input.Id).Distinct());
        rendered.Find("[data-property-path='/metadata/author'] input").Change(false);
        CollectionAssert.AreEquivalent(new[] { "/title", "/metadata/category" }, paths.ToArray());
        rendered.Render(p => p.Add(c => c.Paths, paths));
        Assert.AreEqual("mixed", rendered.Find("[data-property-path='/metadata'] input").GetAttribute("aria-checked"));
        rendered.Render(p => p.Add(c => c.ReadOnly, true));
        Assert.IsTrue(rendered.Find("fieldset").HasAttribute("disabled"));
    }
}
