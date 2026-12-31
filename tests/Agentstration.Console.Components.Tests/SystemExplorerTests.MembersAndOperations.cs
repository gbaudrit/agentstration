using System.Threading.Channels;
using Agentstration.Resources;
using Agentstration.SystemOperations.Contracts;
using Agentstration.Systems.Contracts;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class SystemExplorerTests
{
    [TestMethod]
    [DataRow("en-US", false)]
    [DataRow("en-US", true)]
    [DataRow("fr-FR", false)]
    [DataRow("fr-FR", true)]
    public async Task SystemMembershipKeepsScopeNamespaceAndUidAndGatesRemoval(string language, bool canWrite)
    {
        using var culture = new TestCultureScope(language);
        var client = new StreamClient { HoldSystems = true };
        var first = StreamNode(client.Owner, "planner");
        var inherited = StreamNode(ResourceScopeRef.Instance, "planner");
        var second = inherited with { Identity = inherited.Identity with { Namespace = new ResourceNamespace("archive") } };
        client.Photo = new([first, second], [], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null)
        {
            Scopes = [new(client.Owner, ResourceScopeRef.Instance), new(ResourceScopeRef.Instance, null)]
        };
        var authored = new SystemView(Guid.NewGuid(), client.Owner, ResourceNamespace.Default,
            "audit-system", "Audit system", null, 1, "etag",
            [new(first.Identity.ResourceUid, client.Owner, first.Identity.Namespace, "Agent", "planner"),
             new(second.Identity.ResourceUid, ResourceScopeRef.Instance, second.Identity.Namespace, "Agent", "planner")]);
        client.Systems.SetResult([authored]);
        using var context = StreamContext(client);
        context.Services.AddSingleton<IConsoleContextProvider>(new PerspectiveProvider(client.Owner, [], canWrite));
        var page = context.Render<Agentstration.Web.Components.Pages.SystemExplorer>();
        page.WaitForElement($".explorer-systems option[value='{authored.Uid:D}']");
        var chooser = page.FindAll(".explorer-systems select").Single(item =>
            item.QuerySelector($"option[value='{authored.Uid:D}']") is not null);
        await chooser.ChangeAsync(authored.Uid.ToString("D"));
        page.WaitForAssertion(() => Assert.HasCount(2, page.FindAll(".explorer-systems ul > li")));
        var rows = page.FindAll(".explorer-systems ul > li");
        for (var index = 0; index < rows.Count; index++)
        {
            var member = authored.Members[index];
            var link = rows[index].QuerySelector("a")!;
            Assert.Contains($"{member.Kind} · {member.Namespace.Value}/{member.Name}", link.TextContent);
            Assert.AreEqual(member.ScopeRef.Value, rows[index].QuerySelector("code")!.TextContent);
            var target = new Uri(new Uri("http://localhost/"), link.GetAttribute("href")!);
            Assert.AreEqual("/system-explorer", target.AbsolutePath);
            var query = QueryHelpers.ParseQuery(target.Query);
            Assert.AreEqual($"resource:{member.Uid:D}", query["root"].ToString());
            Assert.AreEqual(member.Namespace.Value, query["namespace"].ToString());
            Assert.AreEqual(client.Owner.Value, query["context"].ToString());
            Assert.HasCount(canWrite ? 1 : 0, rows[index].QuerySelectorAll("button"));
        }
        await page.FindAll(".explorer-systems select")[^1].ChangeAsync("");
        page.WaitForAssertion(() => Assert.IsEmpty(page.FindAll(".explorer-systems ul > li")));
    }

    private sealed class CollectionOperationsFeed : ISystemOperationsClient
    {
        public Channel<SystemOperationsFrame> Frames { get; } = Channel.CreateBounded<SystemOperationsFrame>(1);
        public IAsyncEnumerable<SystemOperationsFrame> WatchAsync(
            ResourceScopeRef context, SystemOperationsQuery query, CancellationToken ct) => Frames.Reader.ReadAllAsync(ct);
    }

    [TestMethod]
    [DataRow("en-US", true)]
    [DataRow("fr-FR", false)]
    public async Task OperationalRowsKeepExecutionScopePlacementsAndAuthorizedWorkerLinks(string language, bool inspect)
    {
        using var culture = new TestCultureScope(language);
        using var context = new BunitContext();
        var client = new CollectionOperationsFeed();
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddLocalization(o => o.ResourcesPath = "Resources");
        context.Services.AddSingleton<ISystemOperationsClient>(client);
        var actor = ResourceScopeRef.Instance;
        var data = ResourceScopeRef.Workspace(Guid.NewGuid());
        var cut = context.Render<SystemOperationsPanel>(p => p.Add(c => c.Root, "root")
            .Add(c => c.Context, actor).Add(c => c.Namespace, ResourceNamespace.Default));
        Assert.IsEmpty(cut.FindAll("ul > li"));
        await cut.Find("input").ChangeAsync(true);
        var now = DateTimeOffset.UnixEpoch;
        var worker = new SystemWorkerEvidence(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 3,
            "active", now, now, now.AddMinutes(2), null, "online");
        var assignment = new SystemPlacementEvidence(Guid.NewGuid(), "active", [worker]);
        var uid = Guid.NewGuid();
        var flow = new SystemRunEvidence("flow", "flow-run-one", actor, data, actor, ResourceNamespace.Default,
            uid, null, "1.0.0", null, "running", now, now, null, null, null, "unknown", [assignment]);
        var previous = flow with { RunId = "flow-run-two", CreatedAt = now.AddMinutes(-1), Placements = [] };
        var facts = new SystemOperationalFacts("root", new(uid, actor, ResourceNamespace.Default, "Flow", "daily"),
            "definition", "unknown", "unknown", "unknown", null, [flow, previous], actor, data, now, now,
            "attested-window", inspect, []);
        await client.Frames.Writer.WriteAsync(new(Guid.NewGuid(), 1, 0, "snapshot", now, facts));
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll("ul > li")));
        var rows = cut.FindAll("ul > li");
        var escaped = Uri.EscapeDataString(actor.Value);
        var execution = Uri.EscapeDataString(data.Value);
        Assert.AreEqual($"/flow-runs/flow-run-one?context={escaped}&scopeRef={execution}",
            rows[0].QuerySelector("a")!.GetAttribute("href"));
        Assert.AreEqual($"/flow-runs/flow-run-two?context={escaped}&scopeRef={execution}",
            rows[1].QuerySelector("a")!.GetAttribute("href"));
        Assert.Contains(assignment.AssignmentId.ToString("D"), rows[0].TextContent);
        Assert.Contains(worker.AttemptId.ToString("D"), rows[0].TextContent);
        Assert.DoesNotContain(worker.AttemptId.ToString("D"), rows[1].TextContent);
        var workers = rows[0].QuerySelectorAll("a[href*='runtime-workers']");
        Assert.HasCount(inspect ? 1 : 0, workers);
        if (inspect) Assert.AreEqual($"/settings/runtime-workers/{worker.WorkerId:D}?context={escaped}", workers[0].GetAttribute("href"));
        await cut.Find("input").ChangeAsync(false);
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll("ul > li")));
    }
}
