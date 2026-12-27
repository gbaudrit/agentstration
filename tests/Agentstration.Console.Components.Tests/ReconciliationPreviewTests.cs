using System.Net;
using Agentstration.Reconciliation.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Systems.Contracts;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ReconciliationPreviewTests
{
    [TestMethod]
    [DataRow("en-US", "Definition", "Recorded generation")]
    [DataRow("fr-FR", "Définition", "Génération enregistrée")]
    public void BothSelectorsDistinguishTheDefinitionFromItsRecordedGeneration(string culture, string definition, string recorded)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var context = new BunitContext();
        var uid = Guid.NewGuid();
        var profile = new SystemGraphIdentity(uid, ResourceScopeRef.Instance, ResourceNamespace.Default, "ModelProfile", "reasoning-default");
        var definitionId = SystemGraphIds.Definition(uid);
        var generationId = SystemGraphIds.Generation(uid, 1);
        Register(context, new Ports
        {
            Candidates =
            [
                new(definitionId, profile, "definition", new(1)),
                new(generationId, profile, "recorded-generation", new(1))
            ]
        });

        var page = context.Render<Agentstration.Web.Components.Pages.SystemReconciliation>();
        page.WaitForElement("select");
        var selectors = page.FindAll("select");
        Assert.HasCount(2, selectors);
        foreach (var selector in selectors)
        {
            Assert.AreEqual($"{definition} 1 · ModelProfile · /instance · default/reasoning-default",
                selector.QuerySelector($"option[value='{definitionId}']")?.TextContent);
            Assert.AreEqual($"{recorded} 1 · ModelProfile · /instance · default/reasoning-default",
                selector.QuerySelector($"option[value='{generationId}']")?.TextContent);
        }
    }

    [TestMethod]
    [DataRow("en-US", "Reconciliation preview", "Inspect affected consumers", "Build review", "Revalidate review")]
    [DataRow("fr-FR", "Prévisualisation de réconciliation", "Examiner les consommateurs concernés", "Préparer la revue", "Revalider la revue")]
    public async Task ReviewIsExplicitLocalizedAndClearedAfterAStaleRevalidation(string culture, string title, string inspect, string build, string revalidate)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var context = new BunitContext();
        var ports = new Ports(); Register(context, ports);
        var page = context.Render<Agentstration.Web.Components.Pages.SystemReconciliation>();
        page.WaitForElement("select");
        Assert.Contains(title, page.Markup);
        await page.FindAll("select")[0].ChangeAsync("old");
        await page.FindAll("select")[1].ChangeAsync("current");
        await page.FindAll("button").Single(button => button.TextContent == inspect).ClickAsync();
        page.WaitForElement("input[type=checkbox]");
        Assert.IsNull(ports.Request);
        await page.Find("input[type=checkbox]").ChangeAsync(true);
        await page.FindAll("button").Single(button => button.TextContent == build).ClickAsync();
        page.WaitForElement("[data-testid=reconciliation-review]");
        Assert.IsNotNull(ports.Request);
        CollectionAssert.AreEqual(new[] { "agent-v1" }, ports.Request.Consumers.ToArray());
        Assert.AreEqual("old", ports.Request.From);
        Assert.AreEqual("current", ports.Request.To);
        Assert.HasCount(1, page.FindAll("[data-testid=reconciliation-review] button"), "A read-only review exposes no execution control.");
        ports.RejectRevalidation = true;
        await page.FindAll("button").Single(button => button.TextContent == revalidate).ClickAsync();
        page.WaitForAssertion(() => Assert.IsEmpty(page.FindAll("[data-testid=reconciliation-review]")));
        Assert.DoesNotContain("private-error-detail", page.Markup);
    }

    [TestMethod]
    public async Task ChangingVersionWhilePreviewIsPendingDiscardsTheOldResponse()
    {
        using var context = new BunitContext();
        var ports = new Ports { IncludeFlow = true, Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) }; Register(context, ports);
        var page = context.Render<Agentstration.Web.Components.Pages.SystemReconciliation>();
        page.WaitForElement("select");
        await page.FindAll("select")[0].ChangeAsync("old");
        await page.FindAll("select")[1].ChangeAsync("current");
        await page.Find("button[type=submit]").ClickAsync();
        page.WaitForElement("input[type=checkbox]");
        await page.FindAll("input[type=checkbox]")[1].ChangeAsync(true);
        var click = page.Find(".button-primary").ClickAsync();
        page.WaitForAssertion(() => Assert.IsNotNull(ports.Request));
        await page.Find(".recon-consumer input[maxlength]").ChangeAsync("2.0.0");
        ports.Pending.SetResult(ports.Review);
        await click;
        Assert.IsEmpty(page.FindAll("[data-testid=reconciliation-review]"));
    }

    [TestMethod]
    [DataRow("en-US", "Confirm execution", "Execution completed")]
    [DataRow("fr-FR", "Confirmer l’exécution", "Exécution terminée")]
    public async Task ReviewedPlanRequiresLocalizedConfirmationAndRetriesWithTheSameOperation(string culture, string confirm, string completed)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var ports = new Ports { IncludeFlow = true, Executable = true, CanWrite = true, LoseFirstResponse = true };
        var page = await ReviewCohortAsync(context, ports);

        await page.Find("[data-testid=reconciliation-execute]").ClickAsync();
        var button = page.WaitForElement("[data-testid=reconciliation-confirmation-confirm]");
        Assert.AreEqual(confirm, button.TextContent);
        Assert.IsEmpty(ports.Submissions);
        await button.ClickAsync();

        var first = ports.Submissions.Single();
        Assert.AreNotEqual(Guid.Empty, first.OperationId);
        var submittedDigest = first.ExpectedDigest;
        Assert.AreEqual(ports.Review.Digest, submittedDigest);
        CollectionAssert.AreEqual(new[] { "agent-v1", "flow-v1" }, first.Review.Consumers.ToArray());
        Assert.AreEqual("2.0.0", first.Review.TargetVersions!["flow-v1"]);
        Assert.Contains(first.OperationId.ToString("D"), context.Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Contains(first.OperationId.ToString("D"), page.Find("[data-testid=reconciliation-operation-link]").GetAttribute("href")!);
        await page.Find("[data-testid=reconciliation-retry]").ClickAsync();
        Assert.HasCount(2, ports.Submissions);
        Assert.AreEqual(first, ports.Submissions[1]);
        var outcomes = page.WaitForElement("[data-testid=reconciliation-outcomes]");
        Assert.Contains(completed, outcomes.TextContent);
        Assert.Contains("agent-r2", outcomes.TextContent);
        Assert.Contains("2.0.0", outcomes.TextContent);
        Assert.DoesNotContain("private-error-detail", page.Markup);
    }

    [TestMethod]
    public void ReopenedReceiptUsesOnlyReturnedNamesForItsActionIds()
    {
        using var context = new BunitContext();
        Register(context, new Ports
        {
            ConsumerNames = new Dictionary<string, string>
            {
                ["agent-v1"] = "projects/assistant",
                ["flow-v1"] = "projects/reports",
                ["unrelated"] = "other/unrelated"
            }
        });
        var id = Guid.NewGuid();
        context.Services.GetRequiredService<NavigationManager>().NavigateTo($"/system-explorer/reconciliation?operation={id:D}");
        var page = context.Render<Agentstration.Web.Components.Pages.SystemReconciliation>();
        var outcomes = page.WaitForElement("[data-testid=reconciliation-outcomes]");
        CollectionAssert.AreEqual(new[] { "projects/assistant", "projects/reports" },
            outcomes.QuerySelectorAll("ol strong").Select(element => element.TextContent).ToArray());
        Assert.DoesNotContain("unrelated", outcomes.TextContent);
        Assert.IsEmpty(page.FindAll("[data-testid=reconciliation-review]"));
    }

    [TestMethod]
    [DataRow("en-US", "The reviewed evidence changed.", "Inspect the affected consumers again")]
    [DataRow("fr-FR", "Les preuves examinées ont changé.", "Examinez à nouveau les consommateurs concernés")]
    public async Task RejectedReviewRemovesTheProposedOperationAndAllowsFreshInspection(string culture, string changed, string guidance)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var ports = new Ports { IncludeFlow = true, Executable = true, CanWrite = true, RejectStale = true };
        var page = await ReviewCohortAsync(context, ports);
        await page.Find("[data-testid=reconciliation-execute]").ClickAsync();
        await page.WaitForElement("[data-testid=reconciliation-confirmation-confirm]").ClickAsync();

        var navigation = context.Services.GetRequiredService<NavigationManager>();
        Assert.DoesNotContain("operation=", navigation.Uri);
        Assert.DoesNotContain(ports.Submissions.Single().OperationId.ToString("D"), navigation.Uri);
        Assert.IsEmpty(page.FindAll("[data-testid=reconciliation-outcomes],[data-testid=reconciliation-review]"));
        var alert = page.Find("[role=alert]");
        Assert.Contains(changed, alert.TextContent);
        Assert.Contains(guidance, alert.TextContent);
        Assert.DoesNotContain("private-error-detail", page.Markup);

        await page.Find("button[type=submit]").ClickAsync();
        Assert.IsEmpty(page.FindAll("[role=alert]"));
        await page.Find(".recon-consumer input[type=checkbox]").ChangeAsync(true);
        await page.Find(".button-primary").ClickAsync();
        page.WaitForElement("[data-testid=reconciliation-review]");
        Assert.IsEmpty(page.FindAll("[data-testid=reconciliation-outcomes]"));
        Assert.HasCount(1, ports.Submissions);
    }

    [TestMethod]
    [DataRow("en-US", "Execution in progress", "Execution completed")]
    [DataRow("fr-FR", "Exécution en cours", "Exécution terminée")]
    public async Task ConfirmationDescribesTheConsequencesAndTransfersFocusToTheUpdatingResult(string culture, string running, string completed)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var ports = new Ports { IncludeFlow = true, Executable = true, CanWrite = true, PendingExecution = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var page = await ReviewCohortAsync(context, ports);
        await page.Find("[data-testid=reconciliation-execute]").ClickAsync();
        var dialog = page.WaitForElement("dialog[role=alertdialog]");
        Assert.AreEqual(dialog.QuerySelector("p")!.TextContent, page.Find($"#{dialog.GetAttribute("aria-describedby")}").TextContent);
        await page.Find("[data-testid=reconciliation-confirmation] .button-secondary").ClickAsync();
        Assert.IsEmpty(ports.Submissions);
        await page.Find("[data-testid=reconciliation-execute]").ClickAsync();
        var confirm = page.WaitForElement("[data-testid=reconciliation-confirmation-confirm]").ClickAsync();
        var status = page.WaitForElement("[data-testid=reconciliation-outcomes] [role=status]");
        Assert.AreEqual(running, status.TextContent.Trim());
        var heading = page.Find("[data-testid=reconciliation-outcomes] h2");
        Assert.AreEqual("-1", heading.GetAttribute("tabindex"));
        Assert.AreEqual(status.Id, heading.GetAttribute("aria-describedby"));
        Assert.AreEqual("polite", status.GetAttribute("aria-live"));
        Assert.AreEqual("true", status.GetAttribute("aria-atomic"));
        Assert.AreEqual(1, context.JSInterop.Invocations.Count(call => call.Identifier == "Blazor._internal.domWrapper.focus"));

        ports.PendingExecution.SetResult(new(ports.Submissions.Single().OperationId, "completed", []));
        await confirm;
        Assert.AreEqual(completed, page.Find($"#{status.Id}[role=status]").TextContent.Trim());
    }

    [TestMethod]
    public async Task PendingConfirmationAllowsRefreshThenCancellationOfTheAdmittedOperation()
    {
        using var currentCulture = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var ports = new Ports
        {
            IncludeFlow = true,
            Executable = true,
            CanWrite = true,
            PendingExecution = new(TaskCreationOptions.RunContinuationsAsynchronously),
            MissingOperation = true
        };
        var page = await ReviewCohortAsync(context, ports);
        await page.Find("[data-testid=reconciliation-execute]").ClickAsync();
        var confirmation = page.WaitForElement("[data-testid=reconciliation-confirmation-confirm]").ClickAsync();
        var refresh = page.WaitForElement("[data-testid=reconciliation-refresh]");
        Assert.IsFalse(refresh.HasAttribute("disabled"));
        await refresh.ClickAsync();
        var id = ports.Submissions.Single().OperationId;
        Assert.AreEqual(id, ports.ReadOperation);
        Assert.IsEmpty(page.FindAll("[role=alert],[data-testid=reconciliation-cancel]"));
        Assert.Contains("Execution in progress", page.Find("[data-testid=reconciliation-outcomes] [role=status]").TextContent);

        ports.MissingOperation = false;
        await page.Find("[data-testid=reconciliation-refresh]").ClickAsync();
        await page.WaitForElement("[data-testid=reconciliation-cancel]").ClickAsync();
        Assert.AreEqual(id, ports.CancelledOperation);
        Assert.IsFalse(confirmation.IsCompleted);
        ports.PendingExecution.SetResult(new(id, "running", []));
        await confirmation;
        Assert.Contains("Cancellation requested", page.Find("[data-testid=reconciliation-outcomes] [role=status]").TextContent);
        Assert.IsEmpty(page.FindAll("[data-testid=reconciliation-cancel]"));
        Assert.Contains(id.ToString("D"), context.Services.GetRequiredService<NavigationManager>().Uri);
        Assert.HasCount(1, ports.Submissions);

        ports.ReadStatus = "retry-required";
        await page.Find("[data-testid=reconciliation-refresh]").ClickAsync();
        Assert.Contains("Resume the same operation", page.Find("[data-testid=reconciliation-outcomes] [role=status]").TextContent);
        Assert.IsNotNull(page.Find("[data-testid=reconciliation-retry]"));
    }

    [TestMethod]
    public async Task RejectedConfirmationDiscardsAnEarlierReadAndAllowsAFreshRead()
    {
        using var currentCulture = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var ports = new Ports
        {
            IncludeFlow = true,
            Executable = true,
            CanWrite = true,
            PendingExecution = new(TaskCreationOptions.RunContinuationsAsynchronously),
            PendingRead = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var page = await ReviewCohortAsync(context, ports);
        await page.Find("[data-testid=reconciliation-execute]").ClickAsync();
        var confirmation = page.WaitForElement("[data-testid=reconciliation-confirmation-confirm]").ClickAsync();
        var read = page.WaitForElement("[data-testid=reconciliation-refresh]").ClickAsync();
        var id = ports.Submissions.Single().OperationId;
        Assert.AreEqual(id, ports.ReadOperation);
        ports.PendingExecution.SetException(new AgentstrationApiException("private-error-detail", "correlation", HttpStatusCode.Forbidden));
        await confirmation;
        ports.PendingRead.SetResult(new(id, "completed", [new("obsolete-consumer", "adopt", "published")]));
        await read;

        Assert.Contains("unavailable", page.Find("[role=alert]").TextContent);
        Assert.DoesNotContain("obsolete-consumer", page.Markup);
        Assert.DoesNotContain("private-error-detail", page.Markup);
        Assert.IsEmpty(page.FindAll("[data-testid=reconciliation-review]"));
        ports.PendingRead = null;
        await page.Find("[data-testid=reconciliation-refresh]").ClickAsync();
        Assert.IsEmpty(page.FindAll("[role=alert]"));
        Assert.Contains("agent-r2", page.Find("[data-testid=reconciliation-outcomes]").TextContent);
        Assert.AreEqual(id, ports.ReadOperation);
    }

    [TestMethod]
    public void ReopeningAForbiddenReceiptLeavesTheComparisonAvailable()
    {
        using var context = new BunitContext();
        var ports = new Ports { PendingRead = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        ports.PendingRead.SetException(new AgentstrationApiException("private-error-detail", "correlation", HttpStatusCode.Forbidden));
        Register(context, ports);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo($"/system-explorer/reconciliation?operation={Guid.NewGuid():D}");
        var page = context.Render<Agentstration.Web.Components.Pages.SystemReconciliation>();
        page.WaitForElement("[role=alert]");
        Assert.HasCount(2, page.FindAll("select"));
        Assert.DoesNotContain("private-error-detail", page.Markup);
    }

    [TestMethod]
    public async Task ForbiddenReceiptReadDropsTheDisplayedActionsAndTheirReview()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var ports = new Ports { IncludeFlow = true, Executable = true, CanWrite = true, StartRunning = true };
        var page = await ReviewCohortAsync(context, ports);
        await page.Find("[data-testid=reconciliation-execute]").ClickAsync();
        await page.WaitForElement("[data-testid=reconciliation-confirmation-confirm]").ClickAsync();
        Assert.Contains("agent-r2", page.Find("[data-testid=reconciliation-outcomes]").TextContent);
        ports.PendingRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ports.PendingRead.SetException(new AgentstrationApiException("private-error-detail", "correlation", HttpStatusCode.Forbidden));
        await page.Find("[data-testid=reconciliation-refresh]").ClickAsync();

        Assert.IsEmpty(page.FindAll("[data-testid=reconciliation-review],.recon-consumer,[data-testid=reconciliation-cancel],[data-testid=reconciliation-retry]"));
        Assert.DoesNotContain("agent-r2", page.Markup);
        Assert.DoesNotContain("private-error-detail", page.Markup);
        Assert.IsNotNull(page.Find("[role=alert]"));
        Assert.Contains(ports.Submissions.Single().OperationId.ToString("D"), context.Services.GetRequiredService<NavigationManager>().Uri);
    }

    [TestMethod]
    public async Task AcceptedOperationCanCancelRemainingActionsAndResumeItsRecordedResult()
    {
        using var currentCulture = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var ports = new Ports { IncludeFlow = true, Executable = true, CanWrite = true, StartRunning = true };
        var page = await ReviewCohortAsync(context, ports);
        await page.Find("[data-testid=reconciliation-execute]").ClickAsync();
        await page.WaitForElement("[data-testid=reconciliation-confirmation-confirm]").ClickAsync();

        await page.WaitForElement("[data-testid=reconciliation-cancel]").ClickAsync();
        var id = ports.Submissions.Single().OperationId;
        Assert.AreEqual(id, ports.CancelledOperation);
        Assert.IsEmpty(page.FindAll("[data-testid=reconciliation-cancel]"));
        await page.Find("[data-testid=reconciliation-retry]").ClickAsync();
        Assert.AreEqual(id, ports.ResumedOperation);
        Assert.HasCount(1, ports.Submissions);
        var outcomes = page.WaitForElement("[data-testid=reconciliation-outcomes]");
        Assert.Contains("Canceled", outcomes.TextContent);
        Assert.Contains("agent-r2", outcomes.TextContent);
    }

    [TestMethod]
    public async Task ExecutablePreviewForAReaderExposesNoConfirmation()
    {
        using var context = new BunitContext();
        var ports = new Ports { IncludeFlow = true, Executable = true };
        var page = await ReviewCohortAsync(context, ports);
        Assert.IsEmpty(page.FindAll("[data-testid=reconciliation-execute]"));
        Assert.IsEmpty(ports.Submissions);
    }

    [TestMethod]
    [DataRow("en-US", "ToolSet", "Publish the new ToolSet version with the reviewed relay.")]
    [DataRow("fr-FR", "ToolSet", "Publier la nouvelle version du ToolSet avec le relais vérifié.")]
    [DataRow("en-US", "ToolDefinition", "Publish the new relay version for the reviewed source Tool generation.")]
    [DataRow("fr-FR", "ToolDefinition", "Publier la nouvelle version du relais pour la génération vérifiée du Tool source.")]
    [DataRow("en-US", "AgentRevision", "Publish the prepared Agent revision with the reviewed ToolSet version.")]
    [DataRow("fr-FR", "AgentRevision", "Publier la révision préparée de l’Agent avec la version vérifiée du ToolSet.")]
    public async Task ConfirmationNamesTheSelectedPublicationAndSubmitsTheReview(string culture, string kind, string message)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var ports = new Ports { PublicationKind = kind, Executable = true, CanWrite = true };
        Register(context, ports);
        var page = context.Render<Agentstration.Web.Components.Pages.SystemReconciliation>();
        page.WaitForElement("select");
        await page.FindAll("select")[0].ChangeAsync("old");
        await page.FindAll("select")[1].ChangeAsync("current");
        await page.Find("button[type=submit]").ClickAsync();
        await page.Find(".recon-consumer input[type=checkbox]").ChangeAsync(true);
        if (kind == "AgentRevision") Assert.IsEmpty(page.FindAll(".recon-consumer input[maxlength]"));
        else await page.Find(".recon-consumer input[maxlength]").ChangeAsync("2.0.0");
        await page.Find(".button-primary").ClickAsync();

        await page.WaitForElement("[data-testid=reconciliation-execute]").ClickAsync();
        var confirm = page.WaitForElement("[data-testid=reconciliation-confirmation-confirm]");
        Assert.Contains(message, page.Find("[data-testid=reconciliation-confirmation]").TextContent);
        Assert.IsEmpty(ports.Submissions);
        await confirm.ClickAsync();

        var request = ports.Submissions.Single().Review;
        Assert.AreEqual("source-v1", request.Consumers.Single());
        if (kind == "AgentRevision") Assert.IsEmpty(request.TargetVersions!);
        else Assert.AreEqual("2.0.0", request.TargetVersions!.Single().Value);
    }

    [TestMethod]
    [DataRow("en-US", "To also publish a Direct Flow", "Prepared Agent generation", "Proposed new publication version",
        "then publish the selected Direct Flow version", "If Flow publication fails, the new Agent revision remains published.")]
    [DataRow("fr-FR", "Pour publier aussi un Flow Direct", "Génération préparée de l’Agent", "Version proposée pour la nouvelle publication",
        "puis publier la version choisie du Flow Direct", "Si la publication du Flow échoue, la révision de l’Agent reste publiée.")]
    public async Task PreparedAgentAndDirectFlowRequireSeparateSelectionAndOneExplicitConfirmation(
        string culture, string help, string generation, string version, string confirmFlow, string partial)
    {
        using var currentCulture = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var ports = new Ports { PublicationKind = "AgentRevision", IncludeFlow = true, Executable = true, CanWrite = true };
        var page = await ReviewCohortAsync(context, ports);

        Assert.Contains(help, page.Find(".recon-consumer").ParentElement!.TextContent);
        var steps = page.FindAll("[data-testid=reconciliation-review] ol > li");
        Assert.HasCount(2, steps);
        Assert.Contains("AgentRevision", steps[0].TextContent);
        Assert.Contains($"{generation} 2", steps[0].TextContent);
        Assert.Contains("Flow", steps[1].TextContent);
        Assert.Contains($"{version} 2.0.0", steps[1].TextContent);
        await page.Find("[data-testid=reconciliation-execute]").ClickAsync();
        var dialog = page.WaitForElement("[data-testid=reconciliation-confirmation]");
        Assert.Contains("ToolSet", dialog.TextContent);
        Assert.Contains(confirmFlow, dialog.TextContent);
        Assert.Contains(partial, dialog.TextContent);
        Assert.DoesNotContain("Model Profile", dialog.TextContent);
        Assert.IsEmpty(ports.Submissions);
        await page.Find("[data-testid=reconciliation-confirmation-confirm]").ClickAsync();

        var execution = ports.Submissions.Single();
        var submittedDigest = execution.ExpectedDigest;
        Assert.AreEqual(ports.Review.Digest, submittedDigest);
        Assert.AreSame(ports.Request, execution.Review);
        CollectionAssert.AreEqual(new[] { "agent-v1", "flow-v1" }, execution.Review.Consumers.ToArray());
        Assert.AreEqual(new KeyValuePair<string, string>("flow-v1", "2.0.0"), execution.Review.TargetVersions!.Single());
        var actions = page.FindAll("[data-testid=reconciliation-outcomes] ol > li");
        Assert.HasCount(2, actions);
        Assert.AreEqual("2", actions[0].QuerySelector("code")?.TextContent);
        Assert.AreEqual("2.0.0", actions[1].QuerySelector("code")?.TextContent);
    }

    private static async Task<IRenderedComponent<Agentstration.Web.Components.Pages.SystemReconciliation>> ReviewCohortAsync(BunitContext context, Ports ports)
    {
        Register(context, ports);
        var page = context.Render<Agentstration.Web.Components.Pages.SystemReconciliation>();
        page.WaitForElement("select");
        await page.FindAll("select")[0].ChangeAsync("old");
        await page.FindAll("select")[1].ChangeAsync("current");
        await page.Find("button[type=submit]").ClickAsync();
        var choices = page.FindAll(".recon-consumer input[type=checkbox]");
        Assert.HasCount(2, choices);
        Assert.IsTrue(choices.All(choice => !choice.HasAttribute("checked")));
        await choices[0].ChangeAsync(true);
        Assert.IsEmpty(page.FindAll(".recon-consumer input[maxlength]"));
        await page.FindAll(".recon-consumer input[type=checkbox]")[1].ChangeAsync(true);
        Assert.HasCount(1, page.FindAll(".recon-consumer input[maxlength]"));
        await page.Find(".recon-consumer input[maxlength]").ChangeAsync("2.0.0");
        await page.Find(".button-primary").ClickAsync();
        page.WaitForElement("[data-testid=reconciliation-review]");
        return page;
    }

    private static void Register(BunitContext context, Ports ports)
    {
        context.Services.AddLocalization(o => o.ResourcesPath = "Resources");
        context.Services.AddSingleton<ISystemExplorerClient>(ports);
        context.Services.AddSingleton<IReconciliationClient>(ports);
        context.Services.AddSingleton<IConsoleContextProvider>(ports);
        context.Services.AddSingleton<IConsoleNavigationContext>(ports);
    }
    private sealed class Ports : ISystemExplorerClient, IReconciliationClient, IConsoleContextProvider, IConsoleNavigationContext
    {
        private readonly ResourceScopeRef owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        public IReadOnlyList<SystemGraphNode>? Candidates { get; init; }
        public ReconciliationPreviewRequest? Request { get; private set; }
        public IReadOnlyDictionary<string, string>? ConsumerNames { get; init; }
        public string ReadStatus { get; set; } = "running";
        public TaskCompletionSource<ReconciliationExecutionResult?>? PendingRead { get; set; }
        public bool MissingOperation { get; set; }
        public Guid? ReadOperation { get; private set; }
        public bool RejectStale { get; init; }
        public TaskCompletionSource<ReconciliationExecutionResult>? PendingExecution { get; init; }
        public bool RejectRevalidation { get; set; }
        public TaskCompletionSource<ReconciliationPreview>? Pending { get; set; }
        public bool IncludeFlow { get; init; }
        public string? PublicationKind { get; init; }
        public bool Executable { get; init; }
        public bool CanWrite { get; init; }
        public bool LoseFirstResponse { get; init; }
        public bool StartRunning { get; init; }
        public List<ReconciliationExecutionRequest> Submissions { get; } = [];
        public Guid? CancelledOperation { get; private set; }
        public Guid? ResumedOperation { get; private set; }
        public string? ScopeRef => owner.Value;
        public string AddToUri(string uri) => uri;
        private SystemGraphNode Node(string id, string kind) => new(id, new(Guid.NewGuid(), owner, ResourceNamespace.Default, kind, id), "publication", new(1, Publication: "1"));
        private string Assessment => PublicationKind switch
        {
            "ToolSet" => "different-identities",
            "AgentRevision" => "publication-compatibility-unknown",
            _ => "generation-drift"
        };
        private string RootKind => PublicationKind switch { "AgentRevision" => "ToolSet", null => "ModelProfile", _ => "Tool" };
        private string PublicationAction => PublicationKind == "AgentRevision" ? "adopt" : "publish";
        private string SuccessorVersion => PublicationKind == "AgentRevision" ? "2" : "2.0.0";
        private string ReadyReason => PublicationKind switch
        {
            "ToolSet" => "tool-set-publication-reviewed",
            "AgentRevision" => "agent-tool-set-adoption-reviewed",
            _ => "tool-relay-publication-reviewed"
        };
        public ReconciliationPreview Review => new("digest", DateTimeOffset.UnixEpoch, Assessment, [], [],
            PublicationKind is { } kind && !IncludeFlow ? [new("source-v1", Node("source-v1", kind).Identity, PublicationAction,
                "ready", ReadyReason, SuccessorVersion, [], [])]
            : Executable
                ? [new("agent-v1", Node("agent-v1", "AgentRevision").Identity, "adopt", "ready",
                    PublicationKind == "AgentRevision" ? ReadyReason : "profile-adoption-reviewed",
                    PublicationKind == "AgentRevision" ? SuccessorVersion : null, [], []),
                    new("flow-v1", Node("flow-v1", "Flow").Identity, "publish", "ready", "flow-publication-reviewed", "2.0.0", [], [])]
                : [new("agent-v1", Node("agent-v1", "AgentRevision").Identity, "adopt", "blocked", "agent-adoption-policy-unavailable", null, [], [])],
            Executable ? ["partial-coverage"] : ["partial-coverage", "execution-not-available"], Executable, false);
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new ConsoleContextSnapshot(
            Guid.NewGuid(), "Operator", owner.Value, ConsoleContextKind.Workspace, Guid.NewGuid(), "tenant", "Tenant", Guid.NewGuid(), "workspace", "Workspace",
            CanWrite ? new HashSet<string> { "resources/read", "resources/write" } : new HashSet<string> { "resources/read" }, [], []));
        public Task<SystemGraphPage> ReadAsync(ResourceScopeRef context, ResourceNamespace ns, string? root, string? cursor, CancellationToken ct) =>
            Task.FromResult(new SystemGraphPage(Candidates ?? [Node("old", RootKind), Node("current", RootKind)],
                [], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null));
        public Task<SystemGraphChangeResult> CompareAsync(ResourceScopeRef context, ResourceNamespace ns, string from, string to, CancellationToken ct)
        {
            var agent = Node("agent-v1", "AgentRevision");
            var result = new SystemGraphImpactResult(PublicationKind is { } kind && !IncludeFlow ? [Node("source-v1", kind)] : IncludeFlow ? [agent, Node("flow-v1", "Flow")] : [agent],
                [], "snapshot", DateTimeOffset.UnixEpoch, false, false, false, ["partial"]);
            return Task.FromResult(new SystemGraphChangeResult(Assessment, result, result));
        }
        public Task<ReconciliationPreview> PreviewAsync(ResourceScopeRef context, ReconciliationPreviewRequest request, CancellationToken ct)
        { Request = request; return Pending?.Task ?? Task.FromResult(Review); }
        public Task<ReconciliationPreview> RevalidateAsync(ResourceScopeRef context, ReconciliationRevalidationRequest request, CancellationToken ct) =>
            RejectRevalidation ? Task.FromException<ReconciliationPreview>(new AgentstrationApiException("private-error-detail", "correlation", HttpStatusCode.Conflict)) : Task.FromResult(Review);

        public Task<ReconciliationExecutionResult> ExecuteAsync(ResourceScopeRef context, ReconciliationExecutionRequest request, CancellationToken ct)
        {
            Submissions.Add(request);
            if (RejectStale)
                return Task.FromException<ReconciliationExecutionResult>(new AgentstrationApiException("private-error-detail", "correlation",
                    HttpStatusCode.Conflict, "reconciliation_review_stale"));
            if (PendingExecution is not null) return PendingExecution.Task;
            if (LoseFirstResponse && Submissions.Count == 1)
                return Task.FromException<ReconciliationExecutionResult>(new HttpRequestException("private-error-detail"));
            if (PublicationKind is not null && !IncludeFlow)
                return Task.FromResult(new ReconciliationExecutionResult(request.OperationId, "completed",
                    [new("source-v1", PublicationAction, "published", Publication: SuccessorVersion)]));
            return Task.FromResult(StartRunning
                ? Result(request.OperationId, "running", "running") : Result(request.OperationId, "completed", "published", "2.0.0"));
        }

        public Task<ReconciliationExecutionResult?> GetExecutionAsync(ResourceScopeRef context, Guid operationId, CancellationToken ct)
        {
            ReadOperation = operationId;
            return PendingRead?.Task ?? Task.FromResult<ReconciliationExecutionResult?>(MissingOperation ? null
                : Result(operationId, ReadStatus, ReadStatus) with { ConsumerNames = ConsumerNames });
        }

        public Task<ReconciliationExecutionResult?> ResumeExecutionAsync(ResourceScopeRef context, Guid operationId, CancellationToken ct)
        {
            ResumedOperation = operationId;
            return Task.FromResult<ReconciliationExecutionResult?>(Result(operationId, "cancelled", "cancelled"));
        }

        public Task<ReconciliationExecutionResult?> CancelExecutionAsync(ResourceScopeRef context, Guid operationId, CancellationToken ct)
        {
            CancelledOperation = operationId;
            return Task.FromResult<ReconciliationExecutionResult?>(Result(operationId, "cancelling", "running"));
        }

        private ReconciliationExecutionResult Result(Guid id, string status, string flowStatus, string? flowPublication = null) => new(id, status,
            [new("agent-v1", "adopt", "published", Publication: PublicationKind == "AgentRevision" ? SuccessorVersion : "agent-r2"),
                new("flow-v1", "publish", flowStatus, Publication: flowPublication)]);

        public Task<IReadOnlyList<SystemView>> ListAsync(ResourceScopeRef context, ResourceScopeRef ownerScope, ResourceNamespace ns, CancellationToken ct) => throw new AssertFailedException();
        public Task<SystemView> CreateAsync(ResourceScopeRef context, CreateSystemRequest value, CancellationToken ct) => throw new AssertFailedException();
        public Task<SystemView> RenameAsync(ResourceScopeRef context, SystemView value, string displayName, CancellationToken ct) => throw new AssertFailedException();
        public Task<SystemView> AddMemberAsync(ResourceScopeRef context, SystemView value, SystemMember member, CancellationToken ct) => throw new AssertFailedException();
        public Task<SystemView> RemoveMemberAsync(ResourceScopeRef context, SystemView value, Guid uid, CancellationToken ct) => throw new AssertFailedException();
        public Task DeleteAsync(ResourceScopeRef context, SystemView value, CancellationToken ct) => throw new AssertFailedException();
    }
}
