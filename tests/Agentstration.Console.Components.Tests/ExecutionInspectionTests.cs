using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Components;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ExecutionInspectionTests
{
    [TestMethod]
    public void OpenPromptStaysWithItsActivityEventWhenAnEarlierModelCallArrives()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var audit = new CaptureClient(new("retained prompt", 15));
        context.Services.AddSingleton<IToolGovernanceAuditClient>(audit);
        var run = InspectionRun();
        RuntimeRunEvent Model(long sequence) => Entry(run, sequence, RuntimeRunEventKind.ModelCallCompleted) with
        {
            ModelCall = new(Guid.NewGuid(), "collector", null, DateTimeOffset.UnixEpoch, true, false, false, new())
            {
                HasPrompt = true
            }
        };
        var earlier = Model(1);
        var later = Model(2);
        var rendered = context.Render<FlowRunTimeline>(parameters => parameters
            .Add(value => value.Events, ExecutionInspectionProjection.RuntimeActivity(run, [later]))
            .Add(value => value.View, FlowRunTimeline.TimelineView.Activity)
            .Add(value => value.Owner, ToolExecutionOwnerKind.RuntimeRun));
        rendered.Find(".response-trigger").Click();

        rendered.Render(parameters => parameters
            .Add(value => value.Events, ExecutionInspectionProjection.RuntimeActivity(run, [later, earlier])));

        var rows = rendered.FindAll(".flow-timeline-item");
        Assert.HasCount(2, rows);
        Assert.IsNull(rows[0].QuerySelector("dialog"));
        Assert.AreEqual("retained prompt", rows[1].QuerySelector("dialog pre")!.TextContent);
        Assert.AreEqual((run.ExecutionScopeRef, run.Id, later.ModelCall!.Id), audit.PromptRequest);
        Assert.AreEqual(1, audit.Reads);
    }

    [TestMethod]
    public void CausalitySeparatesInvocationsWhenTheProviderReusesACallIdInTheSameTurn()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var run = InspectionRun();
        var turnId = Guid.NewGuid();
        var turnAttemptId = Guid.NewGuid();
        var callId = Guid.NewGuid();
        var first = $"awp:{turnAttemptId:D}:{callId:D}:{Guid.NewGuid():D}";
        var second = $"awp:{turnAttemptId:D}:{callId:D}:{Guid.NewGuid():D}";
        RuntimeRunEvent Model(long sequence, bool requested, bool received) =>
            Entry(run, sequence, RuntimeRunEventKind.ModelCallCompleted) with
            {
                ModelCall = new(Guid.NewGuid(), "collector", turnId, DateTimeOffset.UnixEpoch, true, requested, received, new())
                {
                    RequestedToolCallIds = requested ? [callId] : [],
                    ReceivedToolCallIds = received ? [callId] : []
                }
            };
        RuntimeRunEvent Tool(long sequence, string invocation, RuntimeRunEventKind kind) => Entry(run, sequence, kind) with
        {
            ToolCall = new()
            {
                Id = callId.ToString(),
                InvocationId = invocation,
                ToolId = "lookup",
                Name = "lookup",
                State = kind == RuntimeRunEventKind.ToolCallStarted ? RuntimeRunState.Running : RuntimeRunState.Succeeded,
                StartedAt = DateTimeOffset.UnixEpoch
            }
        };
        var rendered = context.Render<AgentRunCausality>(parameters => parameters.Add(value => value.Run, run).Add(value => value.Events,
            [
                Tool(1, "unlinked", RuntimeRunEventKind.ToolCallStarted),
                Tool(2, "unlinked", RuntimeRunEventKind.ToolCallCompleted),
                Model(3, requested: true, received: false),
                Tool(4, first, RuntimeRunEventKind.ToolCallStarted),
                Tool(5, first, RuntimeRunEventKind.ToolCallCompleted),
                Model(6, requested: true, received: true),
                Tool(7, second, RuntimeRunEventKind.ToolCallStarted),
                Tool(8, second, RuntimeRunEventKind.ToolCallCompleted),
                Model(9, requested: false, received: true)
            ]));

        var tables = rendered.FindComponents<ExecutionToolCalls>();
        CollectionAssert.AreEqual(new[] { first, first, second, second, "unlinked" },
            tables.Select(table => table.Instance.Calls.Single().InvocationId).ToArray());
    }

    private static RuntimeRun InspectionRun()
    {
        var workspace = new WorkspaceId(Guid.NewGuid());
        return new RuntimeRun
        {
            Id = "run-1",
            Name = "run-1",
            WorkspaceId = workspace,
            Scope = RuntimeRunScope.Workspace(Guid.NewGuid(), workspace, Guid.NewGuid()),
            Properties = new() { Agent = new("collector", 1), Input = new() { Messages = [] }, Execution = new() },
            Status = new() { State = RuntimeRunState.Succeeded, CreatedAt = DateTimeOffset.UnixEpoch }
        };
    }

    private static RuntimeRunEvent Entry(RuntimeRun run, long sequence, RuntimeRunEventKind kind) => new()
    {
        ScopeRef = run.ExecutionScopeRef,
        EventId = Guid.NewGuid(),
        RunId = run.Id,
        Kind = kind,
        Sequence = sequence,
        Timestamp = DateTimeOffset.UnixEpoch
    };

    [TestMethod]
    public void RuntimeTimelineShowsBothModelCallsAndKeepsToolEstimatesOutOfTheCumulativeTotal()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/dialog.js");
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var now = DateTimeOffset.UnixEpoch;
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var run = new RuntimeRun
        {
            Id = "run-1",
            Name = "run-1",
            WorkspaceId = new(scope.TargetId!.Value),
            Scope = RuntimeRunScope.Workspace(Guid.NewGuid(), new(scope.TargetId.Value), Guid.NewGuid()),
            Properties = new() { Agent = new("collector", 1), Input = new() { Messages = [] }, Execution = new() },
            Status = new() { State = RuntimeRunState.Succeeded, CreatedAt = now, CompletedAt = now.AddSeconds(3) }
        };
        var first = new RuntimeModelCall(Guid.NewGuid(), "collector", Guid.NewGuid(), now, true, true, false, new(12, 4, 16));
        var second = first with { Id = Guid.NewGuid(), RequestedTools = false, ReceivedToolResults = true, Usage = new(24, 6, 30), HasToolInput = true, HasPrompt = true };
        var body = """[{"callId":"call-1","result":{"corpus":{"reference":"fixture:corpus"}}}]""";
        var audit = new CaptureClient(new(body, body.Length));
        context.Services.AddSingleton<IToolGovernanceAuditClient>(audit);
        RuntimeRunEvent Entry(RuntimeModelCall call, int offset) => new()
        {
            ScopeRef = scope,
            EventId = call.Id,
            RunId = run.Id,
            Kind = RuntimeRunEventKind.ModelCallCompleted,
            Timestamp = now.AddSeconds(offset),
            ModelCall = call
        };
        var tool = new InspectionToolCall("call-1", "attempt-1", "web_crawl", "collector", null,
            "failed", now.AddSeconds(2), 200, null, false, "{}", "Timed out");
        var retry = tool with
        {
            InvocationId = "attempt-2",
            Attempt = 2,
            Status = "succeeded",
            StartedAt = tool.StartedAt.AddMilliseconds(200),
            DurationMilliseconds = 500,
            EstimatedResultTokens = 822,
            Error = null
        };
        var rows = ExecutionInspectionProjection.RuntimeRows(run, [Entry(first, 1), Entry(second, 3)], [retry, tool]);
        var rendered = context.Render<ExecutionTokenDetails>(parameters => parameters
            .Add(value => value.Rows, rows)
            .Add(value => value.Totals, new InspectionTokens(36, 10, 46))
            .Add(value => value.Owner, ToolExecutionOwnerKind.RuntimeRun)
            .Add(value => value.Scope, scope)
            .Add(value => value.RunId, run.Id));

        var details = rendered.FindAll("tbody > tr");
        Assert.HasCount(5, details);
        StringAssert.Contains(details[1].TextContent, "tool request");
        StringAssert.Contains(details[2].TextContent, "822");
        Assert.AreEqual("—", details[2].LastElementChild!.TextContent);
        Assert.AreEqual("46", details[3].LastElementChild!.TextContent);
        StringAssert.Contains(rendered.Find("tfoot").TextContent, "46");

        var callButtons = rendered.FindAll(".token-call-row .execution-call-disclosure");
        Assert.HasCount(3, callButtons);
        var toolSummary = callButtons[1];
        StringAssert.Contains(toolSummary.TextContent, "web_crawl");
        StringAssert.Contains(toolSummary.TextContent, "2 attempts");
        toolSummary.Click();
        var attemptHeads = rendered.FindAll(".token-call-detail-row .tool-attempt-title strong");
        CollectionAssert.AreEqual(new[] { "Attempt 1", "Attempt 2" }, attemptHeads.Select(heading => heading.TextContent).ToArray());
        var arguments = rendered.FindAll(".tool-attempt-disclosure summary").First(summary => summary.TextContent.Trim() == "Arguments");
        Assert.HasCount(1, arguments.QuerySelectorAll("svg"));

        rendered.FindAll(".execution-call-disclosure")[2].Click();
        rendered.FindAll(".execution-call-disclosure")[0].Click();
        Assert.HasCount(3, rendered.FindAll(".execution-call-disclosure[aria-expanded=true]"));
        Assert.HasCount(3, rendered.FindAll(".execution-call-disclosure > svg.execution-call-chevron"));
        Assert.HasCount(3, rendered.FindAll(".execution-call-disclosure > svg"));
        Assert.HasCount(3, rendered.FindAll(".token-call-detail-row"));
        Assert.IsTrue(rendered.FindAll(".token-model-detail").Any(detail => detail.TextContent.Contains("No tool results were retained", StringComparison.Ordinal)));
        Assert.IsTrue(rendered.FindAll(".token-model-detail").Any(detail => detail.TextContent.Contains("No prompt was retained", StringComparison.Ordinal)));
        rendered.FindAll(".execution-call-disclosure")[0].Click();
        Assert.HasCount(2, rendered.FindAll(".execution-call-disclosure[aria-expanded=true]"));
        Assert.HasCount(2, rendered.FindAll(".token-call-detail-row"));
        Assert.AreEqual(0, audit.Reads);
        var button = rendered.FindAll(".tool-response-viewer button")[1];
        Assert.AreEqual("View data", button.TextContent.Trim());
        button.Click();
        Assert.AreEqual((scope, run.Id, second.Id), audit.ModelRequest);
        Assert.Contains("fixture:corpus", rendered.Find("dialog pre").TextContent);
        Assert.AreNotEqual(body, rendered.Find("dialog pre").TextContent);
        rendered.Find("dialog button[aria-pressed]").Click();
        Assert.AreEqual(body, rendered.Find("dialog pre").TextContent);
        rendered.Find("dialog header button").Click();
        rendered.FindAll(".tool-response-viewer button")[0].Click();
        Assert.AreEqual((scope, run.Id, second.Id), audit.PromptRequest);
        Assert.Contains("Prompt sent to the model", rendered.Find("dialog h2").TextContent);
    }

    [TestMethod]
    public void ToolResponsesLoadOnDemandAndTheModalShowsTheFullRetainedCapture()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/dialog.js");
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var contents = new string('a', 8192) + "outside-preview";
        var audit = new CaptureClient(new(contents, contents.Length + 100));
        context.Services.AddSingleton<IToolGovernanceAuditClient>(audit);
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var call = new InspectionToolCall("call-1", "attempt-1", "web_crawl", "collector", "collect",
            "succeeded", DateTimeOffset.UnixEpoch, 500, 822, true, null, null);
        var rendered = context.Render<ExecutionToolCalls>(parameters => parameters
            .Add(value => value.Calls, new[] { call })
            .Add(value => value.Scope, scope)
            .Add(value => value.Owner, ToolExecutionOwnerKind.FlowRun)
            .Add(value => value.RunId, "flow-1"));

        rendered.Find(".execution-tool-calls > .data-grid-wrap > .data-grid .tool-call-name").Click();
        Assert.HasCount(2, rendered.FindAll(".tool-detail-identifiers .data-grid tbody tr"));
        Assert.HasCount(0, rendered.FindAll(".tool-detail-identifiers .collection-view-switch, .tool-detail-identifiers .collection-cards"));
        Assert.HasCount(1, rendered.FindAll(".tool-attempt-disclosure:first-of-type summary svg"));
        Assert.AreEqual(0, audit.Reads);
        Assert.HasCount(0, rendered.FindAll("dialog"));
        rendered.Find(".tool-response-viewer button").Click();
        Assert.AreEqual(1, audit.Reads);
        Assert.AreEqual((scope, "flow-1", "call-1", "attempt-1"), audit.Request);
        Assert.AreEqual(contents, rendered.Find("dialog pre").TextContent);
        StringAssert.Contains(rendered.Find("dialog").TextContent, "truncated at the host limit");
        rendered.Find("dialog header button").Click();
        Assert.HasCount(0, rendered.FindAll("dialog"));
        rendered.Find(".tool-response-viewer button").Click();
        Assert.AreEqual(1, audit.Reads);
        Assert.AreEqual(contents, rendered.Find("dialog pre").TextContent);
    }

    private sealed class CaptureClient(ToolResponseCapture capture) : IToolGovernanceAuditClient
    {
        public int Reads { get; private set; }
        public (ResourceScopeRef Scope, string Run, string Call, string Invocation) Request { get; private set; }

        public (ResourceScopeRef Scope, string Run, Guid Call) ModelRequest { get; private set; }

        public Task<ToolResponseCapture> GetModelInputAsync(ToolExecutionOwnerKind ownerKind, string runId,
            ResourceScopeRef scopeRef, Guid modelCallId, CancellationToken cancellationToken)
        {
            Reads++;
            ModelRequest = (scopeRef, runId, modelCallId);
            return Task.FromResult(capture);
        }

        public (ResourceScopeRef Scope, string Run, Guid Call) PromptRequest { get; private set; }

        public Task<ToolResponseCapture> GetModelPromptAsync(ToolExecutionOwnerKind ownerKind, string runId,
            ResourceScopeRef scopeRef, Guid modelCallId, CancellationToken cancellationToken)
        {
            Reads++;
            PromptRequest = (scopeRef, runId, modelCallId);
            return Task.FromResult(capture);
        }

        public Task<ToolResponseCapture> GetResponseAsync(ToolExecutionOwnerKind ownerKind, string runId,
            ResourceScopeRef scopeRef, string toolCallId, string invocationId, CancellationToken cancellationToken)
        {
            Reads++;
            Request = (scopeRef, runId, toolCallId, invocationId);
            return Task.FromResult(capture);
        }

        public Task<ToolGovernanceAuditPage> GetAsync(ToolExecutionOwnerKind ownerKind, string runId,
            ResourceScopeRef? scopeRef, long afterSequence, int limit, ToolGovernanceAuditFilters filters,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
