using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed partial class ExecutionComparisonComponentTests
{
    [TestMethod]
    public async Task LinkClientCarriesTheLogicalScopeAndCombinedQuery()
    {
        var query = new ExecutionLinkQuery(new("FlowRun", "/instance", "nantes"), 2, 10, "child", "read-alertes", "ChildFlow");
        using var handler = new LinkHandler(query);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        var page = await new ExecutionComparisonApiClient(http).QueryLinksAsync(query, default);
        Assert.AreEqual(2, page.Page);
        Assert.AreEqual(82, page.Total);
        Assert.AreEqual(21, page.FilteredTotal);
        Assert.IsTrue(page.HasMore);
    }

    private sealed class LinkHandler(ExecutionLinkQuery expected) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("/api/execution-comparisons/links/query", request.RequestUri!.AbsolutePath);
            Assert.AreEqual(expected.Run.ScopeRef, request.Headers.GetValues(ConsoleContextHeaders.Name).Single());
            Assert.AreEqual(expected, await request.Content!.ReadFromJsonAsync<ExecutionLinkQuery>(cancellationToken));
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new ExecutionLinkPage("agentstration.io/v1", 2, 10, true, false, 82, 21, ["read-alertes"], []))
            };
        }
    }

    [TestMethod]
    public void RetriesTheSameLinkQueryAndDistinguishesIncompleteEvidenceFromAnEmptyPath()
    {
        using var culture = new CultureScope("en-US");
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var client = new ComparisonClient { IncompleteLinks = true };
        var selection = Configure(context, provider, client);
        var scope = provider.Snapshot.SelectedScopeRef;
        selection.Add(Option("FlowRun", scope, "one"));
        selection.Add(Option("FlowRun", scope, "two"));
        client.LinkHandler = (query, _) => client.LinkQueries.Count switch
        {
            1 => Task.FromException<ExecutionLinkPage>(new HttpRequestException()),
            2 => Task.FromResult(new ExecutionLinkPage("agentstration.io/v1", query.Page, query.PageSize, false, true, 0, 0, [], [])),
            _ => Task.FromResult(new ExecutionLinkPage("agentstration.io/v1", query.Page, query.PageSize, false, false, 0, 0, [], []))
        };
        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".run-toggle")));
        cut.Find(".expand-all").Click();
        cut.Find(".path-toggle").Click();
        cut.Find(".execution-links [role=alert] button").Click();
        Assert.AreEqual(client.LinkQueries[0], client.LinkQueries[1]);
        StringAssert.Contains(cut.Find(".link-warning").TextContent, "Incomplete evidence");
        Assert.DoesNotContain("No verified execution links", cut.Find(".execution-links").TextContent);
        cut.FindAll(".path-toggle")[1].Click();
        StringAssert.Contains(cut.FindAll(".execution-links")[1].TextContent, "No verified execution links");
        Assert.HasCount(1, cut.FindAll(".link-warning"));
    }

    [TestMethod]
    [DataRow("en-US", "Verified links", "1 result")]
    [DataRow("fr-FR", "Liens vérifiés", "1 résultat")]
    public void ShowsLinkCountAndResetOnlyWhenFilteringShortLists(string locale, string label, string count)
    {
        using var culture = new CultureScope(locale);
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var client = new ComparisonClient { DetailedFlows = true };
        var selection = Configure(context, provider, client);
        var scope = provider.Snapshot.SelectedScopeRef;
        selection.Add(Option("FlowRun", scope, "single"));
        selection.Add(Option("FlowRun", scope, "parallel"));
        client.LinkHandler = (query, _) =>
        {
            var child = query.Run with { RunId = "child" };
            var metric = new ComparedTokenMetric(0, "Complete", [], 0);
            var first = new ComparedDependency(query.Run, child, "ChildFlow", new(metric, metric, metric, 0, "Complete"));
            var second = first with { Parent = child, Child = child with { RunId = "nested" }, Kind = "ToolFlow" };
            var filtered = query.Kind is not null;
            return Task.FromResult(new ExecutionLinkPage("agentstration.io/v1", query.Page, query.PageSize, false, false,
                2, filtered ? 1 : 2, [], filtered ? [first] : [first, second]));
        };

        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".path-toggle")));
        cut.Find(".expand-all").Click();
        cut.Find(".path-toggle").Click();
        Assert.AreEqual(label, cut.Find(".link-filters[role=group]").GetAttribute("aria-label"));
        Assert.IsEmpty(cut.FindAll(".execution-links h4, .link-filter-actions, .collection-pager"));
        cut.FindAll(".link-filters select")[1].Change("ChildFlow");
        Assert.AreEqual(count, cut.Find(".link-filter-actions [role=status]").TextContent);
        cut.Find(".reset-links").Click();
        Assert.IsEmpty(cut.FindAll(".link-filter-actions"));
        Assert.HasCount(2, cut.FindAll(".link-group tbody tr"));
    }

    [TestMethod]
    [DataRow("en-US", "Parent Flow step")]
    [DataRow("fr-FR", "Étape du Flow parent")]
    public void ExpandsRunsIndependentlyAndPagesOnlyTheSelectedVerifiedLinks(string locale, string stepTitle)
    {
        using var culture = new CultureScope(locale);
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var client = new ComparisonClient { IncompleteLinks = true };
        var selection = Configure(context, provider, client);
        var scope = provider.Snapshot.SelectedScopeRef;
        foreach (var id in new[] { "one", "two", "three" })
            selection.Add(Option("FlowRun", scope, id) with { Name = "nantes" });

        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() => Assert.HasCount(3, cut.FindAll(".series-body[hidden]")));
        var original = client.Last;
        var usage = cut.Find(".comparison-total").TextContent;
        client.LinkHandler = (query, _) =>
        {
            var run = query.Run;
            if (query.Kind == "ToolFlow")
                return Task.FromResult(new ExecutionLinkPage("agentstration.io/v1", 1, query.PageSize, false, false,
                    82, 0, ["read-actualites", "read-alertes"], []));
            var step = query.ParentStep ?? "read-actualites";
            var child = run with { RunId = $"child-{step}-{query.Page}" };
            var counts = new ComparedTokenMetric(0, "Complete", [], 0);
            var item = new ComparedDependency(run, child, "ChildFlow", new(counts, counts, counts, 0, "Complete")) { ParentStep = step };
            var nested = item with { Parent = child, Child = child with { RunId = "nested-child" }, ParentStep = "classify" };
            return Task.FromResult(new ExecutionLinkPage("agentstration.io/v1", query.Page, query.PageSize, true, false,
                82, 23, ["read-actualites", "read-alertes"], query.ParentStep is null ? [item, nested] : [item]));
        };
        cut.FindAll(".run-toggle")[0].Click();
        cut.FindAll(".run-toggle")[2].Click();
        Assert.HasCount(2, cut.FindAll(".run-toggle[aria-expanded=true]"));
        Assert.IsNotNull(cut.FindAll(".comparison-series")[1].QuerySelector(".series-body[hidden]"));
        Assert.IsEmpty(client.LinkQueries);
        cut.Find(".collapse-all").Click();
        Assert.HasCount(3, cut.FindAll(".series-body[hidden]"));
        cut.FindAll(".run-toggle")[1].Click();
        cut.FindAll(".path-toggle")[1].Click();
        Assert.AreEqual("two", client.LinkQueries.Single().Run.RunId);
        Assert.HasCount(1, cut.FindAll(".link-group thead"));
        Assert.HasCount(5, cut.FindAll(".link-group thead th"));
        Assert.HasCount(2, cut.FindAll(".link-group tbody tr"));
        Assert.AreEqual("child-read-actualites-1", cut.Find(".link-group tbody tr:last-child td:first-child a").TextContent);
        Assert.AreEqual("nested-child", cut.Find(".link-group tbody tr:last-child th a").TextContent);
        StringAssert.Contains(cut.Find(".link-group thead").TextContent, stepTitle);
        Assert.IsNotNull(cut.Find(".link-group .data-grid-wrap[tabindex='0']"));
        Assert.IsEmpty(cut.FindAll(".collection-view-switch"));
        cut.Find(".collection-pager button:last-child").Click();
        Assert.AreEqual(2, client.LinkQueries[^1].Page);
        cut.Find(".link-filters select").Change("read-alertes");
        Assert.AreEqual(1, client.LinkQueries[^1].Page);
        Assert.HasCount(4, cut.FindAll(".link-group thead th"));
        Assert.IsEmpty(cut.FindAll(".link-filter-actions [role=status]"));
        Assert.HasCount(1, cut.FindAll(".collection-pager [role=status]"));
        StringAssert.Contains(cut.Find(".link-group tbody").TextContent, "child-read-alertes-1");
        cut.FindAll(".link-filters select")[1].Change("ToolFlow");
        Assert.IsEmpty(cut.FindAll(".link-group"));
        Assert.IsNotNull(cut.Find(".execution-links > p[role=status]"));
        cut.FindAll(".link-filters select")[1].Change("ChildFlow");
        cut.Find(".collection-pager button:last-child").Click();
        Assert.AreEqual(new ExecutionLinkQuery(selection.Runs[1].Reference, 2, 5, null, "read-alertes", "ChildFlow"), client.LinkQueries[^1]);
        cut.Find(".link-filters select").Change("");
        Assert.IsNull(client.LinkQueries[^1].ParentStep);
        Assert.AreEqual("ChildFlow", client.LinkQueries[^1].Kind);
        cut.Find(".reset-links").Click();
        Assert.IsNull(client.LinkQueries[^1].Kind);
        cut.Find(".expand-all").Click();
        Assert.HasCount(3, cut.FindAll(".run-toggle[aria-expanded=true]"));
        Assert.HasCount(1, cut.FindAll(".path-toggle[aria-expanded=true]"));
        Assert.AreEqual(usage, cut.Find(".comparison-total").TextContent);
        Assert.AreSame(original, client.Last);
    }

    [TestMethod]
    [DataRow("en-US", "Partial", "Not measured", "Failed", "No model-call details available", "How to read the comparison")]
    [DataRow("fr-FR", "Partiel", "Non mesuré", "Échec", "Aucun détail d’appel au modèle disponible", "Comprendre la comparaison")]
    public void RendersMixedSelectionWithLocalizedCoverageAndRecalculatesTheReference(string cultureName, string partial,
        string unavailable, string failed, string noCalls, string guideTitle)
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
            var frame = cut.Find(".comparison-table-frame .data-grid-wrap[role=region][tabindex='0']");
            Assert.AreEqual(cut.Find("h1").TextContent.Trim(), frame.GetAttribute("aria-label"));
            Assert.HasCount(3, frame.QuerySelectorAll("thead th a"));
            CollectionAssert.AreEqual(new[] { "agent-one", "flow-one", "agent-two" },
                cut.FindAll("thead .comparison-heading-title").Select(title => title.TextContent).ToArray());
            Assert.IsFalse(cut.Find("details.comparison-guidance").HasAttribute("open"));
            StringAssert.Contains(cut.Find(".comparison-guidance summary").TextContent, guideTitle);
            StringAssert.Contains(cut.Find(".comparison-guidance summary span").TextContent, "A.");
            Assert.HasCount(1, cut.FindAll(".comparison-guidance .comparison-legend"));
            CollectionAssert.AreEqual(new[] { "A", "B", "C" },
                cut.FindAll(".comparison-series .comparison-marker").Select(marker => marker.TextContent).ToArray());
            Assert.AreEqual("/runs/agent-one?scopeRef=" + Uri.EscapeDataString(scope), cut.FindAll("thead th a")[0].GetAttribute("href"));
            Assert.AreEqual("/flow-runs/flow-one?scopeRef=" + Uri.EscapeDataString(scope), cut.FindAll("thead th a")[1].GetAttribute("href"));
            StringAssert.Contains(cut.Find("tbody").TextContent, partial);
            Assert.AreEqual(unavailable, cut.Find("tbody tr:nth-child(2) td").TextContent.Trim());
            Assert.IsEmpty(cut.FindAll(".call-chart, .call-table, .direct-breakdown, details.preparation"));
            Assert.HasCount(3, cut.FindAll(".charts figure"));
            Assert.HasCount(3, cut.FindAll("p.preparation"));
            Assert.HasCount(3, cut.FindAll(".comparison-series"));
            Assert.IsTrue(cut.FindAll("tbody").Any(body => body.TextContent.Contains(failed, StringComparison.Ordinal)));
            Assert.HasCount(3, cut.FindAll("thead .comparison-remove"));
            Assert.IsTrue(cut.FindAll("td").Any(cell => cell.TextContent.Trim() == noCalls));
        });
        Assert.AreEqual(0, client.Last?.BaselineIndex);
        cut.FindAll("thead th")[2].QuerySelector("[data-testid=execution-comparison-set-baseline]")!.Click();
        cut.WaitForAssertion(() => Assert.AreEqual(1, client.Last?.BaselineIndex));
        StringAssert.Contains(cut.Find(".comparison-guidance summary span").TextContent, "B.");

        cut.FindAll(".comparison-remove")[1].Click();
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll("thead th a")));
        Assert.AreEqual(0, client.Last?.BaselineIndex);

        client.Denied = true;
        cut.FindAll("thead th")[2].QuerySelector("[data-testid=execution-comparison-set-baseline]")!.Click();
        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(cut.FindAll("table, .comparison-series"));
            Assert.DoesNotContain("agent-one", cut.Markup);
            Assert.IsEmpty(selection.Runs);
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
        Assert.AreEqual("comparison-tool-breakdown", cut.Find(".comparison-tool-toggle").GetAttribute("aria-controls"));
        Assert.IsTrue(cut.Find("table.data-grid > tbody#comparison-tool-breakdown").HasAttribute("hidden"));
        Assert.HasCount(0, cut.FindAll(".comparison-tool-row"));
        cut.Find(".comparison-tool-toggle").Click();
        Assert.AreEqual("true", cut.Find(".comparison-tool-toggle").GetAttribute("aria-expanded"));
        Assert.IsFalse(cut.Find("#comparison-tool-breakdown").HasAttribute("hidden"));
        foreach (var selector in new[] { "tr:has(.comparison-tool-toggle)", "#comparison-tool-breakdown tr:first-child" })
        {
            var cells = cut.FindAll($"{selector} td");
            Assert.AreEqual("1", cells[0].QuerySelector(".comparison-number")!.TextContent);
            Assert.AreEqual("Partial", cells[0].QuerySelector(".comparison-quality")!.TextContent);
            Assert.AreEqual("Not measured", cells[1].TextContent.Trim());
        }
        var row = cut.Find(".comparison-tool-row");
        StringAssert.Contains(row.QuerySelector("th span")!.TextContent, "Search");
        Assert.AreEqual("search", row.QuerySelector("th code")!.TextContent);
        StringAssert.Contains(row.TextContent, "8 tokens");
        StringAssert.Contains(row.TextContent, "47.1%");
        StringAssert.Contains(row.QuerySelector(".comparison-tool-absent")!.TextContent, "Not observed");
        StringAssert.Contains(row.QuerySelector("details ol")!.TextContent, "Tool response estimate: 5 tokens");
        StringAssert.Contains(row.QuerySelector("details ol")!.TextContent, "includes responses from multiple Tools");
        cut.Find(".comparison-tool-toggle").Click();
        Assert.IsTrue(cut.Find("#comparison-tool-breakdown").HasAttribute("hidden"));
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

        Assert.AreEqual("agent-one", cut.Find(".comparison-heading-title").TextContent);
        CollectionAssert.AreEqual(new[] { "A", "B" }, cut.FindAll("thead .comparison-marker").Select(marker => marker.TextContent).ToArray());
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
        Assert.AreEqual("agent-one", cut.Find(".comparison-heading-title").TextContent);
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
    [DataRow("en-US", "+244.4%", "-1.25 s (-25%)", "Zero reference")]
    [DataRow("fr-FR", "+244,4%", "-1,25 s (-25%)", "Référence nulle")]
    public void ComparesObservedCountsWhenEitherSideIsPartial(string locale, string increase, string duration, string zero)
    {
        using var culture = new CultureScope(locale);
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var selection = Configure(context, provider, new ComparisonClient { PartialReference = true });
        var scope = provider.Snapshot.SelectedScopeRef;
        selection.Add(Option("AgentRun", scope, "memory"));
        selection.Add(Option("AgentRun", scope, "news"));

        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() => Assert.AreEqual($"+{14549:N0} ({increase})", cut.Find(".comparison-total .comparison-delta.increase").TextContent));
        Assert.IsNotNull(cut.Find(".comparison-total td:first-of-type .partial"));
        Assert.IsNull(cut.Find(".comparison-series").QuerySelector(".preparation"));
        Assert.IsNotNull(cut.FindAll(".comparison-series")[1].QuerySelector("details.preparation p"));
        Assert.IsEmpty(cut.FindAll(".comparison-table td:first-of-type .comparison-delta"));
        Assert.IsEmpty(cut.FindAll(".comparison-table tbody tr:nth-child(2) .comparison-delta"));
        Assert.AreEqual("+12", cut.Find(".comparison-table tbody tr:first-child .comparison-delta.increase").TextContent);
        StringAssert.Contains(cut.Find(".comparison-table tbody tr:first-child td:last-child").TextContent, zero);
        Assert.AreEqual("0 (0%)", cut.Find(".comparison-table tbody tr:nth-child(4) .comparison-delta.unchanged").TextContent);
        Assert.AreEqual("-1 (-50%)", cut.Find(".comparison-table tbody tr:nth-child(5) .comparison-delta.decrease").TextContent);
        Assert.AreEqual(duration, cut.Find(".comparison-duration .comparison-delta.decrease").TextContent);
        StringAssert.Contains(cut.Find(".comparison-guidance").TextContent, cut.Find(".comparison-total .comparison-delta").GetAttribute("title")!);

        cut.FindAll("[data-testid=execution-comparison-set-baseline]")[1].Click();
        cut.WaitForAssertion(() => Assert.AreEqual($"-{14549:N0} (-71%)", cut.Find(".comparison-total td:first-of-type .comparison-delta.decrease").TextContent));
        Assert.IsEmpty(cut.FindAll(".comparison-table td:last-child .comparison-delta"));
        Assert.AreEqual("-12 (-100%)", cut.Find(".comparison-table tbody tr:first-child .comparison-delta.decrease").TextContent);
        Assert.AreEqual("+1 (+100%)", cut.Find(".comparison-table tbody tr:nth-child(5) .comparison-delta.increase").TextContent);
    }

    [TestMethod]
    [DataRow("en-US", "Zero reference", "The reference is zero")]
    [DataRow("fr-FR", "Référence nulle", "La référence vaut zéro")]
    public void ShowsAnAbsoluteIncreaseWithoutAPercentageWhenTheBaselineIsZero(string locale, string reason, string explanation)
    {
        using var culture = new CultureScope(locale);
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
            StringAssert.Contains(delta.GetAttribute("title"), explanation);
            StringAssert.Contains(cells[1].TextContent, $"{delta.TextContent} {reason}");
        });
        Assert.AreEqual("0", cut.Find("tbody tr .comparison-delta").TextContent.Trim());
    }

    [TestMethod]
    public void AddingANinthRunFromHistoryAnnouncesTheLimitOnceAndAllowsRecovery()
    {
        using var culture = new CultureScope("en-US");
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        provider.Snapshot = provider.Snapshot with { SelectedScopeRef = "/instance", SelectedKind = ConsoleContextKind.Instance };
        var selection = Configure(context, provider, new ComparisonClient());
        using var handler = new PickerCatalog();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        context.Services.AddSingleton<IRuntimeApiClient>(new RuntimeApiClient(http));
        for (var index = 0; index < ExecutionComparisonRequest.MaxRuns; index++)
            Assert.IsTrue(selection.Add(Option("AgentRun", "/instance", $"selected-{index}")));

        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("/execution-comparison?addAgentRun=agent-1");
        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("You can compare up to 8 runs.", cut.Find(".comparison-notice[role=alert]").TextContent.Trim());
            Assert.IsEmpty(cut.FindAll(".comparison-note[role=status]"));
            Assert.HasCount(8, selection.Runs);
            Assert.IsTrue(cut.Find(".comparison-add").HasAttribute("disabled"));
        });

        cut.Find(".comparison-remove").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(7, selection.Runs);
            Assert.DoesNotContain("You can compare up to 8 runs.", cut.Markup);
            Assert.IsFalse(cut.Find(".comparison-add").HasAttribute("disabled"));
        });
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

    [TestMethod]
    [DataRow("en-US", "The provider total differs", "Failed", "Model calls and cumulative values", "partial")]
    [DataRow("fr-FR", "Le total rapporté", "Échec", "Appels au modèle et valeurs cumulées", "partiel")]
    public void RendersIndependentPathsAndServerCumulativeValuesForParallelFlows(string cultureName, string mismatch,
        string failure, string tableLabel, string partial)
    {
        using var culture = new CultureScope(cultureName);
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var selection = Configure(context, provider, new ComparisonClient { DetailedFlows = true });
        var scope = provider.Snapshot.SelectedScopeRef;
        selection.Add(Option("FlowRun", scope, "single"));
        selection.Add(Option("FlowRun", scope, "parallel"));

        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".run-toggle[aria-expanded=false]")));
        cut.Find(".expand-all").Click();
        cut.Find(".path-toggle").Click();
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".call-chart")));
        var series = cut.FindAll(".comparison-series");
        Assert.HasCount(1, series[0].QuerySelectorAll(".call-point"));
        Assert.HasCount(2, series[1].QuerySelectorAll(".call-point"));
        Assert.HasCount(1, series[1].QuerySelectorAll(".call-point .partial"));
        Assert.HasCount(1, series[1].QuerySelectorAll(".call-point .missing"));
        Assert.AreEqual("width: 50%", series[0].QuerySelector(".token-stack .input")!.GetAttribute("style"));
        StringAssert.Contains(series[0].QuerySelector(".mismatch")!.TextContent, mismatch);
        Assert.IsNull(series[1].QuerySelector(".mismatch"));
        Assert.AreEqual(tableLabel, series[1].QuerySelector(".call-table summary")!.TextContent);
        Assert.AreEqual("20", series[0].QuerySelector(".call-table td:last-child")!.TextContent.Trim());
        var secondPath = series[1].QuerySelector(".call-table")!;
        StringAssert.Contains(secondPath.QuerySelector("tbody tr:last-child td:last-child")!.TextContent, "15");
        StringAssert.Contains(secondPath.QuerySelector("tbody tr:last-child td:last-child")!.TextContent, partial);
        StringAssert.Contains(secondPath.TextContent, failure);
        StringAssert.Contains(secondPath.TextContent, "participant-2");
        StringAssert.Contains(secondPath.TextContent, "request-2");
        StringAssert.Contains(secondPath.TextContent, "parallel-model");
        StringAssert.Contains(series[1].QuerySelector(".direct-breakdown")!.TextContent, "parallel-step");
        Assert.DoesNotContain("parallel-step", series[0].TextContent);
        Assert.DoesNotContain("single-step", series[1].TextContent);
        Assert.IsTrue(cut.FindAll(".charts [role=img]").All(chart => !string.IsNullOrWhiteSpace(chart.GetAttribute("aria-label"))));
        Assert.IsEmpty(cut.FindAll(".comparison-notice"));
        Assert.IsTrue(cut.FindAll(".comparison-guidance li").Count >= 4);
        Assert.IsNotNull(series[0].QuerySelector(".call-chart.single"));
        Assert.IsNull(series[1].QuerySelector(".call-chart.single"));
        Assert.IsNotNull(series[1].QuerySelector(".partial-badge"));
        Assert.IsNotNull(series[1].QuerySelector(".child-tokens meter"));
        StringAssert.Contains(series[1].QuerySelector(".causal-path")!.TextContent, "nested-flow");
        Assert.AreEqual("/flow-runs/nested-flow?scopeRef=" + Uri.EscapeDataString(scope),
            secondPath.QuerySelector("tbody tr:last-child a")!.GetAttribute("href"));

        cut.FindAll(".comparison-view-group button")[0].Click();
        Assert.HasCount(1, cut.FindAll(".comparison-series")[1].QuerySelectorAll(".call-point"));
        cut.FindAll(".comparison-view-group button")[2].Click();
        Assert.IsEmpty(cut.FindAll(".call-chart"));
        Assert.HasCount(2, cut.FindAll(".comparison-series"));
    }

    [TestMethod]
    public void ComparesNantesDirectColdAndWarmStrategiesWithoutAddingToolEstimatesOrChargingReuse()
    {
        using var culture = new CultureScope("en-US");
        using var context = new BunitContext();
        var provider = new ComparisonContext();
        var selection = Configure(context, provider, new ComparisonClient { Nantes = true });
        var scope = provider.Snapshot.SelectedScopeRef;
        selection.Add(Option("AgentRun", scope, "rss-http"));
        selection.Add(Option("AgentRun", scope, "rss-query"));
        selection.Add(Option("FlowRun", scope, "rss-sequence"));
        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() => Assert.HasCount(3, cut.FindAll(".comparison-series")));

        CollectionAssert.AreEqual(new[] { "30", "30", "45" },
            cut.FindAll(".comparison-total .comparison-number").Select(number => number.TextContent.Trim()).ToArray());
        cut.Find(".expand-all").Click();
        cut.Find(".path-toggle").Click();
        var series = cut.FindAll(".comparison-series");
        Assert.IsNull(series[0].QuerySelector(".causal-path"));
        Assert.IsNull(series[1].QuerySelector(".preparation"));
        Assert.IsNotNull(series[2].QuerySelector("details.preparation p"));
        CollectionAssert.AreEqual(new[] { 2, 2, 3 }, series.Select(row => row.QuerySelectorAll(".call-point").Length).ToArray());
        StringAssert.Contains(series[1].QuerySelector(".causal-path")!.TextContent, "preparation-flow");
        StringAssert.Contains(series[2].QuerySelector(".causal-path")!.TextContent, "Earlier preparation");
        Assert.AreEqual("45", series[2].QuerySelector(".call-table tbody tr:last-child td:last-child")!.TextContent.Trim());
        cut.Find(".comparison-tool-toggle").Click();
        foreach (var selector in new[] { "tr:has(.comparison-tool-toggle)", "#comparison-tool-breakdown tr:first-child" })
        {
            Assert.HasCount(3, cut.FindAll($"{selector} .comparison-number"));
            Assert.IsEmpty(cut.FindAll($"{selector} .comparison-quality"));
        }
        StringAssert.Contains(cut.Find(".comparison-tool-row").TextContent, "Tool response estimate");
        cut.FindAll(".comparison-view-group button")[2].Click();
        Assert.IsTrue(cut.FindAll(".comparison-total .comparison-number").All(cell => cell.TextContent == "0"));
        Assert.IsEmpty(cut.FindAll(".call-chart"));
        cut.FindAll(".comparison-remove")[2].Click();
        cut.FindAll(".comparison-view-group button")[0].Click();
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".comparison-series")));
        CollectionAssert.AreEqual(new[] { "30", "30" },
            cut.FindAll(".comparison-total .comparison-number").Select(number => number.TextContent.Trim()).ToArray());
        cut.Find(".comparison-remove").Click();
        Assert.HasCount(1, cut.FindAll(".comparison-heading-title"));
        Assert.IsEmpty(cut.FindAll(".comparison-total, .comparison-series"));
        cut.Find(".comparison-toolbar-actions .button-secondary").Click();
        Assert.IsEmpty(selection.Runs);
        Assert.IsEmpty(cut.FindAll(".comparison-series"));
    }

    [TestMethod]
    public void AddsTerminalAgentAndFlowFromScopedPickerAndShowsOnlyLogicalAdministrativeScope()
    {
        using var culture = new CultureScope("en-US");
        using var context = new BunitContext().WithCollectionPresentation();
        var provider = new ComparisonContext();
        provider.Snapshot = provider.Snapshot with { SelectedScopeRef = "/instance", SelectedKind = ConsoleContextKind.Instance };
        var client = new ComparisonClient();
        var selection = Configure(context, provider, client);
        using var handler = new PickerCatalog();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        context.Services.AddSingleton<IRuntimeApiClient>(new RuntimeApiClient(http));
        context.Services.AddSingleton<IFlowApiClient>(new FlowApiClient(http));

        var grid = context.Render<RunGrid>(parameters => parameters
            .Add(component => component.AllowComparison, true)
            .Add(component => component.Runs, [handler.Flow, handler.Flow with { Id = "active", Status = FlowRunStatus.Running }]));
        Assert.AreEqual("/instance", grid.Find(".resource-owner-scope").GetAttribute("data-scope-ref"));
        var links = grid.FindAll("a[href*='addFlowRun']");
        Assert.HasCount(1, links);
        Assert.AreEqual("/execution-comparison?addFlowRun=flow-1", links[0].GetAttribute("href"));

        var cut = context.Render<ExecutionComparisonPage>();
        cut.WaitForAssertion(() => Assert.IsNotNull(cut.Find(".comparison-add")));
        cut.Find(".comparison-add").Click();
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find("option[value='agent-1']").TextContent, "Tokens not measured"));
        Assert.IsEmpty(cut.FindAll("option[value='active']"));
        cut.FindAll(".comparison-picker select")[1].Change("agent-1");
        cut.Find(".comparison-controls button").Click();
        Assert.IsNull(client.Last);
        Assert.IsTrue(cut.Find("option[value='agent-1']").HasAttribute("disabled"));

        cut.Find(".comparison-picker select").Change("FlowRun");
        cut.WaitForAssertion(() => Assert.IsNotNull(cut.Find("option[value='flow-1']")));
        Assert.IsEmpty(cut.FindAll("option[value='active'], option[value='other-scope']"));
        cut.FindAll(".comparison-picker select")[1].Change("flow-1");
        cut.Find(".comparison-controls button").Click();
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".comparison-series")));
        Assert.IsNotNull(client.Last);
        CollectionAssert.AreEqual(new[] { "agent-1", "flow-1" }, client.Last.Runs.Select(run => run!.RunId).ToArray());
        Assert.IsTrue(selection.Runs.All(option => option.Reference.ScopeRef == "/instance"));
        Assert.DoesNotContain(handler.Flow.WorkspaceId.Value.ToString(), cut.Markup);
        Assert.DoesNotContain("private-outcome", cut.Markup);
    }

    private sealed class PickerCatalog : HttpMessageHandler
    {
        public FlowRun Flow { get; } = CreateFlow();

        private static FlowRun CreateFlow()
        {
            var storage = new WorkspaceId(Guid.NewGuid());
            var flow = new FlowId("published");
            return new()
            {
                WorkspaceId = storage,
                Id = "flow-1",
                FlowId = flow,
                FlowVersion = "1.0.0",
                Status = FlowRunStatus.Cancelled,
                Scope = new(Guid.NewGuid(), storage, Guid.NewGuid()) { LogicalScopeRef = ResourceScopeRef.Instance },
                Input = JsonSerializer.SerializeToElement("private-outcome"),
                CreatedAt = DateTimeOffset.UnixEpoch,
                DefinitionSnapshot = new(ResourceScopeRef.Instance, flow, "1.0.0", null,
                    new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "reader")),
                    new Dictionary<string, string>(), DateTimeOffset.UnixEpoch)
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            StringAssert.Contains(request.RequestUri!.Query, "scopeRef=%2Finstance");
            var agent = new RuntimeRun
            {
                Id = "agent-1",
                Name = "reader",
                Scope = RuntimeRunScope.Instance(Guid.Empty),
                Properties = new() { Agent = new("reader", 1), Input = new() { Messages = [] }, Execution = new() },
                Status = new() { State = RuntimeRunState.Failed, CreatedAt = DateTimeOffset.UnixEpoch, Error = "private-outcome" }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri.AbsolutePath switch
                {
                    "/api/runtime/runs/agent-1" => JsonContent.Create(agent),
                    "/api/runtime/runs" => JsonContent.Create(new RuntimeRunPageResponse(
                        [agent, agent with { Id = "active", Status = agent.Status with { State = RuntimeRunState.Running } }], null)),
                    "/api/flowRuns" => JsonContent.Create(new FlowRunPageResponse(
                        [Flow, Flow with { Id = "active", Status = FlowRunStatus.Running },
                         Flow with { Id = "other-scope", Scope = Flow.Scope with { LogicalScopeRef = null } }], null)),
                    _ => throw new AssertFailedException("Unexpected API route.")
                }
            });
        }
    }

    private static ExecutionComparisonSelection Configure(BunitContext context, ComparisonContext provider, IExecutionComparisonApiClient client)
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
        public List<ExecutionLinkQuery> LinkQueries { get; } = [];
        public Func<ExecutionLinkQuery, CancellationToken, Task<ExecutionLinkPage>>? LinkHandler { get; set; }

        public Task<ExecutionLinkPage> QueryLinksAsync(ExecutionLinkQuery query, CancellationToken token)
        {
            LinkQueries.Add(query);
            if (LinkHandler is not null) return LinkHandler(query, token);
            var row = Row(query.Run, false, false);
            var links = (DetailedFlows ? FlowEvidence(row) : NantesEvidence(row)).Dependencies.Items;
            return Task.FromResult(new ExecutionLinkPage("agentstration.io/v1", query.Page, query.PageSize, false, false,
                links.Count, links.Count, [], links));
        }

        public ExecutionComparisonRequest? Last { get; private set; }
        public bool Denied { get; set; }
        public bool ZeroBaseline { get; set; }
        public bool IncompleteLinks { get; init; }
        public bool PartialReference { get; init; }
        public bool DetailedFlows { get; init; }
        public bool Nantes { get; init; }

        public Task<ExecutionComparison> CompareAsync(ExecutionComparisonRequest request, CancellationToken token)
        {
            Last = request;
            if (Denied) throw new AgentstrationApiException("missing", "comparison-fixture", HttpStatusCode.NotFound);
            return Task.FromResult(new ExecutionComparison("agentstration.io/v1", request.BaselineIndex!.Value,
                request.Runs.Select((reference, index) =>
                {
                    var row = Row(reference!, ZeroBaseline, index == request.BaselineIndex);
                    if (IncompleteLinks) return row with { HasIncompleteCausalEvidence = true };
                    if (PartialReference) return PartialEvidence(row, index == request.BaselineIndex);
                    return DetailedFlows ? FlowEvidence(row) : Nantes ? NantesEvidence(row) : row;
                }).ToArray(), []));
        }

        private static ExecutionComparisonTokens Usage(long? input, long? output, long? total, int calls, bool? match = true)
        {
            return new(Field(input), Field(output), Field(total), calls, "Complete") { ComponentsMatchTotal = match };
            ComparedTokenMetric Field(long? value) => value.HasValue
                ? new(value, "Complete", calls > 0 ? ["ModelCalls"] : ["NoModelCalls"], calls) : new(null, "Unavailable", [], 0);
        }

        private static ComparedModelCall Call(ExecutionComparisonReference source, string model, string step, int ordinal,
            ComparedCallTokens counts, long? cumulative, string coverage = "Complete") =>
            new(Guid.NewGuid(), model, "local", "fixed", "nantes", null, $"participant-{ordinal}", step, null, null, null,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMilliseconds(ordinal), counts.Total.HasValue, counts)
            {
                Source = source,
                CumulativeProviderTotal = cumulative,
                CumulativeCoverage = coverage,
                ReceivedToolCallIds = [$"request-{ordinal}"]
            };

        private static ComparedExecution PartialEvidence(ComparedExecution row, bool baseline)
        {
            var memory = row.Reference.RunId == "memory";
            var usage = Usage(memory ? 0 : 12, memory ? null : 8, memory ? 5954 : 20503, 2, null);
            if (memory)
                usage = usage with
                {
                    Input = usage.Input with { Coverage = "Partial" },
                    ProviderTotal = usage.ProviderTotal with { Coverage = "Partial" },
                    ModelCallCoverage = "Partial"
                };
            var partial = new ExecutionMetricDelta(null, null, "partial_coverage");
            var unavailable = new ExecutionMetricDelta(null, null, "unavailable");
            var deltas = new ComparedUsageDeltas(partial, unavailable, partial, partial, "different_observed", "unverified");
            var duration = memory ? new ExecutionMetricDelta(1250, 100m / 3, null) : new ExecutionMetricDelta(-1250, -25, null);
            return row with
            {
                Inclusive = usage,
                Preparation = new(Usage(0, 0, 0, 0) with { ProviderTotal = new(0, "Partial", [], 0) },
                    memory ? "Complete" : "Partial", false, false, false, []),
                DurationMilliseconds = memory ? 5000 : 3750,
                DirectTools = row.DirectTools with { ObservedCalls = memory ? 2 : 1, ObservedAttempts = memory ? 2 : 1 },
                Deltas = baseline ? null : new(deltas, deltas, deltas, partial, partial, duration)
            };
        }

        private static ComparedExecution FlowEvidence(ComparedExecution row)
        {
            var parallel = row.Reference.RunId == "parallel";
            var child = row.Reference with { RunId = "nested-flow" };
            var model = $"{row.Reference.RunId}-model";
            var step = $"{row.Reference.RunId}-step";
            var direct = parallel ? Usage(null, null, null, 1, null) : Usage(10, 4, 20, 1, false);
            var first = Call(row.Reference, model, step, 1,
                parallel ? new(null, null, null) : new(10, 4, 20) { ComponentsMatchTotal = false }, parallel ? null : 20,
                parallel ? "Unavailable" : "Complete");
            var nested = Call(child, model, "other-step", 2, new(11, 4, 15), 15, "Partial");
            var partial = new ComparedTokenMetric(15, "Partial", ["ModelCalls"], 1);
            var inclusive = parallel ? direct with { ProviderTotal = partial, ObservedModelCalls = 2 } : direct;
            var unknown = new ExecutionMetricDelta(null, null, "partial_coverage");
            var deltas = new ComparedUsageDeltas(unknown, unknown, unknown, unknown, "different_observed", "unverified");
            return row with
            {
                Direct = direct,
                Inclusive = inclusive,
                DirectEvidence = new(true, new(1, [new(model, "local", "fixed", direct)]), new(1, [new("nantes", null, direct)]),
                    new(1, [new(step, null, direct)]), new(1, [first])),
                InclusiveCalls = parallel ? new(2, [first, nested]) : new(1, [first]),
                Dependencies = parallel ? new(1, [new(row.Reference, child, "ToolFlow", Usage(11, 4, 15, 1))]) : new(0, []),
                Preparation = new(Usage(0, 0, 0, 0), "Complete", false, false, false, []),
                Deltas = parallel ? new(deltas, deltas, deltas, unknown, unknown, unknown) : null
            };
        }

        private static ComparedExecution NantesEvidence(ComparedExecution row)
        {
            var warm = row.Reference.RunId == "rss-sequence";
            var cold = row.Reference.RunId == "rss-query";
            var usage = warm ? Usage(33, 12, 45, 3) : Usage(22, 8, 30, 2);
            var zero = Usage(0, 0, 0, 0);
            var prep = row.Reference with { Kind = "FlowRun", RunId = "preparation-flow" };
            var calls = Enumerable.Range(1, usage.ObservedModelCalls).Select(index =>
                Call(row.Reference, "rss-fixture-v1", "read", index, new(11, 4, 15), index * 15L) with
                {
                    ProviderContribution = "fixture",
                    ModelProfile = "reasoning-default"
                }).ToArray();
            var toolName = warm || cold ? "query" : "http.get";
            var tools = new ComparedTools(1, 1, "Complete", 150, 1)
            {
                Tools = new(1, [new(toolName, null, toolName, 1, 15, new(1,
                    [new("succeeded", 150, calls[1].Tokens, false) { CallId = "request-2", FollowingModelCallId = calls[1].Id }]))])
            };
            return row with
            {
                Status = "Succeeded",
                Direct = usage,
                Inclusive = usage,
                DirectEvidence = row.DirectEvidence with
                {
                    Models = new(1, [new("rss-fixture-v1", "fixture", "reasoning-default", usage)]),
                    ModelCalls = new(calls.Length, calls)
                },
                DirectTools = tools,
                InclusiveCalls = new(calls.Length, calls),
                Dependencies = cold ? new(1, [new(row.Reference, prep, "KnowledgePreparation", zero)]) : new(0, []),
                Preparation = new(zero, "Complete", warm, false, false,
                    warm ? [new(prep, "ReusedPreparation", zero)] : [])
            };
        }

        private static ComparedExecution Row(ExecutionComparisonReference reference, bool zeroBaseline, bool baseline)
        {
            var tokens = new ExecutionComparisonTokens(new(12, "Partial", ["ModelCalls"], 1), new(null, "Unavailable", [], 0),
                new(17, "Complete", ["ModelCalls"], 1), 1, "Complete");
            var tools = reference.Kind == "AgentRun"
                ? new ComparedTools(1, 1, "Partial", 5, 1)
                {
                    Tools = new(1, [new("search", null, "Search", 1, 8,
                        new(1, [new("succeeded", 5, new(7, 1, 8), true)])) { TechnicalId = "search", InclusiveShare = 0.471m, DirectShare = 0.471m }])
                }
                : new ComparedTools(null, null, "Unavailable", null, 0);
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
