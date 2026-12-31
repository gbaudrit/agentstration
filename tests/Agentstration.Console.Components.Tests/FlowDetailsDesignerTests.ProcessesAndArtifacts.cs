using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Web.Components.Flows;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class FlowDetailsDesignerTests
{
    private static FlowRunCausalityNode EvidenceNode(FlowRun run, string id, FlowRunStatus state,
        string? parent = null, string? step = null) => new(
            id, run.FlowId, run.FlowVersion, false, FlowDefinitionState.Published, state, parent, step,
            parent is null ? 0 : 1, run.CreatedAt, run.StartedAt,
            state == FlowRunStatus.Succeeded ? run.CreatedAt.AddSeconds(1) : null, null, [], []);

    [TestMethod]
    [DataRow("en-US", "Unit 1", "Unit 2", "1/2 completed · 1 running")]
    [DataRow("fr-FR", "Unité 1", "Unité 2", "1/2 terminée(s) · 1 en cours")]
    public void ProcessUnitsFollowOrdinalsWithScopedRunLinksAndLiveCounts(
        string language, string first, string second, string progress)
    {
        using var culture = new TestCultureScope(language);
        using var context = RunLayoutContext();
        var run = LayoutRun("unit-owner");
        var logical = ResourceScopeRef.Tenant(run.Scope.TenantId);
        var admission = new FlowProcessAdmission(1, "batches", true,
            [new("a", 1, "child-a", "Part B"), new("z", 0, "child-z", "Part A")])
        { TotalUnits = 2 };
        var cut = context.Render<FlowProcessSummary>(p => p
            .Add(c => c.OwnerRunId, run.Id).Add(c => c.StepName, "collect")
            .Add(c => c.Scope, run.ExecutionScopeRef).Add(c => c.LogicalScope, logical)
            .Add(c => c.Admission, admission)
            .Add(c => c.Nodes, new[]
            {
                EvidenceNode(run, "child-a", FlowRunStatus.Running, run.Id, "collect") with { ActiveStepName = "filter" },
                EvidenceNode(run, "child-z", FlowRunStatus.Succeeded, run.Id, "collect")
            }));
        Assert.Contains(progress, cut.Find("summary").TextContent);
        Assert.AreEqual("2", cut.Find("progress").GetAttribute("max"));
        Assert.AreEqual("1", cut.Find("progress").GetAttribute("value"));
        var rows = cut.FindAll(".process-summary-body ul > li");
        Assert.HasCount(2, rows);
        var suffix = $"?scopeRef={Uri.EscapeDataString(run.ExecutionScopeRef.Value)}&context={Uri.EscapeDataString(logical.Value)}";
        Assert.AreEqual($"/flow-runs/{run.Id}{suffix}&step=collect", cut.Find("summary a").GetAttribute("href"));
        foreach (var (index, id, label, description) in new[] { (0, "child-z", first, "Part A"), (1, "child-a", second, "Part B") })
        {
            var row = rows[index];
            var link = row.QuerySelector("a.resource-name-link")!;
            Assert.AreEqual(label, link.TextContent.Trim());
            Assert.AreEqual($"/flow-runs/{id}{suffix}", link.GetAttribute("href"));
            Assert.AreEqual(id, row.QuerySelector(".collection-qualified-name code")!.TextContent);
            Assert.Contains(description, row.TextContent);
            Assert.IsNotNull(row.QuerySelector(".collection-icon-badges .status-badge"));
        }
        Assert.Contains("filter", rows[1].TextContent);
        Assert.DoesNotContain("filter", rows[0].TextContent);
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public void CausalProcessGroupsStayInsideTheirOwningRunAndLinkTheExactStep(string language)
    {
        using var culture = new TestCultureScope(language);
        using var context = RunLayoutContext();
        var run = LayoutRun("causal-owner");
        var owner = EvidenceNode(run, run.Id, run.Status) with
        {
            Processes = new Dictionary<string, FlowProcessAdmission>
            {
                ["collect"] = new(1, "batches", true, [new("k1", 0, "first-child", "Alpha")]) { TotalUnits = 1 },
                ["publish"] = new(1, "batches", true, [new("k2", 0, "next-child", "Beta")]) { TotalUnits = 1 }
            }
        };
        var causality = new FlowRunCausalityPageResponse(
            new(run.Id, null, FlowRunTrigger.Manual, null, null, null, null),
            [owner, EvidenceNode(run, "first-child", run.Status, run.Id, "collect"),
             EvidenceNode(run, "next-child", run.Status, run.Id, "publish")], 3, null);
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run, causality: causality));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/flow-runs/" + run.Id);
        var cut = context.Render<FlowRunDetails>(p => p.Add(c => c.RunId, run.Id));
        SelectFlowSection(context, "causality");
        cut.WaitForAssertion(() => Assert.HasCount(3, cut.FindAll(".causality-tree > li")));
        var groups = cut.FindAll(".causality-tree > li:first-child .process-summary");
        Assert.HasCount(2, groups);
        Assert.IsEmpty(cut.FindAll(".causality-tree > li.causality-child .process-summary"));
        var query = "?scopeRef=" + Uri.EscapeDataString(run.ExecutionScopeRef.Value);
        foreach (var (step, child) in new[] { ("collect", "first-child"), ("publish", "next-child") })
        {
            var group = groups.Single(row => row.QuerySelector("summary a")!.TextContent == step);
            Assert.AreEqual($"/flow-runs/{run.Id}{query}&step={step}", group.QuerySelector("summary a")!.GetAttribute("href"));
            Assert.AreEqual($"/flow-runs/{child}{query}", group.QuerySelector("li a.resource-name-link")!.GetAttribute("href"));
            Assert.AreEqual("1", group.QuerySelector("progress")!.GetAttribute("value"));
        }
    }

    [TestMethod]
    [DataRow("en-US", "256 KiB")]
    [DataRow("fr-FR", "256 Kio")]
    public void SelectedStepShowsOnlyItsOrderedReadOnlyArtifactContracts(string language, string bound)
    {
        using var culture = new TestCultureScope(language);
        using var context = RunLayoutContext();
        static InvocationDataContracts Contract(string origin) => new(ExpectedOutput:
            new(JsonSerializer.SerializeToElement(new { type = "object" }), "application/json", origin,
                DataContractMode.Fixed, new string('a', 64)));
        var run = LayoutRun("artifact-contracts") with
        {
            Steps = [
                new FlowStepRun { StepName = "other", StepType = "toolRoute", Status = FlowStepRunStatus.Succeeded,
                    ArtifactContracts = [Contract("private-other-step")] },
                new FlowStepRun { StepName = "inspect", StepType = "toolRoute", Status = FlowStepRunStatus.Succeeded,
                    ArtifactContracts = [Contract("first-file"), Contract("second-file")], MoreArtifactContracts = true }
            ]
        };
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo($"/flow-runs/{run.Id}?step=inspect");
        var cut = context.Render<FlowRunDetails>(p => p.Add(c => c.RunId, run.Id));
        var details = cut.WaitForElement(".step-inspector details");
        var blocks = details.QuerySelectorAll("pre");
        Assert.HasCount(3, blocks);
        Assert.Contains(bound, details.TextContent);
        Assert.DoesNotContain("private-other-step", details.TextContent);
        Assert.IsEmpty(details.QuerySelectorAll("input,textarea,select,button,[contenteditable=true]"));
        foreach (var (index, origin) in new[] { (1, "first-file"), (2, "second-file") })
        {
            using var json = JsonDocument.Parse(blocks[index].TextContent);
            var output = json.RootElement.GetProperty("ExpectedOutput");
            Assert.AreEqual(origin, output.GetProperty("Origin").GetString());
            Assert.AreEqual("object", output.GetProperty("Schema").GetProperty("type").GetString());
            Assert.AreEqual("application/json", output.GetProperty("MediaType").GetString());
        }
    }
}
