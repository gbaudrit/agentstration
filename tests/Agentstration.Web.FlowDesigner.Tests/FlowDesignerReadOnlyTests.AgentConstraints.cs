using Agentstration.Flows;
using Agentstration.Web.FlowDesigner.Backend;
using Agentstration.Web.FlowDesigner.Components;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.FlowDesigner.Tests;

public sealed partial class FlowDesignerReadOnlyTests
{
    [TestMethod]
    [DataRow("en-US", "Output contract", "Enter a whole number from 0 to 10.")]
    [DataRow("fr-FR", "Contrat de sortie", "Saisissez un nombre entier de 0 à 10.")]
    public async Task OutputCorrectionCanBeConfiguredWithoutToolExposures(string locale, string heading, string invalid)
    {
        using var culture = new CultureScope(locale);
        using var context = CreateContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub());
        var step = new AgentFlowStepDefinition { Name = "read", Agent = new("reader", Version: 1) };
        var editor = context.Render<FlowAgentConstraintEditor>(parameters => parameters
            .Add(component => component.Step, step)
            .Add(component => component.Changed, changed => step = (AgentFlowStepDefinition)changed));
        await editor.Find("[data-testid=flow-agent-output-constraint-add]").ClickAsync(new());
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        Assert.AreEqual(heading, editor.Find("[data-testid=flow-agent-output-constraint] legend").TextContent);
        Assert.IsEmpty(editor.FindAll("[data-testid=flow-agent-output-constraint] textarea"));
        Assert.AreEqual("4", editor.Find("[data-testid=flow-agent-output-retries]").GetAttribute("value"));
        editor.Find("[data-testid=flow-agent-output-retries]").Change("11");
        Assert.AreEqual(4, step.Constraints!.Single().Retries);
        StringAssert.Contains(editor.Find("[role=alert]").TextContent, invalid);
        editor.Find("[data-testid=flow-agent-output-retries]").Change("2");
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        Assert.IsEmpty(editor.FindAll("[role=alert]"));
        var output = Assert.IsInstanceOfType<FlowOutputContractConstraint>(step.Constraints!.Single());
        Assert.AreEqual(2, output.Retries);
        editor.Render(parameters => parameters.Add(component => component.Step, step).Add(component => component.ReadOnly, true));
        Assert.IsTrue(editor.Find("[data-testid=flow-agent-output-retries]").HasAttribute("disabled"));
    }

    [TestMethod]
    [DataRow("en-US", "Select a Tool again.")]
    [DataRow("fr-FR", "Sélectionnez à nouveau un outil.")]
    public void StaleOrAmbiguousToolRequiresAnExplicitSelection(string locale, string diagnostic)
    {
        using var culture = new CultureScope(locale);
        using var context = CreateContext();
        var tool = new FlowAgentConstraintTool("checked-source", "Verify source", Guid.NewGuid(), 2);
        var other = tool with { Id = "alternative", Uid = Guid.NewGuid() };
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IFlowDesignerResourceProvider>(new ResourceProviderStub { ConstraintTools = [tool, other] });
        var rule = new FlowToolCallsConstraint
        {
            Id = "verify",
            Tool = tool.Id,
            ToolUid = tool.Uid,
            ToolGeneration = 1,
            Operator = FlowToolCallOperator.Exactly,
            CountMode = FlowToolCallCountMode.Successful,
            Count = 2
        };
        var step = new AgentFlowStepDefinition { Name = "verify", Agent = new("source-reviewer", Version: 1), Constraints = [rule] };
        var editor = context.Render<FlowAgentConstraintEditor>(parameters => parameters
            .Add(component => component.Step, step)
            .Add(component => component.Changed, changed => step = (AgentFlowStepDefinition)changed));
        StringAssert.Contains(editor.Find("[role=alert]").TextContent, diagnostic);
        Assert.AreEqual(rule, step.Constraints!.Single());
        StringAssert.Contains(editor.Find("option[value=checked-source]").TextContent, tool.Id);
        StringAssert.Contains(editor.Find("option[value=alternative]").TextContent, other.Id);
        editor.Find("[data-testid=flow-agent-tool-constraint] select").Change(tool.Id);
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        Assert.AreEqual(rule with { ToolGeneration = tool.Generation }, step.Constraints!.Single());
        Assert.IsEmpty(editor.FindAll("[role=alert]"));

        var ambiguous = rule with { Tool = tool.Label, ToolUid = null, ToolGeneration = null };
        step = step with { Constraints = [ambiguous] };
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        StringAssert.Contains(editor.Find("[role=alert]").TextContent, diagnostic);
        editor.Find("[data-testid=flow-agent-tool-constraint] select").Change(other.Id);
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        Assert.AreEqual(rule with { Tool = other.Id, ToolUid = other.Uid, ToolGeneration = other.Generation }, step.Constraints!.Single());
        Assert.IsEmpty(editor.FindAll("[role=alert]"));
    }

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
        Assert.AreEqual(tool.Generation, selected.ToolGeneration);
        Assert.AreEqual(FlowToolCallOperator.Exactly, selected.Operator);
        editor.FindAll("[data-testid=flow-agent-tool-constraint] select")[2].Change("Dispatched");
        editor.Render(parameters => parameters.Add(component => component.Step, step));

        editor.Find("[data-testid=flow-agent-constraint-count]").Change("-1");
        StringAssert.Contains(editor.Markup, invalid);
        editor.Find("[data-testid=flow-agent-constraint-retries]").Change("11");
        Assert.HasCount(2, editor.FindAll("[role=alert]"));
        editor.Find("[data-testid=flow-agent-constraint-correction]").Change("Check the result.");
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        Assert.AreEqual("-1", editor.Find("[data-testid=flow-agent-constraint-count]").GetAttribute("value"));
        Assert.AreEqual("11", editor.Find("[data-testid=flow-agent-constraint-retries]").GetAttribute("value"));
        editor.Find("[data-testid=flow-agent-constraint-count]").Change("3");
        Assert.HasCount(1, editor.FindAll("[role=alert]"));
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        editor.Find("[data-testid=flow-agent-constraint-retries]").Change("2");
        editor.Render(parameters => parameters.Add(component => component.Step, step));
        editor.Find("[data-testid=flow-agent-constraint-correction]").Change("Verify the evidence before answering.");
        var saved = (FlowToolCallsConstraint)step.Constraints!.Single();
        Assert.AreEqual(FlowToolCallCountMode.Dispatched, saved.CountMode);
        Assert.AreEqual(3, saved.Count);
        Assert.AreEqual(2, saved.Retries);
        Assert.AreEqual("Verify the evidence before answering.", saved.Correction);

        editor.Render(parameters => parameters.Add(component => component.Step, step).Add(component => component.ReadOnly, true));
        Assert.IsEmpty(editor.FindAll("[data-testid=flow-agent-constraint-add]"));
        Assert.IsTrue(editor.Find("[data-testid=flow-agent-constraint-retries]").HasAttribute("disabled"));
        Assert.AreEqual("Verify the evidence before answering.", editor.Find("[data-testid=flow-agent-constraint-correction]").GetAttribute("value"));
    }
}
