using Agentstration.Flows;
using Agentstration.Web.FlowDesigner.Components;
using Agentstration.Web.FlowDesigner.Diagramming;
using Agentstration.Web.FlowDesigner.State;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.FlowDesigner.Tests;

[TestClass]
public sealed class FlowNodeWidgetTests
{
    [TestMethod]
    public async Task PortChangesBeforeAnInteractiveRenderDoNotMeasureAnAbsentElement()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var diagram = new Blazor.Diagrams.BlazorDiagram();
        diagram.SetContainer(new(0, 0, 1000, 800));
        var node = new FlowDiagramNode(new("transform", "transform", "Convert", new(0, 0), null, ["completed"]));
        await using (var renderer = new Microsoft.AspNetCore.Components.Web.HtmlRenderer(context.Services,
            context.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()))
        {
            RenderFragment child = builder =>
            {
                builder.OpenComponent<FlowPortRenderer>(0);
                builder.AddAttribute(1, "Port", node.Input);
                builder.CloseComponent();
            };
            await renderer.Dispatcher.InvokeAsync(async () => await renderer.RenderComponentAsync<CascadingValue<Blazor.Diagrams.BlazorDiagram>>(
                ParameterView.FromDictionary(new Dictionary<string, object?> { ["Value"] = diagram, ["ChildContent"] = child })));
            await renderer.Dispatcher.InvokeAsync(() => node.Input.Refresh());
        }
        Assert.IsEmpty(context.JSInterop.Invocations);
    }

    [TestMethod]
    public async Task StaticCanvasPrerenderAndDisposalNeverCallTheBrowser()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        await using (var renderer = new Microsoft.AspNetCore.Components.Web.HtmlRenderer(context.Services,
            context.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()))
        {
            await renderer.Dispatcher.InvokeAsync(async () => await renderer.RenderComponentAsync<FlowCanvas>(ParameterView.Empty));
        }
        Assert.IsEmpty(context.JSInterop.Invocations);
    }

    [TestMethod]
    public void ReplacingANodeDoesNotReusePortRenderersBoundToTheRemovedModel()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.ComponentFactories.AddStub<FlowPortRenderer>();
        var source = new FlowDesignerNode("transform", "transform", "Convert", new(0, 0), null, ["completed"]);
        var rendered = context.Render<FlowNodeWidget>(parameters => parameters.Add(component => component.Node, new FlowDiagramNode(source)));
        var previous = rendered.FindComponents<Bunit.TestDoubles.Stub<FlowPortRenderer>>().Select(component => component.Instance).ToArray();
        rendered.Render(parameters => parameters.Add(component => component.Node, new FlowDiagramNode(source)));
        var current = rendered.FindComponents<Bunit.TestDoubles.Stub<FlowPortRenderer>>().Select(component => component.Instance).ToArray();
        Assert.HasCount(2, current);
        foreach (var port in current) Assert.IsFalse(previous.Contains(port));
    }

    [TestMethod]
    public void RouterNodeMaterializesItsTypeAndRouteCount()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.ComponentFactories.AddStub<FlowPortRenderer>();
        var source = new FlowDesignerNode("route", "router", "Choose agent", new FlowNodePosition(10, 20), "3 routes", ["selected", "failed"]);
        var node = new FlowDiagramNode(source);

        var rendered = context.Render<FlowNodeWidget>(parameters => parameters.Add(component => component.Node, node));

        Assert.IsNotNull(rendered.Find(".flow-node.router"));
        StringAssert.Contains(rendered.Find(".flow-node-icon use").GetAttribute("href")!, "#tabler-route");
        StringAssert.Contains(rendered.Markup, "Choose agent");
        StringAssert.Contains(rendered.Markup, "3 routes");
        CollectionAssert.AreEqual(new[] { "selected", "failed" }, rendered.FindAll(".flow-port-label").Select(element => element.TextContent).ToArray());
    }

    [TestMethod]
    public void TerminalNodeDoesNotRenderAnOutputConnectionHandle()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.ComponentFactories.AddStub<FlowPortRenderer>();
        var node = new FlowDiagramNode(new("output", "output", "Output", new FlowNodePosition(10, 20), null, []));

        var rendered = context.Render<FlowNodeWidget>(parameters => parameters.Add(component => component.Node, node));

        Assert.HasCount(1, rendered.FindAll(".flow-port-handle"));
        Assert.HasCount(0, rendered.FindAll(".flow-port-handle.output"));
    }

    [TestMethod]
    public void NamedFlowOutputsExposeOutcomeWithTextAndAccessibleLabel()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.ComponentFactories.AddStub<FlowPortRenderer>();
        var source = new FlowDesignerNode("child", "flow", "Child", new(0, 0), "nested", ["approved", "rejected"])
        {
            OutputOutcomes = new Dictionary<string, FlowOutputOutcome>
            {
                ["approved"] = FlowOutputOutcome.Success,
                ["rejected"] = FlowOutputOutcome.Error
            }
        };
        var rendered = context.Render<FlowNodeWidget>(parameters => parameters.Add(component => component.Node, new FlowDiagramNode(source)));

        CollectionAssert.AreEqual(new[] { "✓ approved", "! rejected" }, rendered.FindAll(".flow-port-label").Select(element => element.TextContent).ToArray());
        StringAssert.Contains(rendered.Find(".outcome-error").GetAttribute("aria-label")!, "rejected");
    }

    [TestMethod]
    public void PortInformationKeepsLockedConnectionHandlesAndOpensTheRequestedPort()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.ComponentFactories.AddStub<FlowPortRenderer>();
        string? requested = null;
        var interactions = new FlowNodeInteractionContext(_ => Task.CompletedTask,
            (step, port) => { requested = step + ":" + port; return Task.CompletedTask; }, (_, port) => "fixed " + port);
        var node = new FlowDiagramNode(new("analyze", "agent", "Analyze", new(0, 0), null, ["success"])) { Locked = true };
        var rendered = context.Render<CascadingValue<FlowNodeInteractionContext>>(parameters => parameters
            .Add(component => component.Value, interactions)
            .AddChildContent<FlowNodeWidget>(child => child.Add(component => component.Node, node)));
        Assert.HasCount(2, rendered.FindAll(".flow-port-handle"));
        Assert.AreEqual("fixed input", rendered.Find(".flow-port-handle.input").GetAttribute("title"));
        rendered.Find(".flow-port-inspect.input").Click();
        Assert.AreEqual("analyze:input", requested);
    }

    [TestMethod]
    public void SettingsButtonRequestsConfigurationForItsStep()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.ComponentFactories.AddStub<FlowPortRenderer>();
        string? requestedStep = null;
        var interactions = new FlowNodeInteractionContext(stepName =>
        {
            requestedStep = stepName;
            return Task.CompletedTask;
        });
        var node = new FlowDiagramNode(new("analyze", "agent", "Analyze", new(0, 0), null, ["success"]));

        var rendered = context.Render<CascadingValue<FlowNodeInteractionContext>>(parameters => parameters
            .Add(component => component.Value, interactions)
            .AddChildContent<FlowNodeWidget>(child => child.Add(component => component.Node, node)));

        rendered.Find(".flow-node-settings").Click();

        Assert.AreEqual("analyze", requestedStep);
    }
}
