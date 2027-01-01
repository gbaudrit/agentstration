using System.Globalization;
using System.Text.Json;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Components;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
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
    [DataRow("en-US", "data_source_context_required", "The agent could not prepare its data source")]
    [DataRow("fr-FR", "data_source_context_required", "L’agent n’a pas pu préparer sa source de données")]
    [DataRow("fr-FR", "http_error", "Une erreur inattendue a interrompu l’exécution de l’agent.")]
    public void FailedAgentActivityShowsTheLocalizedCauseAndDiagnosticCode(string culture, string code, string expected)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            using var context = new BunitContext();
            context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
            var run = InspectionRun();
            run = run with { Status = run.Status with { State = RuntimeRunState.Failed, ErrorCode = code, Error = "Internal exception text" } };
            var failed = Entry(run, 1, RuntimeRunEventKind.RunCompleted) with { State = RuntimeRunState.Failed };
            var rendered = context.Render<FlowRunTimeline>(parameters => parameters
                .Add(value => value.Events, ExecutionInspectionProjection.RuntimeActivity(run, [failed]))
                .Add(value => value.View, FlowRunTimeline.TimelineView.Activity)
                .Add(value => value.Owner, ToolExecutionOwnerKind.RuntimeRun));
            var detail = rendered.Find(".flow-timeline-item p").TextContent;
            StringAssert.Contains(detail, expected);
            StringAssert.Contains(detail, code);
            Assert.DoesNotContain("Internal exception text", detail);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CausalitySeparatesInvocationsWhenTheProviderReusesACallIdInTheSameTurn(bool deferred)
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var run = InspectionRun();
        var turnId = Guid.NewGuid();
        var turnAttemptId = Guid.NewGuid();
        var callId = Guid.NewGuid();
        var first = deferred ? $"awp-deferred:{Guid.NewGuid():D}" : $"awp:{turnAttemptId:D}:{callId:D}:{Guid.NewGuid():D}";
        var second = deferred ? $"awp-deferred:{Guid.NewGuid():D}" : $"awp:{turnAttemptId:D}:{callId:D}:{Guid.NewGuid():D}";
        var workIds = new Dictionary<string, Guid>
        {
            [first] = Guid.NewGuid(),
            [second] = Guid.NewGuid(),
            ["unlinked"] = Guid.NewGuid()
        };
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
                Id = (deferred ? workIds[invocation] : callId).ToString(),
                ModelToolCallId = deferred ? callId : null,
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
        Assert.HasCount(5, tables);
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
    public void ReplayedRunEventsKeepBothAttemptsAndCountEachModelExchangeOnce()
    {
        var run = InspectionRun();
        var now = DateTimeOffset.UnixEpoch;
        var request = Entry(run, 1, RuntimeRunEventKind.ModelCallCompleted) with
        {
            ModelCall = new(Guid.NewGuid(), "collector", Guid.NewGuid(), now, true, true, false, new(12, 4, 16))
        };
        var first = new RuntimeToolCall
        {
            Id = Guid.NewGuid().ToString("D"),
            InvocationId = "first",
            ToolId = "lookup",
            Name = "lookup",
            StartedAt = now.AddSeconds(1),
            DurationMilliseconds = 250,
            Attempt = 1,
            State = RuntimeRunState.Failed
        };
        var retry = first with
        {
            InvocationId = "retry",
            StartedAt = now.AddSeconds(2),
            DurationMilliseconds = 750,
            Attempt = 2,
            State = RuntimeRunState.Succeeded,
            EstimatedResultTokens = 822
        };
        var failure = Entry(run, 2, RuntimeRunEventKind.ToolCallFailed) with { ToolCall = first };
        var success = Entry(run, 3, RuntimeRunEventKind.ToolCallCompleted) with { ToolCall = retry };
        var response = Entry(run, 4, RuntimeRunEventKind.ModelCallCompleted) with
        {
            Timestamp = now.AddSeconds(4),
            ModelCall = new(Guid.NewGuid(), "collector", Guid.NewGuid(), now.AddSeconds(3), true, false, true, new(24, 6, 30))
        };
        run = run with { Status = run.Status with { ToolCalls = [retry] } };
        RuntimeRunEvent[] events = [request, failure, success, request, failure, success, response, response];

        var tools = ExecutionInspectionProjection.RuntimeTools(run, events);
        var rows = ExecutionInspectionProjection.RuntimeRows(run, events, tools);

        Assert.HasCount(2, tools);
        Assert.AreEqual(250d, tools[0].DurationMilliseconds);
        Assert.AreEqual(750d, tools[1].DurationMilliseconds);
        Assert.HasCount(2, rows.Single(row => row.ToolAttempts is not null).ToolAttempts!);
        CollectionAssert.AreEqual(new long?[] { 16, 46 }, rows.Where(row => row.ExpectsUsage).Select(row => row.Cumulative).ToArray());
    }

    [TestMethod]
    [DataRow(true, "Appel au modèle · demande d’outil")]
    [DataRow(false, "Appel au modèle")]
    public void FrenchTimelineDistinguishesToolRequestsFromPlainResponsesWithoutTokenCounts(bool requested, string label)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            using var context = new BunitContext();
            context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
            var run = InspectionRun();
            var entry = Entry(run, 1, RuntimeRunEventKind.ModelCallCompleted) with
            {
                ModelCall = new(Guid.NewGuid(), "nantes-veille-memoire", null, DateTimeOffset.UnixEpoch,
                    true, requested, false, new(), "ollama", "qwen3.5:9b")
            };
            var rows = ExecutionInspectionProjection.RuntimeRows(run, [entry], []);
            var rendered = context.Render<ExecutionTokenDetails>(parameters => parameters
                .Add(value => value.Rows, rows)
                .Add(value => value.Totals, new InspectionTokens())
                .Add(value => value.Owner, ToolExecutionOwnerKind.RuntimeRun)
                .Add(value => value.Scope, run.ExecutionScopeRef)
                .Add(value => value.RunId, run.Id));

            var model = rendered.Find(".token-call-row");
            StringAssert.Contains(model.TextContent, label);
            Assert.AreEqual(requested, model.TextContent.Contains("demande d’outil", StringComparison.Ordinal));
            StringAssert.Contains(model.TextContent, "qwen3.5:9b");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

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
        rendered.Find("dialog .response-actions button[aria-pressed]").Click();
        Assert.AreEqual(body, rendered.Find("dialog pre").TextContent);
        rendered.Find("dialog header button").Click();
        rendered.FindAll(".tool-response-viewer button")[0].Click();
        Assert.AreEqual((scope, run.Id, second.Id), audit.PromptRequest);
        Assert.AreEqual("View data", rendered.Find("dialog h2").TextContent);
        Assert.Contains("Prompt sent to the model", rendered.Find("dialog header p").TextContent);
        var tabs = rendered.FindAll("dialog [role=tab]");
        Assert.AreEqual("true", tabs[0].GetAttribute("aria-selected"));
        Assert.AreEqual("Referenced values (0)", tabs[1].TextContent);
        tabs[1].Click();
        Assert.Contains("No references were detected", rendered.Find(".capture-empty").TextContent);
        Assert.AreEqual(2, audit.Reads);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RelayTargetsAppearInsideTheirOwnAttemptInToolAndTokenViews(bool tokens)
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var run = InspectionRun();
        var now = DateTimeOffset.UnixEpoch;
        const string relaySuffix = ":relay:123456781234123412341234567890ab";
        const string nestedSuffix = ":relay:123456781234123412341234567890ac";
        var first = Call("relay", "relay-attempt-1", "published-relay", 0, 400);
        var retry = Call("relay", "relay-attempt-2", "published-relay", 600, 1_000) with { Attempt = 2 };
        var firstTarget = Call(first.Id + relaySuffix, first.InvocationId + relaySuffix, "first-target", 50, 350);
        var retryTarget = Call(retry.Id + relaySuffix, retry.InvocationId + relaySuffix, "retry-target", 700, 900);
        var nestedTarget = Call(retryTarget.Id + nestedSuffix, retryTarget.InvocationId + nestedSuffix, "nested-target", 750, 850);
        var orphan = Call("missing" + relaySuffix, "missing-attempt" + relaySuffix, "orphan-target", 1_100, 1_200);
        run = run with { Status = run.Status with { ToolCalls = [nestedTarget, retryTarget, orphan, retry, firstTarget, first] } };
        var tools = ExecutionInspectionProjection.RuntimeTools(run, []);
        Assert.HasCount(3, tools);
        Assert.AreEqual(firstTarget.InvocationId, tools[0].RelayCalls.Single().InvocationId);
        Assert.AreEqual(nestedTarget.InvocationId, tools[1].RelayCalls.Single().RelayCalls.Single().InvocationId);
        Assert.IsEmpty(tools[2].RelayCalls);

        var rows = ExecutionInspectionProjection.RuntimeRows(run, [], tools);
        if (tokens)
        {
            Verify(context.Render<ExecutionTokenDetails>(parameters => parameters
                .Add(value => value.Rows, rows)
                .Add(value => value.Owner, ToolExecutionOwnerKind.RuntimeRun)
                .Add(value => value.Scope, run.ExecutionScopeRef)
                .Add(value => value.RunId, run.Id)));
        }
        else
        {
            Verify(context.Render<ExecutionToolCalls>(parameters => parameters
                .Add(value => value.Calls, tools)
                .Add(value => value.Owner, ToolExecutionOwnerKind.RuntimeRun)
                .Add(value => value.Scope, run.ExecutionScopeRef)
                .Add(value => value.RunId, run.Id)));
        }

        void Verify<T>(IRenderedComponent<T> rendered) where T : IComponent
        {
            var summaries = rendered.FindAll(".tool-call-name");
            Assert.HasCount(2, summaries);
            Assert.Contains("Relays to retry-target", summaries[0].TextContent);
            Assert.Contains("orphan-target", summaries[1].TextContent);
            summaries[0].Click();

            var waterfalls = rendered.FindAll(".execution-waterfall");
            Assert.HasCount(2, waterfalls);
            Assert.Contains("first-target", waterfalls[0].TextContent);
            Assert.DoesNotContain("retry-target", waterfalls[0].TextContent);
            Assert.Contains("retry-target", waterfalls[1].TextContent);
            Assert.Contains("nested-target", waterfalls[1].TextContent);
            var retryBars = waterfalls[1].QuerySelectorAll(".waterfall-child .waterfall-bar");
            Assert.HasCount(2, retryBars);
            Assert.AreEqual("inset-inline-start:25%;width:50%", retryBars[0].GetAttribute("style"));
            Assert.AreEqual("inset-inline-start:37.5%;width:25%", retryBars[1].GetAttribute("style"));
            Assert.IsTrue(rendered.FindAll("details.relay-target a").Any(link =>
                link.GetAttribute("href")?.Contains(Uri.EscapeDataString(retryTarget.InvocationId), StringComparison.Ordinal) == true));
        }

        RuntimeToolCall Call(string callId, string invocationId, string name, int started, int completed) => new()
        {
            Id = callId,
            InvocationId = invocationId,
            ToolId = name,
            Name = name,
            AgentName = name == "published-relay" ? "collector" : "internal-agent",
            State = RuntimeRunState.Succeeded,
            Attempt = 1,
            StartedAt = now.AddMilliseconds(started),
            CompletedAt = now.AddMilliseconds(completed),
            DurationMilliseconds = completed - started
        };
    }

    [TestMethod]
    [DataRow("en-US", "Acquisition Flow")]
    [DataRow("fr-FR", "Flow d’acquisition")]
    public void FailedToolAttemptLinksToItsAcquisitionFlow(string culture, string expectedLabel)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            using var context = new BunitContext();
            context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
            var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
            var call = new InspectionToolCall("call-1", "attempt-1", "news_feed_query", "collector", null,
                "failed", DateTimeOffset.UnixEpoch, null, null, false, null, "knowledge_acquisition_failed")
            {
                AcquisitionId = "acquisition-1",
                AcquisitionFlowRunId = "acquisition-flow-1"
            };
            var rendered = context.Render<ExecutionToolDetail>(parameters => parameters
                .Add(value => value.Call, call)
                .Add(value => value.Scope, scope)
                .Add(value => value.Owner, ToolExecutionOwnerKind.RuntimeRun)
                .Add(value => value.RunId, "run-1"));

            var link = rendered.Find(".tool-attempt-body a");
            StringAssert.Contains(link.TextContent, expectedLabel);
            StringAssert.Contains(link.TextContent, "acquisition-1");
            Assert.AreEqual($"/flow-runs/acquisition-flow-1?scopeRef={Uri.EscapeDataString(scope.Value)}", link.GetAttribute("href"));
            Assert.AreEqual("knowledge_acquisition_failed", rendered.Find(".tool-attempt-error span").TextContent);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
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
        audit.RefreshedCapture = new(string.Empty, contents.Length + 100) { UnavailableParts = 1, TruncatedAtCapture = true };
        rendered.Find(".tool-response-viewer button").Click();
        Assert.AreEqual(2, audit.Reads);
        Assert.Contains("Content unavailable.", rendered.Find("dialog").TextContent);
        Assert.IsEmpty(rendered.FindAll("dialog pre"));
    }

    [TestMethod]
    [DataRow("en-US", "Before replacement", "Partial comparison")]
    [DataRow("fr-FR", "Avant remplacement", "Comparaison partielle")]
    public void ComparisonIsOnDemandAndPinnedToTheSameCallAcrossInspectionViews(
        string culture, string before, string partial)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            using var context = new BunitContext();
            context.JSInterop.Mode = JSRuntimeMode.Loose;
            context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
            var audit = new CaptureClient(new("unrelated", 9));
            context.Services.AddSingleton<IToolGovernanceAuditClient>(audit);
            var run = InspectionRun();
            var call = new RuntimeModelCall(Guid.NewGuid(), "collector", null, DateTimeOffset.UnixEpoch, true, false, false, new())
            {
                HasPrompt = true,
                HasToolInput = true,
                RetainedReplacementCount = 2
            };
            var model = Entry(run, 1, RuntimeRunEventKind.ModelCallCompleted) with { ModelCall = call };
            var activity = context.Render<FlowRunTimeline>(parameters => parameters
                .Add(value => value.Events, ExecutionInspectionProjection.RuntimeActivity(run, [model]))
                .Add(value => value.View, FlowRunTimeline.TimelineView.Activity)
                .Add(value => value.Owner, ToolExecutionOwnerKind.RuntimeRun));
            var causal = context.Render<AgentRunCausality>(parameters => parameters.Add(value => value.Run, run)
                .Add(value => value.Events, new[] { model }));
            Assert.AreEqual(0, audit.Reads);
            Assert.DoesNotContain("example.test", activity.Markup);
            Assert.DoesNotContain("example.test", causal.Markup);
            var trigger = activity.FindAll(".response-trigger").Single(node => node.TextContent.Contains(call.Id.ToString("N")[..8], StringComparison.Ordinal));
            trigger.Click();
            Assert.AreEqual(1, audit.Reads);
            Assert.AreEqual((run.ExecutionScopeRef, run.Id, call.Id), audit.ModelRequest);
            Assert.Contains(before, activity.Find("dialog").TextContent);
            Assert.Contains(partial, activity.Find("dialog").TextContent);
            Assert.HasCount(1, activity.FindAll("dialog .comparison-field-table tbody tr"));
            Assert.Contains("example.test", activity.Find("dialog pre").TextContent);
            activity.FindAll("dialog [role=tab]")[1].Click();
            var selected = activity.Find("dialog [role=tab][aria-selected=true]");
            Assert.AreEqual(selected.Id, activity.Find("dialog [role=tabpanel]").GetAttribute("aria-labelledby"));
            Assert.IsEmpty(activity.FindAll(".comparison-field-table"));
            Assert.Contains("example.test", activity.Find("dialog pre").TextContent);
            Assert.HasCount(2, activity.FindAll(".comparison-change-table tbody tr"));
            Assert.Contains("builtin.url", activity.Find(".comparison-change-table").TextContent);
            activity.Find("dialog button.icon-button").Click();
            Assert.DoesNotContain("example.test", activity.Markup);
            causal.Find(".response-trigger").Click();
            Assert.AreEqual(2, audit.Reads);
            Assert.AreEqual((run.ExecutionScopeRef, run.Id, call.Id), audit.ModelRequest);
            var row = ExecutionInspectionProjection.RuntimeRows(run, [model], []).Single(item => item.ModelCallId == call.Id);
            Assert.AreEqual(2, row.RetainedReplacementCount);
        }
        finally { CultureInfo.CurrentUICulture = previousCulture; }
    }

    [TestMethod]
    public void ComparisonShowsNestedFieldsAndSignsTheCharacterChange()
    {
        using var culture = new TestCultureScope("fr-FR");
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var part = new ModelInputComparisonPart(2, 0, "tool", "call-1",
            """{"values":[{"key/name":"123456789012345","emoji":"🙂"}]}""",
            """{"values":[{"key/name":"[[v:1]]","emoji":"[[v:2]]"}]}""",
            [new("/values/0/key~1name", "long", "[[v:1]]"), new("/values/0/emoji", "short", "[[v:2]]"),
                new("/missing", "unknown", "[[v:3]]")]);
        var rendered = context.Render<ModelComparisonDetail>(parameters => parameters
            .Add(value => value.Comparison, new(Guid.NewGuid(), null, true, "v1", true, false, false, [part])));

        var rows = rendered.FindAll(".comparison-field-table tbody tr");
        Assert.HasCount(3, rows);
        Assert.Contains("/values/0/key~1name", rows[0].TextContent);
        Assert.Contains("-8", rows[0].TextContent);
        Assert.IsNotNull(rows[0].QuerySelector(".length-reduction"));
        Assert.Contains("+6", rows[1].TextContent);
        Assert.IsNotNull(rows[1].QuerySelector(".length-increase"));
        Assert.Contains("Valeur indisponible", rows[2].TextContent);
        Assert.Contains("-2 caractères au total", rendered.Find("[data-testid=comparison-length-total]").TextContent);
        Assert.Contains("Comparaison partielle", rendered.Markup);
        Assert.IsFalse(rendered.Find(".comparison-disclosure").HasAttribute("open"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void TruncatedComparisonReportsTheRecordedLimitAndCountsRetainedEvidence(bool recordedLimit)
    {
        using var culture = new TestCultureScope("fr-FR");
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var comparison = new ModelInputComparison(Guid.NewGuid(), null, true, "v1", true, true, false,
            [new(0, 0, "user", null, "Court", "Court", [])])
        {
            CaptureLimits = recordedLimit
                ? [new(ModelInputCaptureLimitKind.ObservationLength, 8192), new(ModelInputCaptureLimitKind.ComparisonLength, 16_384)] : []
        };
        var rendered = context.Render<ModelComparisonDetail>(parameters => parameters.Add(value => value.Comparison, comparison));

        Assert.Contains("Remplacements conservés · 0", rendered.Find(".comparison-count").TextContent);
        var notice = rendered.Find(".comparison-capture-notice");
        Assert.Contains("Parties conservées · 1", notice.TextContent);
        Assert.Contains("Agentstration:ToolExecution:MaximumResponseLength", notice.TextContent);
        if (recordedLimit)
        {
            Assert.Contains(8192.ToString("N0", CultureInfo.CurrentCulture), notice.QuerySelectorAll("li")[0].TextContent);
            Assert.Contains(16_384.ToString("N0", CultureInfo.CurrentCulture), notice.QuerySelectorAll("li")[1].TextContent);
        }
        else Assert.Contains("Le plafond appliqué à cette capture n’a pas été enregistré.", notice.TextContent);
        rendered.FindAll("[role=tab]")[1].Click();
        Assert.IsNotNull(rendered.Find(".comparison-capture-notice"));
    }

    [TestMethod]
    [DataRow("en-US", "No comparable content is available.")]
    [DataRow("fr-FR", "Aucun contenu comparable n’est disponible.")]
    public void PartialComparisonWithNoAvailablePartsDoesNotReportZeroReplacements(string cultureName, string unavailable)
    {
        using var culture = new TestCultureScope(cultureName);
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var comparison = new ModelInputComparison(Guid.NewGuid(), null, true, "v1", true, false, false, []);
        var rendered = context.Render<ModelComparisonDetail>(parameters => parameters.Add(value => value.Comparison, comparison));

        Assert.IsEmpty(rendered.FindAll(".comparison-count"));
        Assert.AreEqual(unavailable, rendered.Find(".comparison-empty").TextContent.Trim());
        rendered.FindAll("[role=tab]")[1].Click();
        Assert.AreEqual(unavailable, rendered.Find(".comparison-empty").TextContent.Trim());
    }

    [TestMethod]
    public void LongFieldKeepsItsValuesAndPagesReferencesAndFullPartChanges()
    {
        using var culture = new TestCultureScope("fr-FR");
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var aliases = Enumerable.Range(1, 373).Select(index => FormattableString.Invariant($"[[v:{index:x32}]]")).ToArray();
        var before = string.Join('\n', aliases.Select(alias => "https://example.test/" + new string('a', 250) + "/" + alias[4..^2]));
        var sent = string.Join('\n', aliases);
        var changes = aliases.Select(alias => new ModelInputChange("/content", "builtin.url", alias)).ToArray();
        var part = new ModelInputComparisonPart(2, 0, "tool", "call-1",
            JsonSerializer.Serialize(new { content = before }), JsonSerializer.Serialize(new { content = sent }), changes);
        var rendered = context.Render<ModelComparisonDetail>(parameters => parameters
            .Add(value => value.Comparison, new(Guid.NewGuid(), null, true, "v1", true, false, false, [part])));

        var panes = rendered.FindAll(".comparison-field-table [data-comparison-pair] [data-comparison-pane]");
        Assert.AreEqual(before, panes[0].TextContent);
        Assert.AreEqual(sent, panes[1].TextContent);
        Assert.IsEmpty(rendered.FindAll(".reference-marker"));
        Assert.IsEmpty(rendered.FindAll(".comparison-change-table"));
        var toggle = rendered.Find(".comparison-reference-toggle");
        Assert.Contains("373", toggle.TextContent);
        toggle.Click();
        Assert.HasCount(12, rendered.FindAll(".comparison-reference-panel .reference-marker"));
        rendered.Find(".comparison-reference-panel button[aria-label='Page 32']").Click();
        Assert.AreEqual(aliases[^1], rendered.Find(".comparison-reference-panel .reference-marker code").TextContent);
        rendered.Find(".comparison-reference-toggle").Click();
        Assert.IsEmpty(rendered.FindAll(".comparison-reference-panel"));

        rendered.Find("details.comparison-disclosure summary").Click();
        Assert.HasCount(8, rendered.FindAll(".comparison-change-table tbody tr"));
        rendered.Find("details.comparison-disclosure button[aria-label='Page 47']").Click();
        Assert.HasCount(5, rendered.FindAll(".comparison-change-table tbody tr"));
        Assert.AreEqual(aliases[^1], rendered.FindAll(".comparison-change-table .reference-marker code")[^1].TextContent);
        rendered.FindAll("[role=tab]")[1].Click();
        Assert.HasCount(5, rendered.FindAll(".comparison-change-table tbody tr"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void CaptureKeepsItsDefaultAndOnlyShowsOriginalsFromTheMatchingLane(bool prompt)
    {
        using var culture = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        const string first = "[[v:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa]]";
        const string other = "[[d:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb/v]]";
        const string instructionReference = "[[v:cccccccccccccccccccccccccccccccc]]";
        var value = new { visible = first };
        var sent = JsonSerializer.Serialize(value);
        var capture = prompt
            ? JsonSerializer.Serialize(new
            {
                instructions = $"Read {instructionReference}",
                messages = new[] { new { role = "user", content = new[] { sent, other } } }
            })
            : JsonSerializer.Serialize(new[] { new { callId = "tool-1", result = value } });
        var audit = new CaptureClient(new(capture, capture.Length))
        {
            ComparisonParts =
            [
                new(0, 0, "user", null, """{"visible":"prompt-original"}""", sent, [new("/visible", "rule", first)]),
                new(1, 0, "tool", "tool-1", """{"visible":"tool-original"}""", sent, [new("/visible", "rule", first)]),
                new(2, 0, "tool", "other-tool", """{"visible":"unrelated-original"}""", sent, [new("/visible", "rule", first)])
            ]
        };
        context.Services.AddSingleton<IToolGovernanceAuditClient>(audit);
        var rendered = context.Render<ToolResponseViewer>(parameters => parameters
            .Add(value => value.Owner, ToolExecutionOwnerKind.RuntimeRun)
            .Add(value => value.Scope, ResourceScopeRef.Instance)
            .Add(value => value.RunId, "run-1")
            .Add(value => value.ModelCallId, Guid.NewGuid())
            .Add(value => value.ShowPrompt, prompt)
            .Add(value => value.CompactTrigger, true));

        rendered.Find(".response-trigger").Click();
        Assert.AreEqual(1, audit.Reads);
        Assert.Contains(first, rendered.Find("pre").TextContent);
        Assert.Contains("Copy raw text", rendered.Find(".response-actions").TextContent);
        Assert.Contains("Download capture", rendered.Find(".response-actions").TextContent);
        rendered.FindAll("dialog [role=tab]")[1].Click();
        Assert.AreEqual(2, audit.Reads);
        var references = rendered.Find("[data-testid=captured-references]").TextContent;
        Assert.Contains(prompt ? "prompt-original" : "tool-original", references);
        Assert.Contains(prompt ? "/messages/0/content/0/visible" : "/0/result/visible", references);
        Assert.DoesNotContain(prompt ? "tool-original" : "prompt-original", references);
        Assert.DoesNotContain("unrelated-original", references);
        if (prompt) Assert.Contains("Value unavailable", references);
        Assert.DoesNotContain("Copy raw text", rendered.Find("dialog").TextContent);
        var disclosures = rendered.FindAll(".reference-toggle");
        Assert.AreEqual("true", disclosures[0].GetAttribute("aria-expanded"));
        Assert.AreEqual(first, rendered.Find(".reference-marker code").TextContent);
        disclosures[0].Click();
        Assert.IsEmpty(rendered.FindAll(".reference-marker"));
        if (prompt)
        {
            rendered.FindAll(".reference-toggle").Single(button => button.TextContent.Trim() == "/instructions").Click();
            Assert.AreEqual(instructionReference, rendered.Find(".reference-marker code").TextContent);
            rendered.FindAll(".reference-toggle").Single(button => button.TextContent.Trim() == "/messages/0/content/1").Click();
            Assert.AreEqual(other, rendered.FindAll(".reference-marker code")[1].TextContent);
        }

        rendered.FindAll("dialog [role=tab]")[0].Click();
        Assert.Contains(first, rendered.Find("pre").TextContent);
        rendered.Find("dialog header button").Click();
        rendered.Find(".response-trigger").Click();
        Assert.Contains(first, rendered.Find("pre").TextContent);
        Assert.IsEmpty(rendered.FindAll("[data-testid=captured-references]"));
    }

    [TestMethod]
    [DataRow("Copy raw text")]
    [DataRow("Download capture")]
    public void CaptureExportRechecksAccessBeforeUsingDisplayedContent(string action)
    {
        using var culture = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        const string displayed = """[{"callId":"tool-1","result":{"value":"fixture"}}]""";
        var audit = new CaptureClient(new(displayed, displayed.Length));
        context.Services.AddSingleton<IToolGovernanceAuditClient>(audit);
        var rendered = context.Render<ToolResponseViewer>(parameters => parameters
            .Add(value => value.Owner, ToolExecutionOwnerKind.RuntimeRun)
            .Add(value => value.Scope, ResourceScopeRef.Instance)
            .Add(value => value.RunId, "run-1")
            .Add(value => value.ModelCallId, Guid.NewGuid()));

        rendered.Find(".response-trigger").Click();
        Assert.Contains("fixture", rendered.Find("pre").TextContent);
        audit.RefreshedCapture = new(string.Empty, displayed.Length) { UnavailableParts = 1, TruncatedAtCapture = false };
        rendered.FindAll(".response-actions button").Single(button => button.TextContent.Trim() == action).Click();

        Assert.AreEqual(2, audit.Reads);
        Assert.Contains("Content unavailable.", rendered.Find("dialog").TextContent);
        Assert.IsEmpty(rendered.FindAll("pre"));
        Assert.IsEmpty(rendered.FindAll(".response-actions"));
        Assert.IsTrue(context.JSInterop.Invocations.Any(invocation => invocation.Identifier == "Blazor._internal.domWrapper.focus"));
        audit.RefreshedCapture = null;
        rendered.Find(".response-feedback button").Click();
        Assert.AreEqual(3, audit.Reads);
        Assert.Contains("fixture", rendered.Find("pre").TextContent);
    }

    [TestMethod]
    [DataRow("en-US", "Partial capture.")]
    [DataRow("fr-FR", "Capture partielle.")]
    public void PartialCaptureStatusIsAvailableOnBothTabs(string locale, string notice)
    {
        using var culture = new TestCultureScope(locale);
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        const string displayed = """[{"contentUnavailable":true},{"callId":"tool-2","result":"fixture"}]""";
        context.Services.AddSingleton<IToolGovernanceAuditClient>(
            new CaptureClient(new(displayed, displayed.Length) { UnavailableParts = 1 }));
        var rendered = context.Render<ToolResponseViewer>(parameters => parameters
            .Add(value => value.Owner, ToolExecutionOwnerKind.FlowRun)
            .Add(value => value.Scope, ResourceScopeRef.Instance)
            .Add(value => value.RunId, "flow-1")
            .Add(value => value.ModelCallId, Guid.NewGuid()));

        rendered.Find(".response-trigger").Click();
        Assert.Contains(notice, rendered.Find(".response-info [role=status]").TextContent);
        rendered.FindAll("dialog [role=tab]")[1].Click();
        Assert.Contains(notice, rendered.Find(".captured-references").TextContent);
    }

    private sealed class CaptureClient(ToolResponseCapture capture) : IToolGovernanceAuditClient
    {
        public int Reads { get; private set; }
        public IReadOnlyList<ModelInputComparisonPart>? ComparisonParts { get; init; }
        public ToolResponseCapture? RefreshedCapture { get; set; }
        public (ResourceScopeRef Scope, string Run, string Call, string Invocation) Request { get; private set; }

        public (ResourceScopeRef Scope, string Run, Guid Call) ModelRequest { get; private set; }

        public Task<ToolResponseCapture> GetModelInputAsync(ToolExecutionOwnerKind ownerKind, string runId,
            ResourceScopeRef scopeRef, Guid modelCallId, CancellationToken cancellationToken)
        {
            Reads++;
            ModelRequest = (scopeRef, runId, modelCallId);
            return Task.FromResult(RefreshedCapture ?? capture);
        }

        public (ResourceScopeRef Scope, string Run, Guid Call) PromptRequest { get; private set; }

        public Task<ModelInputComparison> GetModelComparisonAsync(ToolExecutionOwnerKind ownerKind, string runId,
            ResourceScopeRef scopeRef, Guid modelCallId, CancellationToken cancellationToken)
        {
            Reads++;
            ModelRequest = (scopeRef, runId, modelCallId);
            ModelInputChange match = new("", "builtin.url", "[[v:18]]");
            return Task.FromResult(new ModelInputComparison(modelCallId, Guid.NewGuid(), true, "v1", true, false, false,
                ComparisonParts ??
                [new(0, 0, "user", null, "https://example.test/a https://example.test/a", "[[v:18]] [[v:18]]", [match, match])]));
        }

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
            return Task.FromResult(RefreshedCapture ?? capture);
        }

        public Task<ToolGovernanceAuditPage> GetAsync(ToolExecutionOwnerKind ownerKind, string runId,
            ResourceScopeRef? scopeRef, long afterSequence, int limit, ToolGovernanceAuditFilters filters,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
