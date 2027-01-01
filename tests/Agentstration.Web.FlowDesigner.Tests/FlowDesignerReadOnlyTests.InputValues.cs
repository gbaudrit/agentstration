using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;
using Agentstration.Web.FlowDesigner.State;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using FlowDesignerComponent = Agentstration.Web.FlowDesigner.Components.FlowDesigner;

namespace Agentstration.Web.FlowDesigner.Tests;

public sealed partial class FlowDesignerReadOnlyTests
{
    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public async Task RunDialogSubmitsMultilineXmlAsAStringWithoutAnObjectEnvelope(string culture)
    {
        using var locale = new CultureScope(culture);
        using var context = CreateContext();
        var graph = new FlowGraphDefinition { EntryStep = "input", InputSchema = FlowInputValues.StringSchema, Steps = [new InputFlowStepDefinition { Name = "input", Schema = FlowInputValues.StringSchema }] };
        CreateFlowRunRequest? captured = null;
        var workspace = new WorkspaceId(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var backend = new BackendStub(false, graph)
        {
            RunOverride = (target, request) =>
            {
                captured = request;
                return Task.FromResult(new FlowRun
                {
                    Id = "text-run",
                    WorkspaceId = workspace,
                    FlowId = new(target.ResourceId, target.Namespace),
                    FlowVersion = "draft",
                    DefinitionScopeRef = TestScope,
                    Scope = new(Guid.NewGuid(), workspace, Guid.NewGuid()),
                    Input = request.Input.Clone(),
                    CreatedAt = DateTimeOffset.UnixEpoch,
                    DefinitionSnapshot = new(TestScope, new(target.ResourceId), "draft", null,
                        new WorkflowFlowDefinition("input", [], []), new Dictionary<string, string>(), DateTimeOffset.UnixEpoch)
                });
            }
        };
        ConfigureSavingContext(context, backend);
        var page = context.Render<FlowDesignerComponent>(p => p.Add(value => value.ResourceId, "sample").Add(value => value.IsReadOnly, true).Add(value => value.ExecutionAllowed, true));
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<Agentstration.Web.FlowDesigner.Components.FlowDesignerStrings>>();
        page.FindAll(".designer-actions button").Single(button => button.TextContent.Trim() == strings["RunDraft"].Value).Click();
        Assert.HasCount(1, page.FindAll("dialog.flow-draft-run-dialog"));
        Assert.HasCount(4, page.FindAll(".tool-capture-fields input[type=checkbox]"));
        await page.InvokeAsync(() => page.FindAll(".tool-capture-fields input[type=checkbox]")[0].Change(true));
        await page.InvokeAsync(() => page.FindAll(".tool-capture-fields input[type=checkbox]")[1].Change(true));
        await page.InvokeAsync(() => page.FindAll(".tool-capture-fields input[type=checkbox]")[2].Change(true));
        await page.InvokeAsync(() => page.FindAll(".tool-capture-fields input[type=checkbox]")[3].Change(true));
        const string xml = "<rss version=\"2.0\">\n<channel>Été &amp; actualités</channel>\n</rss>";
        page.Find("[data-testid=flow-run-text-input]").Change(xml);
        Assert.IsFalse(page.Find("[data-testid=flow-designer-run-submit]").HasAttribute("disabled"));
        await page.Find("[data-testid=flow-designer-run-submit]").ClickAsync();
        Assert.IsNotNull(captured);
        Assert.AreEqual(JsonValueKind.String, captured.Input.ValueKind);
        Assert.AreEqual(xml, captured.Input.GetString());
        Assert.IsTrue(captured.PersistToolArguments);
        Assert.IsTrue(captured.PersistToolResponses);
        Assert.IsTrue(captured.PersistModelPrompt);
        Assert.IsTrue(captured.PersistModelInputBeforeReplacement);
        Assert.AreEqual(0, backend.SaveCount);
    }

    [TestMethod]
    public void RemovingObjectContractKeepsTheExplicitObjectType()
    {
        var input = new InputFlowStepDefinition { Name = "input" };
        var graph = new FlowGraphDefinition { EntryStep = "input", InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { title = new { type = "string" } } }), Steps = [input] };
        var updated = new UpdateFlowInputContractCommand(input).Apply(graph);
        Assert.IsTrue(FlowInputValues.IsTypeOnly(updated.ResolveInputSchema()));
        Assert.IsTrue(FlowInputValues.IsObject(updated.ResolveInputSchema()));
        Assert.IsNull(updated.Steps.OfType<InputFlowStepDefinition>().Single().SchemaBinding);
    }
}
