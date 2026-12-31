using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Web.FlowDesigner.Components;
using Agentstration.Web.FlowDesigner.Diagramming;
using Agentstration.Web.FlowDesigner.State;
using Blazor.Diagrams.Core.Geometry;
using Bunit;
using Bunit.JSInterop;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.FlowDesigner.Tests;

public sealed partial class FlowDesignerReadOnlyTests
{
    [TestMethod]
    [DataRow("en-US", "Workspace")]
    [DataRow("fr-FR", "Workspace")]
    public async Task HomonymousCollectionSourcesShowExactCoordinatesAndKeepEachBinding(string locale, string scopeLabel)
    {
        using var culture = new CultureScope(locale);
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true).SetResult(new Rectangle(0, 0, 1024, 768));
        context.ComponentFactories.AddStub<FlowPortRenderer>();

        var local = new ResourceReference("news", TestScope, new("pack.news"));
        var remoteScope = ResourceScopeRef.Workspace(Guid.Parse("11111111-1111-1111-1111-111111111112"));
        ResourceReference[] resources = [local, local with { Namespace = new("other") }, local with { ScopeRef = remoteScope }];
        var schema = JsonSerializer.SerializeToElement(new { type = "array", items = new { type = "object" } });
        var args = JsonSerializer.SerializeToElement(new { type = "object" });
        var choices = resources.Select(resource => new FlowCollectionSourceChoice(
            "knowledge", resource, "alerts", "list-alerts", "live", "Alerts", true, args, schema)).ToArray();
        var step = new ForeachFlowStepDefinition { Name = "loop" };
        var snapshot = context.Render<FlowCollectionSourceInspector>(p => p.Add(c => c.Owner, TestScope)
            .Add(c => c.Namespace, local.Namespace!.Value).Add(c => c.Step, step).Add(c => c.Choices, choices)
            .Add(c => c.Changed, changed => step = (ForeachFlowStepDefinition)changed));
        var documents = resources.Select((resource, index) => new FlowDesignerNode(
            $"loop-{index}", "foreach", "Loop", new(index * 280, 0), null, ["completed", "process", "error"])
        {
            CollectionSource = new()
            {
                Kind = "knowledge",
                Resource = index == 0 ? new(local.Name) : resource,
                Output = "alerts",
                Operation = "list-alerts",
                OutputRevision = "live"
            }
        }).ToArray();
        var doc = new FlowDesignerDocument(documents, []);
        var drops = new List<CollectionSourceDrop>();
        var canvas = context.Render<FlowCanvas>(p => p.Add(c => c.Document, doc).Add(c => c.CollectionChoices, choices)
            .Add(c => c.SelectedStepName, "loop-0").Add(c => c.CollectionOwner, TestScope)
            .Add(c => c.CollectionNamespace, local.Namespace!.Value)
            .Add(c => c.CollectionBindingRequested, (CollectionSourceDrop drop) => drops.Add(drop)));

        var labels = resources.Select(resource => $"{resource.Namespace!.Value.Value}/news · {scopeLabel} ({resource.ScopeRef!.Value.TargetId:D})").ToArray();
        var options = snapshot.FindAll("[data-testid=foreach-source-unit] option").Skip(1).ToArray();
        CollectionAssert.AreEqual(labels.Select(label => label + " / alerts").ToArray(), options.Select(option => option.TextContent).ToArray());
        var buttons = canvas.FindAll("[data-testid=flow-collection-resource]");
        CollectionAssert.AreEqual(labels, buttons.Select(button => button.TextContent.Trim()).ToArray());
        CollectionAssert.AreEqual(labels, buttons.Select(button => button.GetAttribute("title")).ToArray());

        var units = canvas.FindAll("[data-testid=flow-collection-unit-port]");
        var names = labels.Select(label => $"Source {label} / alerts").ToArray();
        CollectionAssert.AreEqual(names, units.Select(unit => unit.GetAttribute("aria-label")).ToArray());
        CollectionAssert.AreEqual(names, units.Select(unit => unit.GetAttribute("title")).ToArray());

        const string captionLabel = "[data-testid=flow-collection-port] > span";
        CollectionAssert.AreEqual(labels, canvas.FindAll(captionLabel).Select(label => label.TextContent).ToArray());
        var handles = canvas.FindAll("button[data-collection-step]").ToArray();
        for (var index = 0; index < handles.Length; index++)
            StringAssert.Contains(handles[index].GetAttribute("aria-label"), labels[index]);

        for (var index = 0; index < resources.Length; index++)
        {
            await snapshot.Find("[data-testid=foreach-source-unit]").ChangeAsync(index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.AreEqual(resources[index], step.Source!.Resource);
            snapshot.Render(p => p.Add(c => c.Step, step));
            await canvas.FindAll("[data-testid=flow-collection-resource]")[index].ClickAsync();
            Assert.AreEqual(new CollectionSourceDrop("loop-0", resources[index], null), drops[^1]);
            await canvas.FindAll("[data-testid=flow-collection-unit-port]")[index].ClickAsync();
            Assert.AreEqual(new CollectionSourceDrop("loop-0", resources[index], "alerts"), drops[^1]);
        }

        canvas.Render(p => p.Add(c => c.IsReadOnly, true));
        Assert.IsEmpty(canvas.FindAll("button[data-collection-step]"));
        CollectionAssert.AreEqual(labels, canvas.FindAll(captionLabel).Select(label => label.TextContent).ToArray());
    }
}
