using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Web.Components.Schemas;
using Agentstration.Web.FlowDesigner.Backend;
using Agentstration.Web.FlowDesigner.Components;
using Agentstration.Web.FlowDesigner.State;
using Blazor.Diagrams.Core.Geometry;
using Bunit;
using Bunit.JSInterop;
using Microsoft.Extensions.DependencyInjection;
using FlowDesignerComponent = Agentstration.Web.FlowDesigner.Components.FlowDesigner;

namespace Agentstration.Web.FlowDesigner.Tests;

public sealed partial class FlowDesignerReadOnlyTests
{
    [TestMethod]
    [DataRow("default")]
    [DataRow("pack.news")]
    public async Task CollectionDropsResolveOmittedCoordinatesAgainstTheFlowOwner(string ns)
    {
        using var context = CreateContext();
        var binding = new ResourceReference("news", TestScope, new(ns));
        var schema = JsonSerializer.SerializeToElement(new { type = "array", items = new { type = "object" } });
        FlowCollectionSourceChoice Choice(ResourceReference resource, string unit) =>
            new("knowledge", resource, unit, $"list-{unit}", "live", unit, true, JsonSerializer.SerializeToElement(new { type = "object" }), schema);
        ForeachFlowStepDefinition Loop(string unit, ResourceReference resource) => new()
        {
            Name = $"read-{unit}",
            Source = new() { Kind = "knowledge", Resource = resource, Output = unit, Operation = $"list-{unit}" }
        };
        var first = Loop("news", new(binding.Name, TestScope));
        var second = Loop("alerts", new(binding.Name));
        var graph = new FlowGraphDefinition { EntryStep = first.Name, Steps = [first, second], Transitions = [] };
        context.Services.AddSingleton<IFlowDesignerBackend>(new BackendStub(readOnly: false, graph));
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub
        {
            CollectionSources = [
                Choice(binding, "news"), Choice(binding, "alerts"),
                Choice(binding with { Namespace = new("other") }, "other-unit"),
                Choice(binding with { ScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) }, "external-unit")]
        });
        context.Services.AddSingleton<FlowEditorStore>();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true).SetResult(new Rectangle(0, 0, 1024, 768));
        var designer = context.Render<FlowDesignerComponent>(parameters => parameters
            .Add(component => component.ResourceId, "parent").Add(component => component.ScopeRef, TestScope)
            .Add(component => component.Namespace, new ResourceNamespace(ns)));
        var editor = context.Services.GetRequiredService<FlowEditorStore>();
        var cards = designer.FindAll("[data-collection-resource]");
        Assert.HasCount(3, cards);
        Assert.AreEqual(2, cards[0].QuerySelectorAll("[data-collection-unit]").Length);
        Assert.IsNull(first.Source!.Resource.Namespace);
        Assert.IsNull(second.Source!.Resource.ScopeRef);

        var canvas = designer.FindComponent<FlowCanvas>().Instance;
        await designer.InvokeAsync(() => canvas.CompleteCollectionBinding(first.Name, 0, null));
        var options = designer.Find("[data-testid='foreach-source-unit']").TextContent;
        StringAssert.Contains(options, "alerts");
        Assert.IsFalse(options.Contains("other-unit", StringComparison.Ordinal));
        Assert.IsFalse(options.Contains("external-unit", StringComparison.Ordinal));
        await designer.InvokeAsync(() => canvas.CompleteCollectionBinding(first.Name, 0, "alerts"));
        var changed = (ForeachFlowStepDefinition)editor.State.Resource!.Definition.Steps[0];
        Assert.AreEqual("alerts", changed.Source!.Output);
        Assert.AreEqual("list-alerts", changed.Source.Operation);
        Assert.AreEqual("live", changed.Source.OutputRevision);
        Assert.AreEqual(binding, changed.Source.Resource);
    }

    [TestMethod]
    [DataRow("en-US", "Array to process")]
    [DataRow("fr-FR", "Tableau à parcourir")]
    public async Task CollectionAuthoringUsesThePublishedOfferAndDisplaysOnlyTheUsedOutput(string cultureName, string arrayLabel)
    {
        using var culture = new CultureScope(cultureName);
        using var context = CreateContext();
        var definition = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [
                new InputFlowStepDefinition { Name = "input" },
                new ForeachFlowStepDefinition { Name = "iterate" },
                new TransformFlowStepDefinition { Name = "work", Mapping = JsonSerializer.SerializeToElement("${input}") },
                new OutputFlowStepDefinition { Name = "done" }],
            Transitions = [
                new("start", "input", "completed", "iterate"),
                new("dispatch", "iterate", "process", "work"),
                new("return", "work", "completed", "iterate") { TargetInput = "result" },
                new("finish", "iterate", "completed", "done")]
        };
        var binding = new ResourceReference("specimen-binding", TestScope, ResourceNamespace.Default);
        var backend = new BackendStub(readOnly: false, definition);
        context.Services.AddSingleton<IFlowDesignerBackend>(backend);
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub
        {
            CollectionSources = [
                new("knowledge", binding, "specimens", "list-specimens", "live", "List specimens", true,
                    JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}"""),
                    JsonSerializer.Deserialize<JsonElement>("""
                        {"type":"object","properties":{
                            "records":{"type":"array","items":{"type":"object","properties":{"label":{"type":"string"}}}},
                            "warnings":{"type":"array","items":{"type":"string"}}
                        }}
                        """)),
                new("knowledge", binding, "measurements", "list-measurements", "latest", "List measurements", true,
                    JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}"""),
                    JsonSerializer.Deserialize<JsonElement>("""{"type":"array","items":{"type":"integer"}}"""))
            ]
        });
        context.Services.AddSingleton<FlowEditorStore>();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true).SetResult(new Rectangle(0, 0, 1024, 768));
        var designer = context.Render<FlowDesignerComponent>(parameters => parameters.Add(component => component.ResourceId, "parent"));
        var editor = context.Services.GetRequiredService<FlowEditorStore>();
        await designer.InvokeAsync(() => designer.FindComponent<FlowCanvas>().Instance.CompleteCollectionBinding("iterate", 0, null));
        var search = designer.Find("[data-testid='foreach-source-search']");
        Assert.IsTrue(string.IsNullOrEmpty(search.GetAttribute("value")));
        search.Input("MENS");
        Assert.AreEqual("MENS", search.GetAttribute("value"));
        var filtered = designer.Find("[data-testid='foreach-source-unit']").TextContent;
        StringAssert.Contains(filtered, "specimens");
        Assert.IsFalse(filtered.Contains("measurements", StringComparison.Ordinal));
        search.Input("");
        designer.Find("[data-testid='foreach-source-unit']").Change("0");
        designer.Find("[data-testid='foreach-source-array']").Change("0");
        designer.Find("[data-testid='foreach-source-arguments']").Change("""{"request":{"pageSize":2}}""");

        var saveCount = backend.SaveCount;
        designer.Find("[data-testid='foreach-source-arguments']").Change("{ unfinished");
        Assert.IsTrue(designer.Find("[data-testid=flow-designer-save]").HasAttribute("disabled"));
        await designer.InvokeAsync(() => editor.SetMode(FlowEditorMode.Split));
        Assert.IsTrue(designer.Find("[data-testid=flow-designer-validation-run]").HasAttribute("disabled"));
        Assert.IsTrue(designer.Find(".source-editor header button").HasAttribute("disabled"));
        Assert.IsFalse(designer.FindComponent<FlowSourceEditor>().Instance.IsReadOnly);
        await designer.InvokeAsync(() => editor.SetMode(FlowEditorMode.Designer));

        await designer.Find("[data-testid=step-settings-tab-configuration]").ClickAsync();
        designer.Find("[data-testid=foreach-maximum-items]").Change("129");
        designer.Find("[data-testid=foreach-maximum-concurrency]").Change("2");
        Assert.AreEqual("129", designer.Find("[data-testid=foreach-maximum-items]").GetAttribute("value"));
        await designer.InvokeAsync(() => InvokeDesignerAsync(designer.Instance, "PublishAsync"));
        Assert.IsNull(backend.LastPublishVersion);

        await Task.Delay(TimeSpan.FromSeconds(1.7));
        Assert.AreEqual(saveCount, backend.SaveCount);
        await designer.Find("[data-testid=step-settings-tab-input]").ClickAsync();
        Assert.AreEqual("{ unfinished", designer.Find("[data-testid='foreach-source-arguments']").GetAttribute("value"));
        designer.Find("[data-testid='foreach-source-arguments']").Change("""{"request":{"pageSize":2}}""");
        Assert.IsTrue(designer.Find("[data-testid=flow-designer-save]").HasAttribute("disabled"));

        designer.Find("[data-testid='foreach-source-maximum-pages']").Change("0");
        Assert.AreEqual("0", designer.Find("[data-testid='foreach-source-maximum-pages']").GetAttribute("value"));
        designer.Find("[data-testid='foreach-source-array']").Change("0");
        Assert.AreEqual("0", designer.Find("[data-testid='foreach-source-maximum-pages']").GetAttribute("value"));
        designer.Find("[data-testid='foreach-source-maximum-pages']").Change("1");
        await designer.Find("[data-testid=step-settings-tab-configuration]").ClickAsync();
        Assert.AreEqual("129", designer.Find("[data-testid=foreach-maximum-items]").GetAttribute("value"));
        designer.Find("[data-testid=foreach-maximum-items]").Change("8");
        Assert.IsFalse(designer.Find("[data-testid=flow-designer-save]").HasAttribute("disabled"));
        await designer.InvokeAsync(() => editor.SetMode(FlowEditorMode.Split));
        Assert.IsFalse(designer.Find("[data-testid=flow-designer-validation-run]").HasAttribute("disabled"));
        Assert.IsFalse(designer.Find(".source-editor header button").HasAttribute("disabled"));
        await designer.InvokeAsync(() => editor.SetMode(FlowEditorMode.Designer));

        await designer.Find("[data-testid=step-settings-tab-input]").ClickAsync();
        var step = editor.State.Resource!.Definition.Steps.OfType<ForeachFlowStepDefinition>().Single();
        Assert.AreEqual("specimens", step.Source!.Output);
        Assert.AreEqual("live", step.Source.OutputRevision);
        CollectionAssert.AreEqual(new[] { "records" }, step.Source.ArrayPath.ToArray());
        Assert.AreEqual(2, step.Source.Arguments!.Value.GetProperty("request").GetProperty("pageSize").GetInt32());
        Assert.IsTrue(designer.FindComponents<SchemaDocumentEditor>().Any(component =>
            component.Instance.Value.TryGetProperty("properties", out var fields) && fields.TryGetProperty("label", out _)));
        StringAssert.Contains(designer.Markup, arrayLabel);
        var ports = designer.FindAll("[data-testid='flow-collection-port']");
        Assert.HasCount(1, ports);
        StringAssert.Contains(ports[0].TextContent, "specimens");
        Assert.IsFalse(ports[0].TextContent.Contains("measurements", StringComparison.Ordinal));

        await designer.InvokeAsync(() => InvokeDesignerAsync(designer.Instance, "PublishAsync"));
        Assert.IsNotNull(backend.LastPublishVersion);
        var reopened = await backend.LoadAsync(backend.LoadedTarget!, default);
        var restored = reopened.Resource.Definition.Steps.OfType<ForeachFlowStepDefinition>().Single().Source;
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(step.Source), JsonSerializer.SerializeToElement(restored)));

        await designer.InvokeAsync(() => designer.FindComponent<FlowCanvas>().Instance.CompleteCollectionBinding("iterate", 0, "specimens"));
        Assert.AreEqual("specimens", editor.State.Resource!.Definition.Steps.OfType<ForeachFlowStepDefinition>().Single().Source!.Output);
        designer.Find("[data-testid='foreach-source-unit']").Change("1");
        Assert.IsEmpty(designer.FindAll("[data-testid='foreach-source-array']"));
        Assert.IsEmpty(editor.State.Resource!.Definition.Steps.OfType<ForeachFlowStepDefinition>().Single().Source!.ArrayPath);
    }

    [TestMethod]
    [DataRow("en-US", "This offer returns no collection.", "This collection offer is unavailable.")]
    [DataRow("fr-FR", "Cette offre ne renvoie aucune collection.", "Cette offre de collection est indisponible.")]
    public void CollectionInspectorDistinguishesMissingArraysFromUnavailableOffers(string cultureName, string noArray, string unavailable)
    {
        using var culture = new CultureScope(cultureName);
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var binding = new ResourceReference("specimen-binding", TestScope, ResourceNamespace.Default);
        var choice = new FlowCollectionSourceChoice("knowledge", binding, "specimens", "count", "live", "Count specimens", true,
            JsonSerializer.SerializeToElement(new { type = "object" }),
            JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"count":{"type":"integer"}}}"""));
        var step = new ForeachFlowStepDefinition
        {
            Name = "count",
            Source = new()
            {
                Kind = choice.Kind,
                Resource = binding,
                Output = choice.Unit,
                Operation = choice.Operation,
                OutputRevision = choice.Revision
            }
        };
        var inspector = context.Render<FlowCollectionSourceInspector>(parameters => parameters
            .Add(component => component.Step, step).Add(component => component.Owner, TestScope)
            .Add(component => component.Choices, [choice]));
        StringAssert.Contains(inspector.Find("[role='alert']").TextContent, noArray);
        Assert.IsEmpty(inspector.FindAll("[data-testid='foreach-source-array']"));

        inspector.Render(parameters => parameters.Add(component => component.Choices, []));
        StringAssert.Contains(inspector.Find("[role='status']").TextContent, unavailable);
        Assert.IsEmpty(inspector.FindAll("[data-testid='foreach-source-offer']"));
        Assert.IsNotNull(inspector.Find("button.button-secondary"));
    }
}
