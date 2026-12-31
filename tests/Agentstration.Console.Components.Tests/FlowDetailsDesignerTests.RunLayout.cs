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
    [DataRow("en-US", "deferred_flow_execution_unsupported", "requires deferred execution", "one active path")]
    [DataRow("fr-FR", "deferred_flow_execution_unsupported", "exige une exécution différée", "un seul chemin actif")]
    [DataRow("en-US", "deferred_flow_step_unsupported", "cannot suspend", "fixed tool target")]
    [DataRow("fr-FR", "deferred_flow_step_unsupported", "ne peut pas suspendre", "cible fixe")]
    [DataRow("en-US", "flow_checkpoint_invalid", "saved state", "completed steps")]
    [DataRow("fr-FR", "flow_checkpoint_invalid", "état enregistré", "étapes terminées")]
    [DataRow("en-US", "deferred_tool_outcome_uncertain", "without confirmation", "Before resending manually")]
    [DataRow("fr-FR", "deferred_tool_outcome_uncertain", "sans confirmation", "Avant tout renvoi manuel")]
    [DataRow("en-US", "deferred_tool_outcome_uncertain", "without confirmation", "Before resending manually", FlowRunStatus.Cancelled)]
    [DataRow("fr-FR", "deferred_tool_outcome_uncertain", "sans confirmation", "Avant tout renvoi manuel", FlowRunStatus.Cancelled)]
    public void DeferredFlowRunExplainsTheFailureAndOnlyShowsRecordedReferences(
        string language, string code, string cause, string action, FlowRunStatus status = FlowRunStatus.Failed)
    {
        using var locale = new TestCultureScope(language);
        using var context = RunLayoutContext();
        const string node = "dispatch-notice";
        var unknown = code == "deferred_tool_outcome_uncertain";
        var run = LayoutRun("graph-execution");
        var error = new FlowRunError(code, "protected-message", "private-arguments")
        {
            Origin = new(run.Id, node),
            InvocationId = unknown ? Guid.NewGuid() : null,
            AttemptId = unknown ? Guid.NewGuid() : null
        };
        run = run with
        {
            Status = status,
            Error = error,
            Steps = unknown ? [new()
            {
                StepName = node, StepType = "tool", Error = error,
                Status = status == FlowRunStatus.Cancelled ? FlowStepRunStatus.Cancelled : FlowStepRunStatus.Failed
            }] : []
        };
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        var cut = context.Render<FlowRunDetails>(p => p.Add(value => value.RunId, run.Id));

        var summary = cut.Find(".run-error");
        Assert.Contains(node, summary.TextContent);
        Assert.Contains(cause, summary.QuerySelector(".contract-failure-summary")!.TextContent);
        Assert.Contains(action, summary.QuerySelector(".contract-failure-advice")!.TextContent);
        Assert.DoesNotContain(code, summary.TextContent);
        var button = cut.Find(".run-error .contract-failure-toggle");
        Assert.AreEqual("false", button.GetAttribute("aria-expanded"));
        button.Click();
        Assert.AreEqual("true", cut.Find(".run-error .contract-failure-toggle").GetAttribute("aria-expanded"));
        var references = cut.FindAll(".run-error dd code").Select(element => element.TextContent).ToArray();
        CollectionAssert.AreEqual(unknown
            ? new[] { code, run.Id, error.InvocationId!.Value.ToString("D"), error.AttemptId!.Value.ToString("D") }
            : new[] { code, run.Id }, references);
        Assert.DoesNotContain("private-arguments", cut.Markup);
        Assert.DoesNotContain("protected-message", cut.Markup);
    }

    [TestMethod]
    [DataRow("en-US", "route", "Dynamic tool routing", "selects a tool at run time", "explicit tool steps")]
    [DataRow("fr-FR", "route", "routage dynamique", "choisit l’outil en cours d’exécution", "désignent chacune un outil")]
    [DataRow("en-US", "agent", "Agent constraints", "tool call count constraints", "only immediate tools")]
    [DataRow("fr-FR", "agent", "contraintes de l’agent", "contraintes de comptage des appels d’outils", "outils à exécution immédiate")]
    [DataRow("en-US", "flow", "nested Flow call", "cannot resume through a nested Flow call", "run the child Flow separately")]
    [DataRow("fr-FR", "flow", "appel de Flow imbriqué", "via un appel de Flow imbriqué", "exécutez le Flow enfant séparément")]
    public void DeferredFlowRunExplainsTheUnsupportedNodeBeforeAnyStepExecutes(
        string language, string kind, string title, string cause, string action)
    {
        using var locale = new TestCultureScope(language);
        using var context = RunLayoutContext();
        var run = LayoutRun("admission");
        FlowStepDefinition step = kind switch
        {
            "agent" => new AgentFlowStepDefinition
            {
                Name = "verify-output",
                Agent = new("reviewer"),
                Constraints =
                [
                    new FlowToolCallsConstraint
                    {
                        Id = "required-call", Tool = "lookup", Operator = FlowToolCallOperator.Exactly,
                        CountMode = FlowToolCallCountMode.Successful, Count = 1, Correction = "private-correction"
                    }
                ]
            },
            "flow" => new FlowCallStepDefinition
            {
                Name = "invoke-child",
                Flow = new("child", FlowCallVersionStrategy.Exact, "1.0.0")
            },
            _ => new ToolRouteFlowStepDefinition { Name = "choose-target", Capability = "dispatch", ToolSet = new("targets", "1.0.0") }
        };
        run = run with
        {
            Status = FlowRunStatus.Failed,
            Error = new("deferred_flow_execution_unsupported", "private-diagnostic") { Origin = new(run.Id, step.Name) },
            DefinitionSnapshot = run.DefinitionSnapshot with { Graph = new() { EntryStep = step.Name, Steps = [step] } }
        };
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        var cut = context.Render<FlowRunDetails>(p => p.Add(value => value.RunId, run.Id));

        Assert.Contains(title, cut.Find(".run-error .contract-failure-title").TextContent);
        Assert.Contains(step.Name, cut.Find(".run-error").TextContent);
        Assert.Contains(cause, cut.Find(".run-error .contract-failure-summary").TextContent);
        Assert.Contains(action, cut.Find(".run-error .contract-failure-advice").TextContent);
        cut.Find(".run-error .contract-failure-toggle").Click();
        Assert.DoesNotContain("private-correction", cut.Find(".run-error").TextContent);
        Assert.DoesNotContain("private-diagnostic", cut.Markup);
    }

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
