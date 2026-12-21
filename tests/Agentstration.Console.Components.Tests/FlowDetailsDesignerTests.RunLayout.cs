using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Flows;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Agentstration.Web.FlowDesigner.Components;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class FlowDetailsDesignerTests
{
    [TestMethod]
    public void FlowRunToolsGroupRecordedAttemptsAndTokenStepsKeepSeparateGraphLinks()
    {
        using var context = RunLayoutContext();
        const string step = "call-agent";
        var run = LayoutRun("tool-execution") with
        {
            Steps = [new FlowStepRun { StepName = step, StepType = "agent", Status = FlowStepRunStatus.Succeeded, StartedAt = FlowClientStub.Now }]
        };
        FlowRunEvent Attempt(long sequence, FlowRunEventType type, string outcome) => new(
            run.ExecutionScopeRef, run.Id, sequence, type, step, JsonSerializer.SerializeToElement(new
            {
                ToolCallId = "logical-call",
                InvocationId = $"attempt-{sequence}",
                ToolName = "fixture.lookup",
                AgentName = "agent-a",
                Outcome = outcome
            }), FlowClientStub.Now.AddSeconds(sequence));
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run)
        {
            RunEventLoader = _ => Task.FromResult<IReadOnlyList<FlowRunEvent>>([
                Attempt(1, FlowRunEventType.ToolCallFailed, "failed"),
                Attempt(2, FlowRunEventType.ToolCallCompleted, "succeeded")
            ])
        });
        var rendered = context.Render<FlowRunDetails>(p => p.Add(value => value.RunId, run.Id));

        SelectFlowSection(context, "tools");
        var tools = rendered.FindComponent<ExecutionToolCalls>();
        Assert.AreEqual(ToolExecutionOwnerKind.FlowRun, tools.Instance.Owner);
        Assert.AreEqual(run.ExecutionScopeRef, tools.Instance.Scope);
        Assert.AreEqual(run.Id, tools.Instance.RunId);
        Assert.Contains(step, tools.Find("tbody tr").TextContent);
        var call = tools.Find("tbody button");
        Assert.Contains("fixture.lookup", call.TextContent);
        Assert.Contains("2 attempts", call.TextContent);
        call.Click();
        Assert.HasCount(2, tools.FindAll(".tool-attempt-title"));

        SelectFlowSection(context, "tokens");
        var heading = rendered.Find(".token-group .token-step-heading");
        var graphLink = heading.QuerySelector("a.resource-name-link")!;
        Assert.Contains($"step={step}", graphLink.GetAttribute("href")!);
        Assert.EndsWith("#overview", graphLink.GetAttribute("href")!);
        var toggle = heading.QuerySelector("button")!;
        Assert.AreEqual("true", toggle.GetAttribute("aria-expanded"));
        Assert.HasCount(1, rendered.FindAll(".token-child"));
        toggle.Click();
        Assert.IsEmpty(rendered.FindAll(".token-child"));
        Assert.AreEqual("false", rendered.Find(".token-step-heading button").GetAttribute("aria-expanded"));
        Assert.AreEqual(graphLink.GetAttribute("href"), rendered.Find(".token-step-heading a").GetAttribute("href"));
    }

    [TestMethod]
    public void RunSectionsRetainTheTopologyAndAvoidReloadingTheExecutionForFragments()
    {
        using var context = RunLayoutContext();
        var run = LayoutRun("retained-execution"); var client = new FlowClientStub(run: run);
        context.Services.AddSingleton<IFlowApiClient>(client);
        var rendered = context.Render<FlowRunDetails>(p => p.Add(value => value.RunId, run.Id));
        var topology = rendered.FindComponent<FlowTopologyViewer>().Instance;
        var identity = rendered.FindAll(".form-section").First();
        StringAssert.Contains(identity.TextContent, run.Id);
        Assert.AreEqual(run.ExecutionScopeRef.Value, rendered.Find("[data-testid=flow-run-execution-scope] .configuration-value").TextContent);
        SelectFlowSection(context, "raw-events");
        SelectFlowSection(context, "overview");
        Assert.AreSame(topology, rendered.FindComponent<FlowTopologyViewer>().Instance);
        rendered.Render();
        Assert.AreEqual(1, client.RunReadCount);
        Assert.IsNull(rendered.FindComponent<ResourceDetailsTemplate>().Instance.Enabled);
        Assert.IsNull(rendered.FindComponent<ResourceDetailsTemplate>().Instance.ScopeRef);
    }

    [TestMethod]
    public async Task ADelayedExecutionReplyCannotReplaceAnotherRun()
    {
        using var context = RunLayoutContext();
        var delayed = new TaskCompletionSource<FlowRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = LayoutRun("first-execution"); var second = LayoutRun("second-execution");
        var client = new FlowClientStub { RunLoader = id => id == first.Id ? delayed.Task : Task.FromResult(second) };
        context.Services.AddSingleton<IFlowApiClient>(client);
        var rendered = context.Render<FlowRunDetails>(p => p.Add(value => value.RunId, first.Id));
        rendered.Render(p => p.Add(value => value.RunId, second.Id));
        rendered.WaitForAssertion(() => StringAssert.Contains(rendered.FindComponent<ResourceDetailsTemplate>().Instance.Description!, second.Id));
        await rendered.InvokeAsync(() => delayed.SetResult(first));
        Assert.AreEqual(second.Id, rendered.FindComponent<ResourceDetailsTemplate>().Instance.Description);
        Assert.DoesNotContain(first.Id, rendered.Markup);
    }

    [TestMethod]
    public void AnUnexpectedExecutionIdentityNeverRendersTheOtherRunsDetails()
    {
        using var context = RunLayoutContext();
        var other = LayoutRun("other-execution");
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub { RunLoader = _ => Task.FromResult(other) });
        var rendered = context.Render<FlowRunDetails>(p => p.Add(value => value.RunId, "requested-execution"));
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindComponents<EmptyState>()));
        Assert.AreEqual(ResourceLoadStatus.NotFound, rendered.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.Status);
        Assert.IsFalse(rendered.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.HasContent);
        Assert.IsEmpty(rendered.FindAll(".resource-form, .flow-run-overview, .input-request-panel"));
        Assert.DoesNotContain(other.Id, rendered.Markup);
    }

    [TestMethod]
    public void AResponseDraftSurvivesSectionNavigationAndRemainsProtectedWhenLeavingTheRun()
    {
        using var context = RunLayoutContext();
        var run = LayoutRun("waiting-execution") with { Status = FlowRunStatus.WaitingForInput };
        var input = new InputRequest { Id = "pending", RunId = run.Id, RuntimeRequestId = "runtime-input", ScopeRef = run.ExecutionScopeRef, Prompt = "Fixture input request", CreatedAt = FlowClientStub.Now };
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run) { PendingInputs = [input] });
        var rendered = context.Render<FlowRunDetails>(p => p.Add(value => value.RunId, run.Id));
        rendered.WaitForElement(".input-request-panel input").Input("Pending response");
        SelectFlowSection(context, "raw-events"); SelectFlowSection(context, "overview");
        Assert.AreEqual("Pending response", rendered.Find(".input-request-panel input").GetAttribute("value"));
        Assert.IsTrue(rendered.FindComponent<UnsavedNavigationGuard>().Instance.IsDirty);
    }

    [TestMethod]
    public async Task AReplayCompletedDuringAnotherRunsInitialLoadCannotTerminateTheCircuit()
    {
        using var context = RunLayoutContext();
        var pendingReplay = new TaskCompletionSource<IReadOnlyList<FlowRunEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingSecond = new TaskCompletionSource<FlowRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = LayoutRun("first-replay"); var second = LayoutRun("second-loading");
        var client = new FlowClientStub
        {
            RunLoader = id => id == first.Id ? Task.FromResult(first) : pendingSecond.Task,
            RunEventLoader = id => id == first.Id ? pendingReplay.Task : Task.FromResult<IReadOnlyList<FlowRunEvent>>([])
        };
        context.Services.AddSingleton<IFlowApiClient>(client);
        var rendered = context.Render<FlowRunDetails>(p => p.Add(value => value.RunId, first.Id));
        rendered.WaitForAssertion(() => Assert.AreEqual(1, client.EventReadCount));
        Assert.IsTrue(rendered.FindComponent<ResourceDetailsTemplate>().Instance.Busy, "Refresh must stay disabled while the initial replay is pending.");
        rendered.Render(p => p.Add(value => value.RunId, second.Id));
        Assert.IsFalse(rendered.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.HasContent);
        Assert.IsEmpty(rendered.FindAll(".resource-form, .flow-run-overview, .input-request-panel"));
        var beforeReplayCompletion = rendered.RenderCount;
        await rendered.InvokeAsync(() => pendingReplay.SetResult([]));
        rendered.WaitForState(() => rendered.RenderCount > beforeReplayCompletion);
        Assert.IsFalse(rendered.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.HasContent);
        Assert.IsEmpty(rendered.FindAll(".resource-form, .flow-run-overview, .input-request-panel"));
        await rendered.InvokeAsync(() => pendingSecond.SetResult(second));
        rendered.WaitForAssertion(() => Assert.AreEqual(second.Id, rendered.FindComponent<ResourceDetailsTemplate>().Instance.Description));
        Assert.AreEqual(2, client.RunReadCount);
    }

    private static BunitContext RunLayoutContext()
    {
        var context = FlowContext(); context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(new CapturingRealtimeConfigurator());
        context.Services.AddSingleton(TimeProvider.System);
        return context;
    }
    private static FlowRun LayoutRun(string id)
    {
        var workspace = new WorkspaceId(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var flow = new FlowId("recorded-definition", new("team"));
        return new FlowRun
        {
            Id = id,
            WorkspaceId = workspace,
            FlowId = flow,
            FlowVersion = "1.0.0",
            DefinitionScopeRef = ResourceScopeRef.Instance,
            Status = FlowRunStatus.Succeeded,
            Scope = FlowRunScope.Workspace(Guid.NewGuid(), workspace, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { fixture = true }),
            CreatedAt = FlowClientStub.Now,
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Instance, flow, "1.0.0", null, new DirectFlowDefinition(new(FlowTargetKind.Agent, "agent-a")), new Dictionary<string, string>(), FlowClientStub.Now)
        };
    }
}
