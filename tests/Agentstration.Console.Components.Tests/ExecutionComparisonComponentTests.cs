using System.Globalization;
using System.Net;
using Agentstration.Api.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ExecutionComparisonComponentTests
{
    [TestMethod]
    [DataRow("en-US", "Partial", "Not measured", "Failed", "No calls", "Execution")]
    [DataRow("fr-FR", "Partiel", "Non mesuré", "Échec", "Aucun appel", "Exécution")]
    public void RendersMixedSelectionWithLocalizedCoverageAndRecalculatesTheReference(string cultureName, string partial,
        string unavailable, string failed, string noCalls, string defaultTitle)
    {
        using var culture = new CultureScope(cultureName);
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var client = new ComparisonClient();
        var selection = Configure(context, provider, client);
        var scope = provider.Snapshot.SelectedScopeRef;
        selection.Add(Option("AgentRun", scope, "agent-one"));
        selection.Add(Option("FlowRun", scope, "flow-one"));
        selection.Add(Option("AgentRun", scope, "agent-two"));

        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(3, cut.FindAll("thead th a"));
            Assert.IsTrue(cut.FindAll(".comparison-heading-title").All(title => title.TextContent == defaultTitle));
            Assert.AreEqual("/runs/agent-one?scopeRef=" + Uri.EscapeDataString(scope), cut.FindAll("thead th a")[0].GetAttribute("href"));
            Assert.AreEqual("/flow-runs/flow-one?scopeRef=" + Uri.EscapeDataString(scope), cut.FindAll("thead th a")[1].GetAttribute("href"));
            StringAssert.Contains(cut.Find("tbody").TextContent, partial);
            Assert.IsTrue(cut.FindAll("td span[title]").Any(cell => cell.GetAttribute("title") == unavailable && cell.TextContent == "0"));
            Assert.IsTrue(cut.FindAll("tbody").Any(body => body.TextContent.Contains(failed, StringComparison.Ordinal)));
            Assert.HasCount(3, cut.FindAll("thead .comparison-remove"));
            Assert.IsTrue(cut.FindAll("td").Any(cell => cell.TextContent.Trim() == noCalls));
        });
        Assert.AreEqual(0, client.Last?.BaselineIndex);
        cut.FindAll("thead th")[2].QuerySelector("[data-testid=execution-comparison-set-baseline]")!.Click();
        cut.WaitForAssertion(() => Assert.AreEqual(1, client.Last?.BaselineIndex));

        cut.FindAll(".comparison-remove")[1].Click();
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll("thead th a")));
        Assert.AreEqual(0, client.Last?.BaselineIndex);

        client.Denied = true;
        cut.FindAll("thead th")[2].QuerySelector("[data-testid=execution-comparison-set-baseline]")!.Click();
        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(0, cut.FindAll("table tbody"));
            Assert.HasCount(2, cut.FindAll("thead .comparison-remove"));
            Assert.HasCount(1, cut.FindAll("[role=alert]"));
        });
    }

    [TestMethod]
    public void ExpandsToolRowsWithSharesAndAnExplicitMissingCell()
    {
        using var culture = new CultureScope("en-US");
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var selection = Configure(context, provider, new ComparisonClient());
        var scope = provider.Snapshot.SelectedScopeRef;
        selection.Add(Option("AgentRun", scope, "agent-one"));
        selection.Add(Option("FlowRun", scope, "flow-one"));

        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() => Assert.IsNotNull(cut.Find(".comparison-tool-toggle")));
        Assert.AreEqual("false", cut.Find(".comparison-tool-toggle").GetAttribute("aria-expanded"));
        Assert.HasCount(0, cut.FindAll(".comparison-tool-row"));
        cut.Find(".comparison-tool-toggle").Click();
        var row = cut.Find(".comparison-tool-row");
        StringAssert.Contains(row.QuerySelector("th span")!.TextContent, "Search");
        Assert.AreEqual("search", row.QuerySelector("th code")!.TextContent);
        StringAssert.Contains(row.TextContent, "8 tokens");
        StringAssert.Contains(row.TextContent, "47.1%");
        StringAssert.Contains(row.QuerySelector(".comparison-tool-absent")!.TextContent, "Not observed");
        StringAssert.Contains(row.QuerySelector("details ol")!.TextContent, "Tool response estimate: 5 tokens");
        StringAssert.Contains(row.QuerySelector("details ol")!.TextContent, "includes responses from multiple Tools");
        cut.Find(".comparison-tool-toggle").Click();
        Assert.HasCount(0, cut.FindAll(".comparison-tool-row"));
    }

    [TestMethod]
    public void EditsAndClearsALabelInTheColumnWithoutChangingTheRun()
    {
        using var culture = new CultureScope("fr-FR");
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var client = new ComparisonClient();
        var selection = Configure(context, provider, client);
        var scope = provider.Snapshot.SelectedScopeRef;
        selection.Add(Option("AgentRun", scope, "agent-run-e744539f68") with { Name = "agent-one" });
        selection.Add(Option("FlowRun", scope, "flow-run-513ba3660c") with { Name = "flow-one", Version = "2.0.0" });
        context.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true);
        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() => Assert.IsNotNull(client.Last));
        var query = client.Last;

        Assert.AreEqual("Exécution", cut.Find(".comparison-heading-title").TextContent);
        CollectionAssert.AreEqual(new[] { "A", "B" }, cut.FindAll(".comparison-marker").Select(marker => marker.TextContent).ToArray());
        var edit = cut.Find(".comparison-label-action");
        Assert.AreEqual("Ajouter un libellé", edit.GetAttribute("aria-label"));
        Assert.AreEqual("", edit.TextContent.Trim());
        Assert.IsNotNull(edit.QuerySelector("svg"));
        AssertIdentity();

        edit.Click();
        Assert.IsNull(cut.Find("thead [data-series='0']").QuerySelector(".comparison-heading-title"));
        Assert.AreEqual("Exécution", cut.Find(".comparison-label-editor input").GetAttribute("placeholder"));
        AssertIdentity();

        cut.Find(".comparison-label-editor input").Input("  RSS direct  ");
        cut.Find(".comparison-label-editor").Submit();
        Assert.AreEqual("RSS direct", cut.Find(".comparison-heading-title").TextContent);
        Assert.AreEqual("/runs/agent-run-e744539f68?scopeRef=" + Uri.EscapeDataString(scope),
            cut.Find(".comparison-heading-title").GetAttribute("href"));
        Assert.AreEqual("Modifier le libellé", cut.Find(".comparison-label-action").GetAttribute("aria-label"));

        cut.Find(".comparison-label-action").Click();
        cut.Find(".comparison-label-editor input").Input("Annulé");
        cut.Find(".comparison-label-editor [type=button]").Click();
        Assert.AreEqual("RSS direct", cut.Find(".comparison-heading-title").TextContent);

        cut.Find(".comparison-label-action").Click();
        cut.Find(".comparison-label-editor input").Input("");
        cut.Find(".comparison-label-editor").Submit();
        Assert.AreEqual("Exécution", cut.Find(".comparison-heading-title").TextContent);
        AssertIdentity();
        Assert.AreSame(query, client.Last);
        Assert.AreEqual(selection.Runs[0].Reference, selection.Baseline);

        void AssertIdentity()
        {
            var headers = cut.FindAll("thead [data-series]");
            CollectionAssert.AreEqual(new[] { "agent-one", "flow-one" },
                headers.Select(header => header.QuerySelector(".comparison-heading-definition")!.TextContent).ToArray());
            CollectionAssert.AreEqual(new[] { "v. 1.0", "v. 2.0.0" },
                headers.Select(header => header.QuerySelector(".comparison-heading-version")!.TextContent).ToArray());
            var shortIds = new[] { "e744539f68", "513ba3660c" };
            for (var index = 0; index < headers.Count; index++)
            {
                var removeLabel = headers[index].QuerySelector(".comparison-remove")!.GetAttribute("aria-label");
                Assert.IsNotNull(removeLabel);
                Assert.DoesNotContain(shortIds[index], removeLabel);
                Assert.DoesNotContain(shortIds[index], headers[index].TextContent);
            }
        }
    }

    [TestMethod]
    public void ShowsAnAbsoluteIncreaseWithoutAPercentageWhenTheBaselineIsZero()
    {
        using var culture = new CultureScope("fr-FR");
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var client = new ComparisonClient { ZeroBaseline = true };
        var selection = Configure(context, provider, client);
        var scope = provider.Snapshot.SelectedScopeRef;
        selection.Add(Option("AgentRun", scope, "agent-one"));
        selection.Add(Option("FlowRun", scope, "flow-one"));

        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() =>
        {
            var cells = cut.FindAll(".comparison-total td");
            Assert.HasCount(2, cells);
            Assert.AreEqual("0", cells[0].TextContent.Trim());
            var delta = cells[1].QuerySelector(".comparison-delta")!;
            Assert.DoesNotContain("%", delta.TextContent);
            Assert.DoesNotContain("∞", delta.TextContent);
            StringAssert.Contains(delta.TextContent, "+1");
            StringAssert.Contains(delta.GetAttribute("title"), "La référence vaut zéro");
        });
        StringAssert.Contains(cut.Find("tbody tr .comparison-delta").TextContent, "0");
    }

    [TestMethod]
    public async Task SelectionEnforcesLimitAndClearsWhenTheConsoleChangesScope()
    {
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var client = new ComparisonClient();
        var selection = Configure(context, provider, client);
        var scope = provider.Snapshot.SelectedScopeRef;
        var first = Option("AgentRun", scope, "same-id");
        Assert.IsTrue(selection.Add(first));
        Assert.IsFalse(selection.Add(first));
        Assert.IsTrue(selection.Add(Option("FlowRun", scope, "same-id")));
        foreach (var index in Enumerable.Range(2, 6))
            Assert.IsTrue(selection.Add(Option("AgentRun", scope, $"run-{index}")));
        Assert.IsFalse(selection.Add(Option("AgentRun", scope, "one-too-many")));

        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() => Assert.HasCount(8, cut.FindAll("thead th a")));
        provider.Snapshot = provider.Snapshot with { SelectedScopeRef = "/workspaces/77777777-7777-7777-7777-777777777777" };
        await cut.InvokeAsync(() => context.Services.GetRequiredService<ConsoleContextState>().LoadAsync(default));
        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(0, cut.FindAll("table"));
            Assert.HasCount(0, selection.Runs);
        });
        Assert.IsFalse(selection.Add(first));
    }

    private static ExecutionComparisonSelection Configure(BunitContext context, ComparisonContext provider, ComparisonClient client)
    {
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton(new ConsoleContextState(provider));
        context.Services.AddSingleton<IConsoleNavigationContext>(new NavigationContext());
        context.Services.AddSingleton<IExecutionComparisonApiClient>(client);
        var mock = new MockApiClient(TimeProvider.System);
        context.Services.AddSingleton<IRuntimeApiClient>(mock);
        context.Services.AddSingleton<IFlowApiClient>(mock);
        var selection = new ExecutionComparisonSelection();
        selection.SetContext(provider.Snapshot);
        context.Services.AddSingleton(selection);
        return selection;
    }

    private static ComparisonRunOption Option(string kind, string scope, string id) =>
        new(new(kind, scope, id), id, "1.0", DateTimeOffset.UnixEpoch);

    private sealed class ComparisonContext : IConsoleContextProvider
    {
        public ConsoleContextSnapshot Snapshot { get; set; } = new(Guid.NewGuid(), "User", Guid.NewGuid(), "dev", "Development",
            Guid.Parse("22222222-2222-2222-2222-222222222222"), "default", "Default", new HashSet<string> { AuthorizationPermissions.RunsRead }, []);

        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(Snapshot);
    }

    private sealed class NavigationContext : IConsoleNavigationContext
    {
        public string? ScopeRef => null;
        public string AddToUri(string uri) => uri;
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo previous = CultureInfo.CurrentCulture;
        private readonly CultureInfo previousUi = CultureInfo.CurrentUICulture;

        public CultureScope(string name)
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
            CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture;
        }

        public void Dispose()
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }

    private sealed class ComparisonClient : IExecutionComparisonApiClient
    {
        public ExecutionComparisonRequest? Last { get; private set; }
        public bool Denied { get; set; }
        public bool ZeroBaseline { get; set; }

        public Task<ExecutionComparison> CompareAsync(ExecutionComparisonRequest request, CancellationToken token)
        {
            Last = request;
            if (Denied) throw new AgentstrationApiException("missing", "comparison-fixture", HttpStatusCode.NotFound);
            return Task.FromResult(new ExecutionComparison("agentstration.io/v1", request.BaselineIndex!.Value,
                request.Runs.Select((reference, index) => Row(reference!, ZeroBaseline, index == request.BaselineIndex)).ToArray(), []));
        }

        private static ComparedExecution Row(ExecutionComparisonReference reference, bool zeroBaseline, bool baseline)
        {
            var tokens = new ExecutionComparisonTokens(new(12, "Partial", ["ModelCalls"], 1), new(null, "Unavailable", [], 0),
                new(17, "Complete", ["ModelCalls"], 1), 1, "Complete");
            var tools = reference.Kind == "AgentRun"
                ? new ComparedTools(1, 1, "Partial", 5, 1)
                {
                    Tools = new(1, [new("search", null, "Search", 1, 8,
                        new(1, [new("succeeded", 5, new(7, 1, 8), true)])) { TechnicalId = "search" }])
                }
                : new ComparedTools(0, 0, "Unavailable", null, 0);
            ExecutionComparisonDeltas? deltas = null;
            if (zeroBaseline)
            {
                tokens = tokens with
                {
                    Input = tokens.Input with { Value = 0, Coverage = "Complete" },
                    ProviderTotal = tokens.ProviderTotal with { Value = baseline ? 0 : 1000 }
                };
                if (!baseline)
                {
                    var unchanged = new ExecutionMetricDelta(0, null, "zero_baseline");
                    var increase = new ExecutionMetricDelta(1000, null, "zero_baseline");
                    var usage = new ComparedUsageDeltas(unchanged, unchanged, increase, unchanged, "same_observed", "unverified");
                    deltas = new(usage, usage, usage, unchanged, unchanged, unchanged);
                }
            }

            return new(reference, "", new(reference.RunId, "1.0", "default", null, null, null, null, null), "Failed",
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0,
                tokens, tokens, "Final", new(tokens, "Complete", false, false, false, []),
                tools, false, false, false,
                new(true, new(0, []), new(0, []), new(0, []), new(0, [])), deltas);
        }
    }
}
