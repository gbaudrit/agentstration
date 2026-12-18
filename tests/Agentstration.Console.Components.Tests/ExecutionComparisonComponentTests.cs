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
    [DataRow("en-US", "Partial", "Unavailable", "Failed")]
    [DataRow("fr-FR", "Partiel", "Indisponible", "Échec")]
    public void RendersMixedSelectionWithLocalizedCoverageAndRecalculatesTheReference(string cultureName, string partial,
        string unavailable, string failed)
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
            Assert.AreEqual("/runs/agent-one?scopeRef=" + Uri.EscapeDataString(scope), cut.FindAll("thead th a")[0].GetAttribute("href"));
            Assert.AreEqual("/flow-runs/flow-one?scopeRef=" + Uri.EscapeDataString(scope), cut.FindAll("thead th a")[1].GetAttribute("href"));
            StringAssert.Contains(cut.Find("tbody").TextContent, partial);
            StringAssert.Contains(cut.Find("tbody").TextContent, unavailable);
            StringAssert.Contains(cut.Find("tbody").TextContent, failed);
        });
        Assert.AreEqual(0, client.Last?.BaselineIndex);
        cut.Find("[data-testid=execution-comparison-baseline]").Change("1");
        cut.WaitForAssertion(() => Assert.AreEqual(1, client.Last?.BaselineIndex));

        cut.FindAll(".comparison-remove")[1].Click();
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll("thead th a")));
        Assert.AreEqual(0, client.Last?.BaselineIndex);

        client.Denied = true;
        cut.Find("[data-testid=execution-comparison-baseline]").Change("1");
        cut.WaitForAssertion(() =>
        {
            Assert.HasCount(0, cut.FindAll("table"));
            Assert.HasCount(1, cut.FindAll("[role=alert]"));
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

        public Task<ExecutionComparison> CompareAsync(ExecutionComparisonRequest request, CancellationToken token)
        {
            Last = request;
            if (Denied) throw new AgentstrationApiException("missing", "comparison-fixture", HttpStatusCode.NotFound);
            return Task.FromResult(new ExecutionComparison("agentstration.io/v1", request.BaselineIndex!.Value,
                request.Runs.Select(reference => Row(reference!)).ToArray(), []));
        }

        private static ComparedExecution Row(ExecutionComparisonReference reference)
        {
            var tokens = new ExecutionComparisonTokens(new(12, "Partial", ["ModelCalls"], 1), new(null, "Unavailable", [], 0),
                new(17, "Complete", ["ModelCalls"], 1), 1, "Complete");
            return new(reference, "", new(reference.RunId, "1.0", "default", null, null, null, null, null), "Failed",
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0,
                tokens, tokens, "Final", new(tokens, "Complete", false, false, false, []),
                new(0, 0, "Unavailable", null, 0), false, false, false,
                new(true, new(0, []), new(0, []), new(0, []), new(0, [])), null);
        }
    }
}
