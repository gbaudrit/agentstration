using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Web.Components.JsonSchema;
using Agentstration.Web.Components.Schemas;
using Agentstration.Web.Components.State;
using Agentstration.Web.FlowDesigner.Backend;
using Agentstration.Web.FlowDesigner.Components;
using Agentstration.Web.FlowDesigner.Diagramming;
using Agentstration.Web.FlowDesigner.State;
using AngleSharp.Dom;
using Blazor.Diagrams;
using Blazor.Diagrams.Core.Anchors;
using Blazor.Diagrams.Core.Behaviors;
using Blazor.Diagrams.Core.Geometry;
using BlazorMonaco.Editor;
using Bunit;
using Bunit.JSInterop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using FlowDesignerComponent = Agentstration.Web.FlowDesigner.Components.FlowDesigner;

namespace Agentstration.Web.FlowDesigner.Tests;

public sealed partial class FlowDesignerReadOnlyTests
{
    [TestMethod]
    [DataRow("en-US", "The result port accepts returns")]
    [DataRow("fr-FR", "Le port result accepte les retours")]
    public async Task CanvasBodyAndDirectDropsPersistPortsAndRefuseAnUnrelatedReturn(string locale, string refusal)
    {
        using var culture = new CultureScope(locale);
        using var context = CreateContext();
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = JsonSerializer.SerializeToElement(new { type = "array" }),
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new ForeachFlowStepDefinition { Name = "loop" },
                new AgentFlowStepDefinition { Name = "classify", Agent = new("test-agent") },
                new AgentFlowStepDefinition { Name = "outside", Agent = new("test-agent") },
                new OutputFlowStepDefinition { Name = "done", Outcome = FlowOutputOutcome.Success }
            ],
            Transitions =
            [
                new("body", "loop", "process", "classify"),
                new("done", "loop", "completed", "done")
            ]
        };
        var backend = new BackendStub(readOnly: false, graph);
        context.Services.AddSingleton<IFlowDesignerBackend>(backend);
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub());
        context.Services.AddSingleton<FlowEditorStore>();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true).SetResult(new(0, 0, 1024, 768));
        var rendered = context.Render<FlowDesignerComponent>(parameters => parameters.Add(component => component.ResourceId, "parent"));
        var store = context.Services.GetRequiredService<FlowEditorStore>();
        var diagram = GetDiagram(rendered.FindComponent<FlowCanvas>().Instance);

        await DropAsync("classify", "success", loop => loop);
        rendered.WaitForAssertion(() => Assert.IsTrue(
            store.State.Resource!.Definition.Transitions.Any(edge => edge.FromStep == "classify"),
            string.Join(" ", rendered.FindAll(".flow-connection-feedback").Select(element => element.TextContent))));
        var returned = store.State.Resource!.Definition.Transitions.Single(edge => edge.FromStep == "classify");
        Assert.AreEqual("result", returned.TargetInput);
        Assert.AreEqual("result", rendered.Find("[data-testid='transition-target-input']").GetAttribute("value"));

        await DropAsync("input", "completed", loop => loop.Input);
        rendered.WaitForAssertion(() => Assert.AreEqual("input",
            store.State.Resource!.Definition.Transitions.FirstOrDefault(edge => edge.FromStep == "input")?.TargetInput,
            string.Join(" ", rendered.FindAll(".flow-connection-feedback").Select(element => element.TextContent))));

        var rows = store.State.Resource.Definition.Transitions.Count;
        await DropAsync("outside", "success", loop => loop.ProcessingResult!);
        Assert.AreEqual(rows, store.State.Resource.Definition.Transitions.Count);
        Assert.Contains(refusal, rendered.Find(".flow-connection-feedback").TextContent);

        await rendered.InvokeAsync(() => InvokeDesignerAsync(rendered.Instance, "SaveAsync"));
        Assert.IsNotNull(backend.LastSavedDefinition);
        var reopened = await backend.LoadAsync(new(ResourceNamespace.Default, "parent"), default);
        var saved = reopened.Resource.Definition;
        Assert.HasCount(rows, saved.Transitions);
        Assert.AreEqual("input", saved.Transitions.Single(edge => edge.FromStep == "input").TargetInput);
        Assert.AreEqual("result", saved.Transitions.Single(edge => edge.Id == returned.Id).TargetInput);
        Assert.IsFalse(saved.Transitions.Any(edge => edge.FromStep == "outside"));
        var projection = FlowDiagramMapper.Project(FlowDesignerDocument.From(saved));
        Assert.AreSame(projection.NodesByName["loop"].ProcessingResult,
            ((Blazor.Diagrams.Core.Anchors.SinglePortAnchor)projection.Links.Single(link => link.Id == returned.Id).Target).Port);

        Task DropAsync(string step, string eventName, Func<FlowDiagramNode, Blazor.Diagrams.Core.Models.Base.Model> releaseOn) =>
            rendered.InvokeAsync(() =>
            {
                var source = diagram.Nodes.OfType<FlowDiagramNode>().Single(node => node.Source.Name == step).Outputs.Single(port => port.EventName == eventName);
                var loop = diagram.Nodes.OfType<FlowDiagramNode>().Single(node => node.Source.Name == "loop");
                diagram.GetBehavior<Blazor.Diagrams.Core.Behaviors.DragNewLinkBehavior>()!.StartFrom(source, 0, 0);
                var point = diagram.GetScreenPoint(loop.Position.X + 100, loop.Position.Y + 70);
                diagram.TriggerPointerUp(releaseOn(loop), new Blazor.Diagrams.Core.Events.PointerEventArgs(point.X, point.Y, 0, 0,
                    false, false, false, 1, 0, 0, 0, 0, 0, locale == "fr-FR" ? "touch" : "mouse", true));
            });
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ReturningToInputDoesNotReplayACollectionPortDrop(bool reopenSettings, bool materialized)
    {
        using var context = CreateContext();
        var binding = new ResourceReference("news", TestScope, ResourceNamespace.Default);
        FlowCollectionSourceChoice Choice(string unit) => new("knowledge", binding, unit, $"list-{unit}", "live", unit, true,
            JsonSerializer.SerializeToElement(new { type = "object" }),
            JsonSerializer.SerializeToElement(new { type = "array", items = new { type = "object" } }));
        var graph = new FlowGraphDefinition
        {
            EntryStep = "existing",
            Steps = [
                new ForeachFlowStepDefinition
                {
                    Name = "existing",
                    Source = new() { Kind = "knowledge", Resource = binding, Output = "articles", Operation = "list-articles" }
                },
                new ForeachFlowStepDefinition { Name = "loop" }],
            Transitions = []
        };
        var backend = new BackendStub(readOnly: false, graph);
        context.Services.AddSingleton<IFlowDesignerBackend>(backend);
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub
        {
            CollectionSources = [Choice("articles"), Choice("alerts")]
        });
        context.Services.AddSingleton<FlowEditorStore>();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true).SetResult(new(0, 0, 1024, 768));
        var rendered = context.Render<FlowDesignerComponent>(parameters => parameters.Add(component => component.ResourceId, "sample"));
        var store = context.Services.GetRequiredService<FlowEditorStore>();
        static ForeachFlowStepDefinition Loop(FlowGraphDefinition definition) =>
            definition.Steps.OfType<ForeachFlowStepDefinition>().Single(step => step.Name == "loop");

        var canvas = rendered.FindComponent<FlowCanvas>().Instance;
        await rendered.InvokeAsync(() => canvas.CompleteCollectionBinding("loop", 0, "articles"));
        Assert.AreEqual("articles", Loop(store.State.Resource!.Definition).Source?.Output);
        rendered.Find("[data-testid='foreach-source-unit']").Change(materialized ? "" : "1");
        if (materialized) rendered.Find("[data-testid='foreach-collection']").Change("\"${input.records}\"");
        AssertSelection(Loop(store.State.Resource.Definition));
        var revision = store.State.LocalRevision;

        if (reopenSettings)
        {
            rendered.Find(".step-settings-close").Click();
            rendered.Find("[data-step-settings='loop']").Click();
        }
        else rendered.Find("[data-testid='step-settings-tab-configuration']").Click();
        rendered.Find("[data-testid='step-settings-tab-input']").Click();
        AssertSelection(Loop(store.State.Resource.Definition));
        Assert.AreEqual(revision, store.State.LocalRevision);

        rendered.Find(".step-settings-close").Click();
        await rendered.Find("[data-testid='flow-designer-save']").ClickAsync(new());
        var saved = await backend.LoadAsync(backend.LoadedTarget!, default);
        AssertSelection(Loop(saved.Resource.Definition));

        void AssertSelection(ForeachFlowStepDefinition loop)
        {
            Assert.AreEqual(materialized ? null : "alerts", loop.Source?.Output);
            Assert.AreEqual(materialized ? "${input.records}" : null, loop.ItemsMapping?.GetString());
        }
    }

    [TestMethod]
    public async Task CanvasForwardsUserSelectionAndDeselectWithoutEchoingParentSynchronization()
    {
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true).SetResult(new(0, 0, 1024, 768));
        var document = new FlowDesignerDocument([
            new("first", "input", "First", new(0, 0), null, ["completed"]),
            new("second", "transform", "Second", new(300, 0), null, ["completed"])], []);
        var selected = new List<string?>();
        var rendered = context.Render<FlowCanvas>(parameters => parameters.Add(value => value.Document, document)
            .Add(value => value.SelectedStepName, "first").Add(value => value.SelectedStepChanged, (string? name) => selected.Add(name)));
        Assert.IsEmpty(selected);
        var diagram = GetDiagram(rendered.Instance);
        var second = diagram.Nodes.OfType<FlowDiagramNode>().Single(node => node.Source.Name == "second");
        await rendered.InvokeAsync(() => diagram.SelectModel(second, unselectOthers: true));
        rendered.WaitForAssertion(() => Assert.AreEqual("second", selected.Last()));
        selected.Clear();
        await rendered.InvokeAsync(() => diagram.UnselectModel(second));
        rendered.WaitForAssertion(() => { Assert.HasCount(1, selected); Assert.IsNull(selected[0]); });
        selected.Clear();
        rendered.Render(parameters => parameters.Add(value => value.SelectedStepName, "first"));
        Assert.IsEmpty(selected);
    }

    [TestMethod]
    [DataRow("en-US", "Connect a collection source for ")]
    [DataRow("fr-FR", "Relier une source de collection pour ")]
    public async Task CanvasFitsAllStepsAndNamesEachCollectionAction(string locale, string action)
    {
        using var culture = new CultureScope(locale);
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.ComponentFactories.AddStub<FlowPortRenderer>();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true)
            .SetResult(new(0, 0, 364, 410));
        FlowDesignerNode Loop(string unit, double x) => new($"read-{unit}", "foreach", $"read-{unit}",
            new(x, 30), null, ["completed", "process", "error"])
        {
            CollectionSource = new() { Kind = "knowledge", Resource = new("metropolitan-news-collection"), Output = unit, Operation = "list" }
        };
        var requested = new List<string>();
        var document = new FlowDesignerDocument([Loop("news", -120), Loop("alerts", 520)], []);
        var rendered = context.Render<FlowCanvas>(parameters => parameters
            .Add(component => component.Document, document)
            .Add(component => component.SelectedStepName, "read-news")
            .Add(component => component.CollectionBindingRequested, (CollectionSourceDrop drop) => requested.Add(drop.Step)));
        var diagram = GetDiagram(rendered.Instance);
        rendered.WaitForAssertion(() => AssertCentered(364, 410));

        foreach (var unit in new[] { "news", "alerts" })
        {
            var handle = rendered.Find($"[data-collection-step='read-{unit}']");
            var label = $"{action}read-{unit} · Source default/metropolitan-news-collection / {unit}";
            Assert.AreEqual(label, handle.GetAttribute("aria-label"));
            Assert.AreEqual(label, handle.GetAttribute("title"));
            Assert.AreEqual(unit, handle.QuerySelector(".flow-collection-caption strong")!.TextContent);
            handle.Click();
        }
        CollectionAssert.AreEqual(new[] { "read-news", "read-alerts" }, requested);

        await rendered.InvokeAsync(() => diagram.SetContainer(new(0, 0, 1100, 520)));
        AssertCentered(1100, 520);
        await rendered.InvokeAsync(() => diagram.UpdatePan(40, 60));
        var pan = diagram.Pan;
        await rendered.InvokeAsync(() => diagram.SetContainer(new(0, 0, 364, 410)));
        Assert.AreEqual(pan, diagram.Pan);
        await rendered.InvokeAsync(rendered.Instance.Center);
        AssertCentered(364, 410);

        void AssertCentered(double width, double height)
        {
            var first = diagram.GetScreenPoint(-120, 30);
            var last = diagram.GetScreenPoint(520 + FlowDiagramNode.RenderedWidth, 30 + FlowDiagramNode.RenderedHeight);
            Assert.IsTrue(first.X > 0 && first.Y > 0 && last.X < width && last.Y < height);
            Assert.AreEqual(width - last.X, first.X, 0.01);
            Assert.AreEqual(height - last.Y, first.Y, 0.01);
        }
    }

    [TestMethod]
    public void CanvasLeavesTheMouseWheelToPageScrollingAndSupportsExplicitAndCtrlWheelZoom()
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true)
            .SetResult(new Rectangle(0, 0, 1024, 768));
        var rendered = context.Render<FlowCanvas>(parameters => parameters
            .Add(component => component.Document, new FlowDesignerDocument([], [])));
        var diagram = GetDiagram(rendered.Instance);

        Assert.IsFalse(diagram.Options.Zoom.Enabled);
        rendered.FindAll(".flow-zoom-controls button").Single(button => button.TextContent.Trim() == "+").Click();
        Assert.AreEqual(1.15, diagram.Zoom, 0.001);
        rendered.Instance.ApplyCtrlWheelZoom(-120);
        Assert.AreEqual(1.30, diagram.Zoom, 0.001);
    }

    [TestMethod]
    public void CanvasHidesErrorTransitionsUntilTheirSourceOrTransitionIsSelectedOrAllAreRequested()
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true)
            .SetResult(new Rectangle(0, 0, 1024, 768));
        var document = new FlowDesignerDocument(
            [
                new("agent", "agent", "Agent", new(20, 20), "sample-agent", ["success", "error"]),
                new("output", "output", "Output", new(300, 20), null, []),
                new("failure", "output", "Error", new(300, 220), null, [])
            ],
            [
                new("agent-success-output", "agent", "output", "success"),
                new("agent-error-failure", "agent", "failure", "error")
            ]);
        var rendered = context.Render<FlowCanvas>(parameters => parameters
            .Add(component => component.Document, document)
            .Add(component => component.Revision, 1));

        CollectionAssert.AreEquivalent(
            new[] { "agent-success-output" },
            GetDiagram(rendered.Instance).Links.Select(link => link.Id).ToArray());

        rendered.Render(parameters => parameters
            .Add(component => component.Document, document)
            .Add(component => component.Revision, 1)
            .Add(component => component.SelectedStepName, "agent"));
        Assert.AreEqual(2, GetDiagram(rendered.Instance).Links.Count);

        rendered.Render(parameters => parameters
            .Add(component => component.Document, document)
            .Add(component => component.Revision, 1)
            .Add(component => component.SelectedStepName, (string?)null)
            .Add(component => component.SelectedTransitionId, "agent-error-failure"));
        Assert.IsTrue(GetDiagram(rendered.Instance).Links.Any(link => link.Id == "agent-error-failure" && link.Selected));

        rendered.Render(parameters => parameters
            .Add(component => component.Document, document)
            .Add(component => component.Revision, 1)
            .Add(component => component.SelectedTransitionId, (string?)null)
            .Add(component => component.ShowAllErrorTransitions, true));
        Assert.AreEqual(2, GetDiagram(rendered.Instance).Links.Count);
    }

    [TestMethod]
    public async Task DeletingCanvasNodeUpdatesDraftAndDoesNotReappearAfterMovingAnotherNode()
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext();
        var definition = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "agent", Agent = new("welcome-agent") },
                new OutputFlowStepDefinition { Name = "output" }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-output", "agent", "success", "output")
            ]
        };
        context.Services.AddSingleton<IFlowDesignerBackend>(new BackendStub(readOnly: false, definition));
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub());
        context.Services.AddSingleton<FlowEditorStore>();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true)
            .SetResult(new Rectangle(0, 0, 1024, 768));

        var rendered = context.Render<FlowDesignerComponent>(parameters => parameters
            .Add(component => component.ResourceId, "sample"));
        var store = context.Services.GetRequiredService<FlowEditorStore>();
        var canvas = rendered.FindComponent<FlowCanvas>();
        var diagram = GetDiagram(canvas.Instance);
        var input = diagram.Nodes.OfType<FlowDiagramNode>().Single(node => node.Source.Name == "input");
        var agent = diagram.Nodes.OfType<FlowDiagramNode>().Single(node => node.Source.Name == "agent");
        var initialRevision = store.State.LocalRevision;

        Assert.IsFalse(await diagram.Options.Constraints.ShouldDeleteNode!(input));
        Assert.IsTrue(await diagram.Options.Constraints.ShouldDeleteNode!(agent));
        await rendered.InvokeAsync(() => diagram.SelectModel(input, unselectOthers: true));
        await rendered.InvokeAsync(() => KeyboardShortcutsDefaults.DeleteSelection(diagram).AsTask());
        Assert.IsTrue(diagram.Nodes.OfType<FlowDiagramNode>().Any(node => node.Source.Name == "input"));
        await rendered.InvokeAsync(() => diagram.SelectModel(agent, unselectOthers: true));
        await rendered.InvokeAsync(() => KeyboardShortcutsDefaults.DeleteSelection(diagram).AsTask());
        rendered.WaitForAssertion(() => Assert.IsFalse(store.State.Resource!.Definition.Steps.Any(step => step.Name == "agent")));
        Assert.IsEmpty(store.State.Resource!.Definition.Transitions);
        Assert.IsNull(store.State.Selection.StepName);
        Assert.AreEqual(initialRevision + 1, store.State.LocalRevision);
        Assert.AreEqual(FlowSaveState.UnsavedChanges, store.State.SaveState);

        canvas = rendered.FindComponent<FlowCanvas>();
        await rendered.InvokeAsync(() => canvas.Instance.StepMoved.InvokeAsync(new MoveStepCommand("output", new(300, 200))));
        Assert.IsFalse(store.State.Resource!.Definition.Steps.Any(step => step.Name == "agent"));
        Assert.IsFalse(store.State.Diagram.Nodes.Any(node => node.Name == "agent"));
        Assert.IsFalse(GetDiagram(canvas.Instance).Nodes.OfType<FlowDiagramNode>().Any(node => node.Source.Name == "agent"));
        Assert.AreEqual(initialRevision + 2, store.State.LocalRevision);
    }

    [TestMethod]
    public async Task SelectingCanvasTransitionShowsEditableMetadata()
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext();
        var definition = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" }, new OutputFlowStepDefinition { Name = "output" }],
            Transitions = [new("input-output", "input", "completed", "output")]
        };
        context.Services.AddSingleton<IFlowDesignerBackend>(new BackendStub(readOnly: false, definition));
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub());
        context.Services.AddSingleton<FlowEditorStore>();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true)
            .SetResult(new Rectangle(0, 0, 1024, 768));
        var rendered = context.Render<FlowDesignerComponent>(parameters => parameters
            .Add(component => component.ResourceId, "sample"));
        var diagram = GetDiagram(rendered.FindComponent<FlowCanvas>().Instance);

        await rendered.InvokeAsync(() => diagram.SelectModel(diagram.Links.Single(), unselectOthers: true));
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll("[data-testid='selected-transition-editor']")));
        await rendered.Find("[data-testid='transition-event']").ChangeAsync(new() { Value = "approved" });
        await rendered.Find("[data-testid='transition-condition']").ChangeAsync(new() { Value = "${input.approved}" });
        await rendered.Find("[data-testid='transition-priority']").ChangeAsync(new() { Value = "3" });

        var transition = context.Services.GetRequiredService<FlowEditorStore>().State.Resource!.Definition.Transitions.Single();
        Assert.AreEqual("input-output", transition.Id);
        Assert.AreEqual("approved", transition.Event);
        Assert.AreEqual("${input.approved}", transition.Condition);
        Assert.AreEqual(3, transition.Priority);
    }

    [TestMethod]
    public async Task SelectingInspectorTransitionSelectsCanvasLink()
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext();
        var definition = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" }, new OutputFlowStepDefinition { Name = "output" }],
            Transitions = [new("input-output", "input", "completed", "output")]
        };
        context.Services.AddSingleton<IFlowDesignerBackend>(new BackendStub(readOnly: false, definition));
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub());
        context.Services.AddSingleton<FlowEditorStore>();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true)
            .SetResult(new Rectangle(0, 0, 1024, 768));
        var rendered = context.Render<FlowDesignerComponent>(parameters => parameters
            .Add(component => component.ResourceId, "sample"));
        var diagram = GetDiagram(rendered.FindComponent<FlowCanvas>().Instance);

        await rendered.Find(".transition-list li > button:first-child").ClickAsync(new());

        rendered.WaitForAssertion(() => Assert.IsTrue(diagram.Links.Single().Selected));
    }

    [TestMethod]
    public async Task ReconnectingCanvasTransitionUpdatesItsTargetAndPreservesMetadata()
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext();
        var definition = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new TransformFlowStepDefinition { Name = "transform" },
                new OutputFlowStepDefinition { Name = "output" }
            ],
            Transitions = [new("route", "input", "completed", "transform", "${input.ready}", 4)]
        };
        context.Services.AddSingleton<IFlowDesignerBackend>(new BackendStub(readOnly: false, definition));
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub());
        context.Services.AddSingleton<FlowEditorStore>();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true)
            .SetResult(new Rectangle(0, 0, 1024, 768));
        var rendered = context.Render<FlowDesignerComponent>(parameters => parameters
            .Add(component => component.ResourceId, "sample"));
        var diagram = GetDiagram(rendered.FindComponent<FlowCanvas>().Instance);
        var output = diagram.Nodes.OfType<FlowDiagramNode>().Single(node => node.Source.Name == "output");

        await rendered.InvokeAsync(() => diagram.Links.Single().SetTarget(new SinglePortAnchor(output.Input)));

        var transition = context.Services.GetRequiredService<FlowEditorStore>().State.Resource!.Definition.Transitions.Single();
        Assert.AreEqual("input", transition.FromStep);
        Assert.AreEqual("output", transition.ToStep);
        Assert.AreEqual("completed", transition.Event);
        Assert.AreEqual("${input.ready}", transition.Condition);
        Assert.AreEqual(4, transition.Priority);
    }
}
