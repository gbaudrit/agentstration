using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Models.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class AgentRunnerScreenTests
{
    [TestMethod]
    public void NewRunShowsTheDefinitionScopeInTheHeaderAndAFullSizePrompt()
    {
        using var handler = new Handler();
        using var context = Context(handler);
        var rendered = NewRunner(context);

        var prompt = rendered.WaitForElement("textarea[data-testid=agent-run-prompt]");
        Assert.AreEqual("12", prompt.GetAttribute("rows"));
        Assert.HasCount(1, rendered.FindAll(".resource-header-badges [data-scope-ref='/instance']"));
        Assert.IsEmpty(rendered.FindAll("#agent-runner-form [data-scope-ref]"));
    }

    [TestMethod]
    public void RequestInputsAndInvalidNumberRemainMountedAcrossSections()
    {
        using var handler = new Handler(); using var context = Context(handler); var rendered = NewRunner(context);
        rendered.WaitForElement("[data-testid=agent-run-prompt]").Change("Pending prompt");
        rendered.Find("form .text-button").Click();
        rendered.Find("form input[type=number]").Change("invalid");
        var form = rendered.FindComponent<Microsoft.AspNetCore.Components.Forms.EditForm>().Instance.EditContext;
        Select(context, "overview"); Select(context, "run");
        Assert.AreSame(form, rendered.FindComponent<Microsoft.AspNetCore.Components.Forms.EditForm>().Instance.EditContext);
        Assert.AreEqual("Pending prompt", rendered.Find("[data-testid=agent-run-prompt]").GetAttribute("value"));
        Assert.AreEqual("invalid", rendered.Find("form input[type=number]").GetAttribute("value"));
        Assert.IsTrue(rendered.FindComponent<UnsavedNavigationGuard>().Instance.IsDirty);
        Assert.IsTrue(rendered.Find("[data-testid=agent-run-submit]").HasAttribute("disabled"));
        Assert.AreEqual(1, handler.AgentReads);
        Assert.AreEqual(Owner.Value, handler.ModelOwner);
        Assert.AreEqual(Owner.Value, handler.ReadinessOwner);
    }

    [TestMethod]
    public void LateDefaultContextNormalizationKeepsTheRequestAndItsEditContext()
    {
        using var handler = new Handler(); var navigationContext = new NavigationContext();
        using var context = Context(handler, navigationContext: navigationContext); var rendered = NewRunner(context);
        rendered.WaitForElement("[data-testid=agent-run-prompt]").Change("Keep this pending request");
        var form = rendered.FindComponent<Microsoft.AspNetCore.Components.Forms.EditForm>().Instance.EditContext;
        navigationContext.ScopeRef = Execution.Value;
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/agents/runner/run?namespace=team&scopeRef=" + Uri.EscapeDataString(Owner.Value) + "&context=" + Uri.EscapeDataString(Execution.Value) + "#run");
        rendered.Render();
        Assert.AreSame(form, rendered.FindComponent<Microsoft.AspNetCore.Components.Forms.EditForm>().Instance.EditContext);
        Assert.AreEqual("Keep this pending request", rendered.Find("[data-testid=agent-run-prompt]").GetAttribute("value"));
        Assert.AreEqual(1, handler.AgentReads);
        Assert.IsTrue(rendered.FindComponent<UnsavedNavigationGuard>().Instance.IsDirty);
    }

    [TestMethod]
    public void CreatingARunKeepsTheExactAgentReferenceAndLeavesExecutionScopeInferenceToTheApi()
    {
        using var handler = new Handler(); var navigationContext = new NavigationContext();
        using var context = Context(handler, navigationContext: navigationContext); var rendered = NewRunner(context);
        rendered.WaitForElement("[data-testid=agent-run-prompt]").Change("Deterministic fixture request");
        rendered.Find("form .text-button").Click();
        rendered.FindAll(".tool-capture-fields input[role=switch]")[2].Change(true);
        rendered.Find("form").Submit();
        rendered.WaitForAssertion(() => Assert.IsNotNull(handler.Created));
        Assert.AreEqual(Owner, handler.Created!.Agent.ScopeRef);
        Assert.AreEqual(new ResourceNamespace("team"), handler.Created.Agent.Namespace);
        Assert.AreEqual(handler.Agent.Uid, handler.Created.Agent.ResourceUid);
        Assert.AreEqual(7, handler.Created.Agent.Version);
        Assert.IsNull(handler.Created.ExecutionScopeRef);
        Assert.IsTrue(handler.Created.Execution.PersistModelPrompt);
        Assert.IsFalse(rendered.FindComponent<UnsavedNavigationGuard>().Instance.IsDirty);
        rendered.WaitForAssertion(() => Assert.AreEqual("execution/response", rendered.FindComponent<ResourceNavigation>().Instance.CurrentPath));
        navigationContext.ScopeRef = Execution.Value;
        rendered.Render();
        Assert.AreEqual("created", rendered.FindComponent<ResourceDetailsTemplate>().Instance.TechnicalName);
        Assert.AreEqual(1, handler.AgentReads);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RecordedRunShowsItsLogicalScopeInTheHeaderAndKeepsHistoricalDefinitionFacts(bool usesOperationalWorkspace)
    {
        using var handler = new Handler { RecordedLogicalScope = usesOperationalWorkspace ? Owner : null };
        using var context = Context(handler);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/recorded?scopeRef=" + Uri.EscapeDataString(Execution.Value) + "#overview");
        var rendered = context.Render<AgentRunner>(p => p.Add(value => value.RunId, "recorded"));
        rendered.WaitForElement(".resource-identity-summary");
        var template = rendered.FindComponent<ResourceDetailsTemplate>().Instance;
        var executionScope = usesOperationalWorkspace ? Owner : Execution;
        Assert.AreEqual(executionScope, template.ScopeRef);
        Assert.IsNull(template.Namespace);
        Assert.IsNull(template.Enabled);
        Assert.AreEqual(executionScope.Value, rendered.Find(".resource-header-badges [data-scope-ref]").GetAttribute("data-scope-ref"));
        StringAssert.Contains(rendered.Find(".resource-configuration-summary").TextContent, "recorded-profile");
        StringAssert.Contains(rendered.Find(".resource-configuration-summary").TextContent, "recorded-model");
        Assert.DoesNotContain("current-profile", rendered.Find(".resource-configuration-summary").TextContent);
        Assert.AreEqual(2, handler.Stored.Properties.Agent.Version);
        Assert.AreEqual(7, handler.Agent.Generation);
        Select(context, "run");
        Assert.IsEmpty(rendered.FindAll("#agent-runner-form [data-scope-ref]"));
        Select(context, "execution/details");
        var details = rendered.Find(".runner-details");
        Assert.AreEqual(Owner.Value, details.QuerySelector("[data-testid=agent-run-definition-scope] [data-scope-ref]")!.GetAttribute("data-scope-ref"));
        StringAssert.Contains(details.TextContent, "35 input");
        StringAssert.Contains(details.TextContent, "11 output");
        StringAssert.Contains(details.TextContent, "46 total");
        Select(context, "history");
        StringAssert.Contains(rendered.Markup, "team/runner");
        Assert.AreEqual(1, handler.RunReads);
    }

    [TestMethod]
    public void ReadOnlyActorsCannotRunOrPrepareEvenWhenTheModelResolves()
    {
        using var handler = new Handler(); using var context = Context(handler, canWrite: false); var rendered = NewRunner(context);
        rendered.WaitForElement("[data-testid=agent-run-prompt]").Change("A valid fixture prompt");
        Assert.IsTrue(rendered.Find("[data-testid=agent-run-submit]").HasAttribute("disabled"));
        Assert.IsTrue(rendered.FindAll(".resource-header .resource-action-bar button").Single(value => value.TextContent.Trim() == "Reconcile runtime").HasAttribute("disabled"));
        rendered.Find("form").Submit();
        Assert.IsNull(handler.Created);
        Assert.AreEqual(0, handler.Prepares);
    }

    [TestMethod]
    [DataRow("en-US", "query-documents · The parameter $.request is not declared in the published schema.")]
    [DataRow("fr-FR", "query-documents · Le paramètre $.request n’est pas déclaré dans le schéma publié.")]
    public void FailedRunDisplaysTheDeferredToolArgumentDiagnostic(string locale, string expected)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new Handler
        {
            RecordedState = RuntimeRunState.Failed,
            ContractFailure = new("tool-input", "tool:query-documents", "$.request", "tool_argument_unknown",
                "value matching the Tool input schema", "invalid", Code: "tool_argument_unknown")
        };
        using var context = Context(handler, canWrite: false);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/recorded?scopeRef=" + Uri.EscapeDataString(Execution.Value) + "#execution/response");
        var page = context.Render<AgentRunner>(parameters => parameters.Add(value => value.RunId, "recorded"));
        Assert.AreEqual(expected, page.WaitForElement(".contract-failure-summary").TextContent.Trim());
        Assert.AreEqual("Recorded response", page.WaitForElement(".markdown-body p").TextContent);
    }

    [TestMethod]
    public void DirectAgentOutputDiagnosticShowsTheRunWithoutAFlowLink()
    {
        using var handler = new Handler
        {
            RecordedState = RuntimeRunState.Failed,
            ContractFailure = new("agent-output", "agent:output", "$", "json_schema_instance_type",
                "value matching the Agent output contract", "number", "recorded", "agent", "data_contract_violation")
        };
        using var context = Context(handler, canWrite: false);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/recorded?scopeRef=" + Uri.EscapeDataString(Execution.Value) + "#execution/response");
        var page = context.Render<AgentRunner>(parameters => parameters.Add(value => value.RunId, "recorded"));
        page.WaitForElement(".contract-failure-toggle").Click();
        var location = page.WaitForElement(".contract-location dd");
        Assert.AreEqual("recorded", location.TextContent.Trim());
        Assert.IsEmpty(location.QuerySelectorAll("a[href]"));
    }

    [TestMethod]
    [DataRow("en-US", RuntimeRunState.Failed, null, "Failed — no response from the agent.")]
    [DataRow("fr-FR", RuntimeRunState.Failed, null, "Échec — aucune réponse de l’agent.")]
    [DataRow("en-US", RuntimeRunState.Cancelled, "", "Cancelled — no response from the agent.")]
    [DataRow("fr-FR", RuntimeRunState.Cancelled, "", "Annulée — aucune réponse de l’agent.")]
    [DataRow("en-US", RuntimeRunState.TimedOut, " ", "Timed out — no response from the agent.")]
    [DataRow("fr-FR", RuntimeRunState.Succeeded, null, "Réussie — aucune réponse de l’agent.")]
    [DataRow("fr-FR", RuntimeRunState.Cancelled, "Partial reply", "Partial reply")]
    public void ReopenedRunPreservesAnAnswerOrExplainsItsAbsence(string locale, RuntimeRunState state, string? response, string expected)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new Handler { RecordedState = state, RecordedResponse = response };
        using var context = Context(handler);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/recorded?scopeRef=" + Uri.EscapeDataString(Execution.Value) + "#execution/response");
        var page = context.Render<AgentRunner>(parameters => parameters.Add(value => value.RunId, "recorded"));
        var selector = string.IsNullOrWhiteSpace(response) ? ".runner-response pre" : ".markdown-body p";
        Assert.AreEqual(expected, page.WaitForElement(selector).TextContent);
        Assert.IsFalse(context.JSInterop.Invocations.Any(call => call.Identifier == "agentstrationRuns.focusStatusAfterStop"));
    }

    [TestMethod]
    [DataRow("en-US", 0, "Waiting for the agent response…", "Some calls may require approval.", "Cancelled — no response from the agent.")]
    [DataRow("fr-FR", 1, "En attente de la réponse de l’agent…", "Certains appels peuvent nécessiter une approbation.", "Annulée — aucune réponse de l’agent.")]
    public async Task StopEndsTheWaitAndReturnsKeyboardFocusToTheRunStatus(string locale, int detail, string waiting, string pending, string stopped)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new Handler { RecordedState = RuntimeRunState.WaitingForTool, RecordedResponse = null };
        using var context = Context(handler);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/recorded?scopeRef=" + Uri.EscapeDataString(Execution.Value) + "#execution/response");
        var page = context.Render<AgentRunner>(parameters => parameters.Add(value => value.RunId, "recorded"));
        Assert.AreEqual(waiting, page.WaitForElement(".runner-response pre").TextContent);
        Select(context, "execution/tools");
        Assert.Contains(pending, page.Find(".execution-tool-calls").TextContent);
        await page.Find(".resource-header .resource-action-bar button.button-danger").ClickAsync(new() { Detail = detail });
        page.WaitForElement("[data-run-state=Cancelled]");
        Assert.IsEmpty(page.FindAll(".resource-header .resource-action-bar button.button-danger"));
        Assert.DoesNotContain(pending, page.Find(".execution-tool-calls").TextContent);
        Assert.AreEqual(detail == 0 ? 1 : 0, context.JSInterop.Invocations.Count(call => call.Identifier == "agentstrationRuns.focusStatusAfterStop"));
        Select(context, "execution/response");
        Assert.AreEqual(stopped, page.Find(".runner-response pre").TextContent);
    }

    [TestMethod]
    [DataRow("en-US", "Waiting for Tools", true)]
    [DataRow("fr-FR", "En attente des outils", false)]
    public void WaitingRunExposesCancellationAccordingToTheScopedPermission(string locale, string waiting, bool canExecute)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new Handler { RecordedState = RuntimeRunState.WaitingForTool };
        using var context = Context(handler, canWrite: canExecute);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/recorded?scopeRef=" + Uri.EscapeDataString(Execution.Value) + "#overview");
        var rendered = context.Render<AgentRunner>(parameters => parameters.Add(page => page.RunId, "recorded"));
        rendered.WaitForElement("[data-run-state=WaitingForTool]");
        Assert.AreEqual(waiting, rendered.FindComponent<ResourceDetailsTemplate>().Instance.StatusText);
        Assert.AreEqual(!canExecute, rendered.Find(".resource-header .resource-action-bar button.button-danger").HasAttribute("disabled"));
    }

    [TestMethod]
    [DataRow("en-US", "including {0} waiting for approval")]
    [DataRow("fr-FR", "dont {0} d’attente d’approbation")]
    public void ExecutionDetailsShowWallClockAndApprovalWait(string locale, string approvalDetail)
    {
        using var culture = new TestCultureScope(locale);
        var createdAt = DateTimeOffset.UnixEpoch;
        using var handler = new Handler
        {
            CompletedAt = createdAt.AddDays(1).AddMinutes(2),
            Placement = new(Guid.NewGuid(), "RuntimeRun", "recorded", "Succeeded", "fixture", "1.0", "1.4",
                createdAt, createdAt.AddDays(1).AddMinutes(2), [], Execution)
            {
                ApprovalWaitDuration = TimeSpan.FromDays(1)
            }
        };
        using var context = Context(handler);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/recorded?scopeRef="
            + Uri.EscapeDataString(Execution.Value) + "#execution/details");
        var rendered = context.Render<AgentRunner>(parameters => parameters.Add(page => page.RunId, "recorded"));

        var wait = rendered.WaitForElement("[data-testid=run-approval-wait]");
        var formatting = System.Globalization.CultureInfo.CurrentCulture;
        Assert.Contains(string.Format(formatting, approvalDetail, TimeSpan.FromDays(1).ToString("g", formatting)), wait.TextContent);
        Assert.Contains((TimeSpan.FromDays(1) + TimeSpan.FromMinutes(2)).ToString("g", formatting), wait.ParentElement!.TextContent);
    }

    [TestMethod]
    [DataRow("en-US", "Worker released while waiting for 1 Tool call(s)", "Model call completed", "Tool call 1 of 1 failed")]
    [DataRow("fr-FR", "Worker libéré pendant l’attente de 1 appel(s) d’outil", "Appel au modèle terminé", "Échec de l’appel d’outil 1 sur 1")]
    public void ActivityShowsDeferredToolsAndModelCallsInSequence(string locale, string waiting, string model, string failed)
    {
        using var culture = new TestCultureScope(locale);
        var batchId = Guid.NewGuid();
        RuntimeRunEvent Entry(long sequence, RuntimeRunEventKind kind) => new()
        {
            ScopeRef = Execution,
            RunId = "recorded",
            Sequence = sequence,
            Kind = kind,
            EventId = Guid.NewGuid(),
            Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(sequence)
        };
        using var handler = new Handler
        {
            Events =
            [
                Entry(1, RuntimeRunEventKind.StatusChanged) with
                {
                    State = RuntimeRunState.WaitingForTool, DeferredTool = new(batchId, 1, 1)
                },
                Entry(2, RuntimeRunEventKind.ModelCallCompleted) with
                {
                    ModelCall = new(Guid.NewGuid(), "runner", null, DateTimeOffset.UnixEpoch.AddSeconds(2), true, false, false, new())
                },
                Entry(3, RuntimeRunEventKind.StatusChanged) with
                {
                    DeferredTool = new(batchId, 1, 1, 1, "query_documents", "fixture_error")
                }
            ]
        };
        using var context = Context(handler);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/recorded?scopeRef=" + Uri.EscapeDataString(Execution.Value) + "#execution/activity");
        var rendered = context.Render<AgentRunner>(parameters => parameters.Add(page => page.RunId, "recorded"));
        rendered.WaitForAssertion(() =>
        {
            var rows = rendered.FindAll(".flow-timeline-item");
            Assert.HasCount(3, rows);
            Assert.AreEqual(waiting, rows[0].QuerySelector("strong")!.TextContent);
            StringAssert.Contains(rows[1].QuerySelector("strong")!.TextContent, model);
            Assert.AreEqual(failed, rows[2].QuerySelector("strong")!.TextContent);
            Assert.AreEqual("query_documents · fixture_error", rows[2].QuerySelector("p")!.TextContent);
        });
    }

    [TestMethod]
    public async Task AnOldAgentReplyCannotReplaceTheNextResource()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(); handler.AgentLoader = name => name == "runner" ? pending.Task : Task.FromResult(handler.Reply(handler.Agent with { Metadata = handler.Agent.Metadata with { Name = name } }));
        using var context = Context(handler); var rendered = NewRunner(context);
        rendered.Render(p => p.Add(value => value.Name, "other"));
        rendered.WaitForElement("[data-testid=agent-run-prompt]");
        await rendered.InvokeAsync(() => pending.SetResult(handler.Reply(handler.Agent)));
        Assert.AreEqual("other", rendered.FindComponent<ResourceDetailsTemplate>().Instance.TechnicalName);
    }

    [TestMethod]
    public async Task SharedRequestFormTracksInputBeforeBlurAndRefreshRetainsInvalidValuesAndItsEditContext()
    {
        using var handler = new Handler(); using var context = Context(handler); var page = NewRunner(context);
        page.WaitForElement("[data-testid=agent-run-prompt]").Input("Input before blur"); page.Find("form .text-button").Click(); page.Find("form input[type=number]").Change("invalid");
        var form = page.FindComponent<ResourceDefinitionForm>().Instance.EditContext; Assert.IsTrue(page.FindComponent<UnsavedNavigationGuard>().Instance.IsDirty);
        await page.InvokeAsync(() => page.FindComponent<ResourceDetailsTemplate>().Instance.OnRefresh.InvokeAsync());
        Assert.AreSame(form, page.FindComponent<ResourceDefinitionForm>().Instance.EditContext); Assert.AreEqual("Input before blur", page.Find("[data-testid=agent-run-prompt]").GetAttribute("value")); Assert.AreEqual("invalid", page.Find("form input[type=number]").GetAttribute("value"));
        Assert.IsTrue(page.Find("[data-testid=agent-run-submit]").HasAttribute("disabled")); Assert.AreEqual(2, handler.AgentReads);
        Assert.AreEqual(ResourceLoadStatus.Ready, page.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.Status);
    }

    [TestMethod]
    public async Task NewGenerationDoesNotSilentlyReplaceAPendingRequestAndExplicitDiscardAdoptsIt()
    {
        using var handler = new Handler(); using var context = Context(handler); var page = NewRunner(context); page.WaitForElement("[data-testid=agent-run-prompt]").Input("Keep generation seven");
        var form = page.FindComponent<ResourceDefinitionForm>().Instance.EditContext; handler.Agent = handler.Agent with { Generation = 8 };
        await page.InvokeAsync(() => page.FindComponent<ResourceDetailsTemplate>().Instance.OnRefresh.InvokeAsync()); Assert.AreSame(form, page.FindComponent<ResourceDefinitionForm>().Instance.EditContext);
        StringAssert.Contains(page.Markup, "pending execution request still uses the loaded generation"); Assert.AreEqual("Keep generation seven", page.Find("[data-testid=agent-run-prompt]").GetAttribute("value"));
        page.FindAll("button").Single(value => value.TextContent.Trim() == "Discard").Click(); page.WaitForAssertion(() => Assert.IsFalse(page.FindComponent<UnsavedNavigationGuard>().Instance.IsDirty));
        Assert.AreNotSame(form, page.FindComponent<ResourceDefinitionForm>().Instance.EditContext); page.Find("[data-testid=agent-run-prompt]").Input("Execute generation eight"); page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.IsNotNull(handler.Created)); Assert.AreEqual(8, handler.Created!.Agent.Version);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Forbidden, ResourceLoadStatus.Forbidden)]
    [DataRow(HttpStatusCode.NotFound, ResourceLoadStatus.NotFound)]
    [DataRow(HttpStatusCode.ServiceUnavailable, ResourceLoadStatus.Failed)]
    public async Task RefreshUsesCommonStatesRetainsRecoverableDraftsAndClearsPrivateReadLoss(HttpStatusCode status, ResourceLoadStatus expected)
    {
        using var handler = new Handler(); using var context = Context(handler); var page = NewRunner(context); page.WaitForElement("[data-testid=agent-run-prompt]").Input("Private draft");
        handler.AgentLoader = _ => Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(new { title = "public_fixture_failure" }) });
        await page.InvokeAsync(() => page.FindComponent<ResourceDetailsTemplate>().Instance.OnRefresh.InvokeAsync()); Assert.AreEqual(expected, page.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.Status);
        if (status == HttpStatusCode.ServiceUnavailable) { Assert.AreEqual("Private draft", page.Find("[data-testid=agent-run-prompt]").GetAttribute("value")); Assert.IsTrue(page.FindComponent<UnsavedNavigationGuard>().Instance.IsDirty); }
        else { Assert.IsEmpty(page.FindAll("[data-testid=agent-run-prompt]")); Assert.IsFalse(page.FindComponent<UnsavedNavigationGuard>().Instance.IsDirty); }
    }

    [TestMethod]
    public async Task AReplacementAgentUidClearsTheOperationalViewAndAnInitialReadFailureCanRetry()
    {
        using var handler = new Handler(); handler.AgentLoader = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = JsonContent.Create(new { title = "public_fixture_failure" }) });
        using var context = Context(handler); var page = NewRunner(context); page.WaitForAssertion(() => Assert.AreEqual(ResourceLoadStatus.Failed, page.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.Status));
        handler.AgentLoader = null; await page.InvokeAsync(() => page.FindComponent<ResourceDetailsTemplate>().Instance.OnRetry.InvokeAsync()); page.WaitForElement("[data-testid=agent-run-prompt]").Input("Pending");
        handler.Agent = handler.Agent with { Uid = Guid.NewGuid() }; await page.InvokeAsync(() => page.FindComponent<ResourceDetailsTemplate>().Instance.OnRefresh.InvokeAsync());
        Assert.AreEqual(ResourceLoadStatus.NotFound, page.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.Status); Assert.IsEmpty(page.FindAll("[data-testid=agent-run-prompt]"));
    }

    [TestMethod]
    public void IndependentExecutionPermissionRemainsUsableForAManagedInheritedDefinitionWithoutWritePermission()
    {
        using var handler = new Handler(); handler.Agent = handler.Agent with { Governance = ResourceGovernance.Core("fixture") }; using var context = Context(handler, canWrite: false, canExecute: true); var page = NewRunner(context);
        page.WaitForElement("[data-testid=agent-run-prompt]").Input("Authorized execution"); Assert.IsFalse(page.Find("[data-testid=agent-run-submit]").HasAttribute("disabled")); Assert.IsNull(page.FindComponent<ResourceDetailsTemplate>().Instance.DefinitionReadOnlyReason);
        page.Find("form").Submit(); page.WaitForAssertion(() => Assert.IsNotNull(handler.Created)); Assert.AreEqual(0, handler.Prepares);
    }

    [TestMethod]
    public void LosingEventReadAccessClearsTheLiveRunAndPrivatePendingRequest()
    {
        using var handler = new Handler { DenyObservation = true }; using var context = Context(handler); var page = NewRunner(context); page.WaitForElement("[data-testid=agent-run-prompt]").Input("Private live request");
        page.Find("form").Submit(); page.WaitForAssertion(() => Assert.AreEqual(ResourceLoadStatus.Forbidden, page.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.Status));
        Assert.IsEmpty(page.FindAll("[data-testid=agent-run-details], [data-testid=agent-run-prompt]")); Assert.IsFalse(page.FindComponent<UnsavedNavigationGuard>().Instance.IsDirty); Assert.DoesNotContain("Private live request", page.Markup);
    }

    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;
    private static readonly ResourceScopeRef Execution = ResourceScopeRef.Workspace(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
    private static IRenderedComponent<AgentRunner> NewRunner(BunitContext context) => context.Render<AgentRunner>(p => p.Add(value => value.Name, "runner"));
    private static void Select(BunitContext context, string path) { var navigation = context.Services.GetRequiredService<NavigationManager>(); navigation.NavigateTo(navigation.Uri.Split('#')[0] + "#" + path); }
    private static BunitContext Context(Handler handler, bool canWrite = true, NavigationContext? navigationContext = null, bool? canExecute = null)
    {
        var context = new BunitContext().WithCollectionPresentation(); context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var module = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js"); module.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(handler) { BaseAddress = new("http://localhost/") };
        if (navigationContext is not null) context.Services.AddSingleton<IConsoleNavigationContext>(navigationContext);
        context.Services.AddSingleton<IAgentRunnerManagementClient>(new ManagementApiClient(http));
        var runtime = new RuntimeApiClient(http);
        context.Services.AddSingleton<IAgentRunnerRuntimeClient>(runtime);
        if (handler.Placement is not null) context.Services.AddSingleton<IRuntimeApiClient>(runtime);
        context.Services.AddSingleton<IAgentsModelClient>(new AgentsModelApiClient(http));
        context.Services.AddSingleton<IConsoleContextProvider>(new ContextProvider(canWrite, canExecute ?? canWrite)); context.Services.AddScoped<ConsoleContextState>();
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/agents/runner/run?namespace=team&scopeRef=" + Uri.EscapeDataString(Owner.Value) + "#run");
        return context;
    }
    private sealed class NavigationContext : IConsoleNavigationContext
    {
        public string? ScopeRef { get; set; }
        public string AddToUri(string uri) => ScopeRef is null ? uri : QueryHelpers.AddQueryString(uri, "context", ScopeRef);
    }
    private sealed class ContextProvider(bool canWrite, bool canExecute) : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new ConsoleContextSnapshot(Guid.NewGuid(), "Fixture actor", Guid.NewGuid(), "fixture", "Fixture tenant", Execution.TargetId!.Value, "fixture", "Fixture workspace",
            new HashSet<string>(new[] { "resources/read", "runs/read" }.Concat(canWrite ? ["resources/write"] : []).Concat(canExecute ? ["runs/execute"] : [])), []));
    }
    private sealed class Handler : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        public AgentResource Agent { get; set; } = new()
        {
            Uid = Guid.NewGuid(),
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "runner", Namespace = new("team") },
            ScopeRef = Owner,
            Generation = 7,
            Definition = new() { DisplayName = "Fixture Agent", Description = "Current definition", Instructions = "Respond deterministically", ModelProfile = new("current-profile", Owner), RuntimeProfile = new("maf-builtin", Owner) }
        };
        public RuntimeRunState RecordedState { get; set; } = RuntimeRunState.Succeeded;
        public string? RecordedResponse { get; init; } = "Recorded response";
        public DateTimeOffset? CompletedAt { get; init; }
        public RuntimeAssignmentPlacementResponse? Placement { get; init; }
        public ResourceScopeRef? RecordedLogicalScope { get; init; }
        public Agentstration.Schemas.DataContractFailure? ContractFailure { get; init; }
        public RuntimeRun Stored
        {
            get
            {
                var run = Run("recorded", new("runner", 2) { Namespace = new("team"), ScopeRef = Owner, ResourceUid = Agent.Uid });
                return run with
                {
                    Scope = run.Scope with { LogicalScopeRef = RecordedLogicalScope },
                    Status = run.Status with { State = RecordedState, Response = RecordedResponse, ContractFailure = ContractFailure, CompletedAt = CompletedAt }
                };
            }
        }
        public CreateRuntimeRunRequest? Created { get; private set; }
        public bool DenyObservation { get; init; }
        public IReadOnlyList<RuntimeRunEvent> Events { get; init; } = [];
        public int AgentReads { get; private set; }
        public int RunReads { get; private set; }
        public int Prepares { get; private set; }
        public string? ModelOwner { get; private set; }
        public string? ReadinessOwner { get; private set; }
        public Func<string, Task<HttpResponseMessage>>? AgentLoader { get; set; }
        public HttpResponseMessage Reply<T>(T value) { var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value, options: Json) }; response.Headers.ETag = new("\"fixture-etag\""); return response; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath; var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            if (path.EndsWith("/model", StringComparison.Ordinal)) { ModelOwner = query["scopeRef"].ToString(); return Reply(new AgentModelResponse(new(new("current-profile", "current-profile")), new(null, new("current-model"), new(new(), new())), "ready", [])); }
            if (path.EndsWith("/readiness", StringComparison.Ordinal)) { ReadinessOwner = query["scopeRef"].ToString(); return Reply(new AgentRuntimeReadinessResponse("runner", 7, true, "Ready", null, null, null)); }
            if (path.EndsWith("/prepare", StringComparison.Ordinal)) { Prepares++; return Reply(new PrepareAgentRuntimeResponse("runner", 7, "deployment", "revision", "Ready")); }
            if (path.EndsWith("/events", StringComparison.Ordinal) && DenyObservation) return new(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { title = "event_read_denied" }) };
            if (path.EndsWith("/events", StringComparison.Ordinal)) return new(HttpStatusCode.OK)
            {
                Content = new StringContent(string.Concat(Events.Select(item => $"data: {JsonSerializer.Serialize(item, Json)}\n\n")),
                    System.Text.Encoding.UTF8, "text/event-stream")
            };
            if (path == "/api/runtime/runs" && request.Method == HttpMethod.Post) { Created = await request.Content!.ReadFromJsonAsync<CreateRuntimeRunRequest>(Json, cancellationToken); var created = Run("created", Created!.Agent); return Reply(DenyObservation ? created with { Status = created.Status with { State = RuntimeRunState.Running } } : created); }
            if (path == "/api/runtime/runs") return Reply(new RuntimeRunPageResponse([Stored]));
            if (path == "/api/runtime/runs/recorded/cancel" && request.Method == HttpMethod.Post)
            {
                RecordedState = RuntimeRunState.Cancelled;
                return Reply(Stored);
            }
            if (path == "/api/runtime/placements/RuntimeRun/recorded" && Placement is not null) return Reply(Placement);
            if (path == "/api/runtime/runs/recorded") { RunReads++; return Reply(Stored); }
            if (path.Contains("/agents/", StringComparison.Ordinal)) { AgentReads++; var name = path.Split('/').Last(); return AgentLoader is not null ? await AgentLoader(name) : Reply(Agent with { Metadata = Agent.Metadata with { Name = name } }); }
            throw new InvalidOperationException("Unexpected fixture request: " + request.Method + " " + request.RequestUri);
        }
        private static RuntimeRun Run(string id, RuntimeAgentReference reference) => new()
        {
            Id = id,
            Name = id,
            WorkspaceId = new(Execution.TargetId!.Value),
            Scope = RuntimeRunScope.Workspace(Guid.NewGuid(), new(Execution.TargetId.Value), Guid.NewGuid()),
            Properties = new() { Agent = reference, Input = new() { Messages = [new(RuntimeMessageRole.User, "Recorded request")] }, Execution = new(), Origin = RuntimeRunOrigin.Console, Initiator = "Fixture actor" },
            Status = new() { State = RuntimeRunState.Succeeded, CreatedAt = DateTimeOffset.UnixEpoch, Response = "Recorded response", ModelProfile = "recorded-profile", ModelProvider = "recorded-provider", ResolvedModel = "recorded-model", InputTokens = 35, OutputTokens = 11, TotalTokens = 46 }
        };
    }
}
