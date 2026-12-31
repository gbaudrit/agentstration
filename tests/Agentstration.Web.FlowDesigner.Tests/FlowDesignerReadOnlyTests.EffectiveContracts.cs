using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Schemas;
using Agentstration.Web.Components.Schemas;
using Agentstration.Web.FlowDesigner.Backend;
using Agentstration.Web.FlowDesigner.Components;
using Agentstration.Web.FlowDesigner.State;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.FlowDesigner.Tests;

public sealed partial class FlowDesignerReadOnlyTests
{
    [TestMethod]
    [DataRow(false, false, false, "current")]
    [DataRow(false, true, false, "current")]
    [DataRow(true, false, false, "pinned")]
    [DataRow(false, false, true, "current")]
    [DataRow(true, false, true, "pinned")]
    public async Task AgentHandoffInspectorUsesTheDraftCatalogOrPublishedSnapshot(
        bool published, bool viewer, bool explicitAbsent, string field)
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Blazor.Diagrams.Core.Geometry.Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true).SetResult(new(0, 0, 1024, 768));
        var pinned = JsonSerializer.SerializeToElement(new { type = "object", properties = new { pinned = new { type = "string" } } });
        var current = JsonSerializer.SerializeToElement(new { type = "object", properties = new { current = new { type = "integer" } } });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition
                {
                    Name = "writer",
                    Agent = new("author") { OutputContract = explicitAbsent ? new() { Mode = DataContractMode.Absent } : null }
                },
                new ToolFlowStepDefinition
                {
                    Name = "send", DisplayName = "Send notification",
                    Tool = new("notification.send") { InputSchema = pinned },
                    ArgumentsMapping = JsonSerializer.SerializeToElement("${transition.output}")
                }
            ],
            Transitions = [new("start", "input", "completed", "writer"), new("next", "writer", "success", "send")]
        };
        context.Services.AddSingleton<IFlowDesignerBackend>(new BackendStub(published, graph));
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub
        {
            Agents = [new("author", "Author", TestScope)],
            Tools = [new("notification.send", "Send notification", Agentstration.Resources.ResourceNamespace.Default,
                current, null, true, true, false, TestScope)]
        });
        context.Services.AddSingleton<FlowEditorStore>();
        var designer = context.Render<Agentstration.Web.FlowDesigner.Components.FlowDesigner>(parameters => parameters
            .Add(value => value.ResourceId, "parent").Add(value => value.IsReadOnly, viewer));
        var canvas = designer.FindComponent<FlowCanvas>().Instance;
        await designer.InvokeAsync(() => canvas.StepSettingsRequested.InvokeAsync("writer"));
        designer.Find("[data-testid='step-settings-tab-output']").Click();
        StringAssert.Contains(designer.FindComponent<FlowAgentInspector>().Markup, "Inherited from the input of Send notification");
        Assert.IsTrue(designer.FindComponent<SchemaDocumentEditor>().Instance.Value.GetProperty("properties").TryGetProperty(field, out _));
        Assert.HasCount(0, designer.FindAll("[data-testid='flow-connection-contract-warning']"));
        const string inherited = "Inherited from the input of Send notification";
        StringAssert.Contains(canvas.DescribePort!("writer", "success"), inherited);
        await designer.InvokeAsync(() => canvas.InspectPortAsync!("writer", "success"));
        StringAssert.Contains(designer.Find(".port-contract-dialog").TextContent, inherited);
        var details = JsonSerializer.Deserialize<JsonElement>(designer.Find(".port-contract-dialog pre").TextContent);
        Assert.AreEqual(published ? "published-definition" : "draft-definition", details.GetProperty("source").GetString());
        Assert.AreEqual("notification.send", details.GetProperty("origin").GetString());
        Assert.AreEqual("notification.send", details.GetProperty("reference").GetProperty("ResourceId").GetString());
        Assert.IsTrue(details.GetProperty("reference").GetProperty("InputSchema").GetProperty("properties").TryGetProperty(field, out _));
        Assert.IsTrue(details.GetProperty("envelopeSchema").GetProperty("properties").TryGetProperty(field, out _));
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task DraftHandoffChecksThePinnedAgentAgainstTheCurrentTool(bool viewer, bool pinned)
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Blazor.Diagrams.Core.Geometry.Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true).SetResult(new(0, 0, 1024, 768));
        var input = JsonSerializer.SerializeToElement(new { type = "object", properties = new { title = new { type = "string" } } });
        var current = JsonSerializer.SerializeToElement(new { type = "integer" });
        var author = pinned
            ? new FlowResourceReference("author", Version: 1, ScopeRef: TestScope, ResourceUid: Guid.NewGuid(),
                RevisionUid: Guid.NewGuid(), DefinitionHash: "v1")
            { OutputContract = new() { Mode = DataContractMode.Absent } }
            : new FlowResourceReference("author");
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "writer", Agent = author },
                new ToolFlowStepDefinition { Name = "send", Tool = new("send") }
            ],
            Transitions = [new("start", "input", "completed", "writer"), new("next", "writer", "success", "send")]
        };
        context.Services.AddSingleton<IFlowDesignerBackend>(new BackendStub(false, graph));
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub
        {
            Agents = [new("author", "Author", TestScope) { OutputSchema = current }],
            Tools = [new("send", "Send", Agentstration.Resources.ResourceNamespace.Default, input, null, true, true, false, TestScope)]
        });
        context.Services.AddSingleton<FlowEditorStore>();
        var designer = context.Render<Agentstration.Web.FlowDesigner.Components.FlowDesigner>(parameters => parameters
            .Add(value => value.ResourceId, "parent").Add(value => value.IsReadOnly, viewer));
        Assert.HasCount(pinned ? 0 : 1, designer.FindAll("[data-testid='flow-connection-contract-warning']"));
        var canvas = designer.FindComponent<FlowCanvas>().Instance;
        await designer.InvokeAsync(() => canvas.StepSettingsRequested.InvokeAsync("writer"));
        designer.Find("[data-testid='step-settings-tab-output']").Click();
        var inspector = designer.FindComponent<FlowAgentInspector>();
        var expected = pinned ? "string" : "integer";
        Assert.AreEqual(expected, inspector.FindComponent<SchemaDocumentEditor>().Instance.Value.GetProperty("type").GetString());
        StringAssert.Contains(canvas.DescribePort!("writer", "success"), expected);
        if (pinned) StringAssert.Contains(inspector.Markup, "Inherited from the input of Send");
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task RoutedHandoffShowsTheUniqueAgentOutputOrDefersToRuntime(bool published, bool ambiguous)
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Blazor.Diagrams.Core.Geometry.Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true).SetResult(new(0, 0, 1024, 768));
        var input = JsonSerializer.SerializeToElement(new { type = "object", properties = new { title = new { type = "string" } } });
        var output = JsonSerializer.SerializeToElement(new { type = "integer" });
        var candidate = new FlowResourceReference("author") { OutputSchema = published ? output : null };
        var graph = new FlowGraphDefinition
        {
            EntryStep = "router",
            Steps =
            [
                new RouterFlowStepDefinition { Name = "router", Candidates = [new("write", candidate)],
                    Fallback = ambiguous ? new("editor") : candidate },
                new AgentFlowStepDefinition { Name = "writer", Agent = new("${steps.router.output.selectedAgent}") },
                new ToolFlowStepDefinition { Name = "send", Tool = new("send") { InputSchema = input } }
            ],
            Transitions = [new("select", "router", "selected", "writer"), new("next", "writer", "success", "send")]
        };
        context.Services.AddSingleton<IFlowDesignerBackend>(new BackendStub(published, graph));
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub
        {
            Agents = [new("author", "Author", TestScope) { OutputSchema = published ? null : output }, new("editor", "Editor", TestScope)],
            Tools = [new("send", "Send", Agentstration.Resources.ResourceNamespace.Default, input, null, true, true, false, TestScope)]
        });
        context.Services.AddSingleton<FlowEditorStore>();
        var designer = context.Render<Agentstration.Web.FlowDesigner.Components.FlowDesigner>(parameters => parameters
            .Add(value => value.ResourceId, "parent"));
        var canvas = designer.FindComponent<FlowCanvas>().Instance;
        await designer.InvokeAsync(() => canvas.StepSettingsRequested.InvokeAsync("writer"));
        designer.Find("[data-testid='step-settings-tab-output']").Click();
        var inspector = designer.FindComponent<FlowAgentInspector>();
        Assert.DoesNotContain("Inherited from", inspector.Markup);
        Assert.HasCount(ambiguous ? 0 : 1, designer.FindAll("[data-testid='flow-connection-contract-warning']"));
        if (ambiguous)
        {
            Assert.IsEmpty(inspector.FindComponents<SchemaDocumentEditor>());
            StringAssert.Contains(inspector.Markup, "Depends on the Agent selected by the Router");
        }
        else
        {
            Assert.IsTrue(JsonElement.DeepEquals(output, inspector.FindComponent<SchemaDocumentEditor>().Instance.Value));
            StringAssert.Contains(canvas.DescribePort!("writer", "success"), "integer");
        }
    }

    [TestMethod]
    public void AgentInspectorShowsTheEffectiveContractAndPinnedVersionWinsInReadOnlyMode()
    {
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var pinned = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"pinned":{"type":"string"}}}""");
        var current = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"current":{"type":"string"}}}""");
        var step = new AgentFlowStepDefinition { Name = "agent", Agent = new("redactor") { InputSchema = pinned, OutputSchema = pinned } };
        var rendered = context.Render<FlowAgentInspector>(parameters => parameters.Add(value => value.Step, step)
            .Add(value => value.ActiveTab, FlowStepSettingsTab.Input).Add(value => value.ReadOnly, true)
            .Add(value => value.SelectedAgent, new("redactor", "Redactor", TestScope) { InputSchema = current }));
        Assert.Contains("pinned", rendered.FindComponent<SchemaDocumentEditor>().Instance.Value.GetRawText());
        Assert.IsTrue(rendered.FindComponent<SchemaDocumentEditor>().Instance.ReadOnly);
        Assert.IsTrue(rendered.Find("[data-testid='agent-input-mapping']").HasAttribute("disabled"));
        rendered.Render(parameters => parameters.Add(value => value.ActiveTab, FlowStepSettingsTab.Output));
        Assert.Contains("pinned", rendered.FindComponent<SchemaDocumentEditor>().Instance.Value.GetRawText());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public void ConnectionChecksHonorRequiredFieldsAndTheEffectiveMapping(bool required, bool mismatch)
    {
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<Blazor.Diagrams.Core.Geometry.Rectangle>("ZBlazorDiagrams.getBoundingClientRect", _ => true).SetResult(new(0, 0, 1024, 768));
        var output = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"utc":{"type":"string"}},"required":["utc"],"additionalProperties":false}""");
        var input = JsonSerializer.SerializeToElement(new { type = "object", properties = new { field1 = new { type = "string" } }, required = required ? new[] { "field1" } : Array.Empty<string>(), additionalProperties = true });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" },
            new ToolFlowStepDefinition { Name = "clock", Tool = new("datetime.get") { OutputSchema = output } },
            new AgentFlowStepDefinition { Name = "agent", Agent = new("redactor") { InputSchema = input }, InputMapping = JsonSerializer.SerializeToElement("${transition.output}") }],
            Transitions = [new("clock-agent", "clock", "success", "agent")]
        };
        context.Services.AddSingleton<IFlowDesignerBackend>(new BackendStub(false, graph));
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub());
        context.Services.AddSingleton<FlowEditorStore>();
        var rendered = context.Render<Agentstration.Web.FlowDesigner.Components.FlowDesigner>(parameters => parameters.Add(value => value.ResourceId, "parent"));
        Assert.AreEqual(mismatch ? 1 : 0, rendered.FindAll("[data-testid='flow-connection-contract-warning']").Count);
        var diagram = GetDiagram(rendered.FindComponent<FlowCanvas>().Instance);
        Assert.AreEqual(mismatch, ((Blazor.Diagrams.Core.Models.LinkModel)diagram.Links.Single()).Color == "var(--color-danger)");
        // An explicit mapping satisfies field1 even though the original tool output has another shape.
        var store = context.Services.GetRequiredService<FlowEditorStore>();
        var mapped = (AgentFlowStepDefinition)graph.Steps[2];
        rendered.InvokeAsync(async () => await store.DispatchAsync(new UpdateStepCommand(mapped with { InputMapping = JsonSerializer.Deserialize<JsonElement>("""{"field1":"${transition.output.utc}"}""") }), default)).GetAwaiter().GetResult();
        rendered.WaitForAssertion(() => Assert.HasCount(0, rendered.FindAll("[data-testid='flow-connection-contract-warning']")));
        Assert.AreNotEqual("var(--color-danger)", ((Blazor.Diagrams.Core.Models.LinkModel)diagram.Links.Single()).Color);
    }
}
