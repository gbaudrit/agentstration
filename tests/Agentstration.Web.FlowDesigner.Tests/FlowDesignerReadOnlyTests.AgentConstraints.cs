using Agentstration.Flows;
using Agentstration.Web.FlowDesigner.Backend;
using Agentstration.Web.FlowDesigner.Components;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.FlowDesigner.Tests;

public sealed partial class FlowDesignerReadOnlyTests
{
    [TestMethod]
    [DataRow("en-US", "Enter a whole number within the allowed range.")]
    [DataRow("fr-FR", "Saisissez un nombre entier dans la plage autorisée.")]
    public async Task ConstraintsUseEligibleToolsAndPreserveSettingsOnPublishedReadback(string locale, string invalid)
    {
        using var culture = new CultureScope(locale);
        using var context = CreateContext();
        var tool = new FlowAgentConstraintTool("checked-source", "Verify source", Guid.NewGuid(), 2);
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub { ConstraintTools = [tool] });
        var step = new AgentFlowStepDefinition { Name = "verify", Agent = new("source-reviewer", Version: 1) };
        var editor = context.Render<FlowAgentConstraintEditor>(parameters => parameters
            .Add(component => component.Step, step)
            .Add(component => component.Changed, changed => step = (AgentFlowStepDefinition)changed));
        await editor.Find("[data-testid=flow-agent-constraint-add]").ClickAsync(new());
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        var selected = (FlowToolCallsConstraint)step.Constraints!.Single();
        Assert.AreEqual(tool.Id, selected.Tool);
        Assert.AreEqual(tool.Uid, selected.ToolUid);

        editor.Find("[data-testid=flow-agent-constraint-count]").Change("-1");
        StringAssert.Contains(editor.Markup, invalid);
        editor.Find("[data-testid=flow-agent-constraint-count]").Change("3");
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        editor.Find("[data-testid=flow-agent-constraint-retries]").Change("2");
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        editor.Find("[data-testid=flow-agent-constraint-correction]").Change("Verify the evidence before answering.");
        var saved = (FlowToolCallsConstraint)step.Constraints!.Single();
        Assert.AreEqual(3, saved.Count);
        Assert.AreEqual(2, saved.Retries);
        Assert.AreEqual("Verify the evidence before answering.", saved.Correction);

        editor.Render(parameters => parameters.Add(component => component.Step, step).Add(component => component.ReadOnly, true));
        Assert.IsEmpty(editor.FindAll("[data-testid=flow-agent-constraint-add]"));
        Assert.IsTrue(editor.Find("[data-testid=flow-agent-constraint-retries]").HasAttribute("disabled"));
        Assert.AreEqual("Verify the evidence before answering.", editor.Find("[data-testid=flow-agent-constraint-correction]").GetAttribute("value"));
    }
}
