using System.Globalization;
using Agentstration.Web.Components.Models;
using Agentstration.Web.Components.State;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Web.Components.Tests;

[TestClass]
[DoNotParallelize]
public sealed class MainLayoutPlatformStatusTests
{
    [TestMethod]
    public void DirectNonOverviewRenderingStartsPlatformStatusAfterInteractiveSetup()
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext(out var provider);
        var theme = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/theme-preferences.js");
        var pendingTheme = theme.Setup<bool>("prefersDarkTheme");
        var rendered = RenderAgentsRoute(context);

        Assert.AreEqual("Connecting", rendered.Find(".health-indicator small").TextContent);
        Assert.AreEqual(0, provider.Calls);
        pendingTheme.SetResult(false);
        rendered.WaitForAssertion(() => Assert.AreEqual(1, provider.Calls));
        provider.Complete(new(UiStatus.Success, PlatformStatusKind.Operational));

        rendered.WaitForAssertion(() =>
            Assert.AreEqual("Operational", rendered.Find(".health-indicator small").TextContent));
    }

    [TestMethod]
    public async Task ProviderFailureResolvesShellPlatformStatusAsUnavailable()
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext(out var provider);
        var rendered = RenderAgentsRoute(context);

        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        provider.Fail(new HttpRequestException("Authoritative API unavailable"));

        await rendered.WaitForAssertionAsync(() =>
            Assert.AreEqual("Unavailable", rendered.Find(".health-indicator small").TextContent), TimeSpan.FromSeconds(10));
    }

    [TestMethod]
    public void PlatformStatusUsesFrenchShellLocalization()
    {
        using var culture = new CultureScope("fr-FR");
        using var context = CreateContext(out var provider);
        var rendered = RenderAgentsRoute(context);

        provider.Complete(new(UiStatus.Success, PlatformStatusKind.Operational));

        rendered.WaitForAssertion(() =>
            Assert.AreEqual("Opérationnelle", rendered.Find(".health-indicator small").TextContent));
    }

    [TestMethod]
    [DataRow("en-US", "Could not load notifications. Reopen this menu to try again.")]
    [DataRow("fr-FR", "Impossible de charger les notifications. Rouvrez ce menu pour réessayer.")]
    public void NotificationLoadingFailureUsesShellLocalization(string locale, string expectedMessage)
    {
        using var culture = new CultureScope(locale);
        using var context = CreateContext(out _);
        context.Services.AddSingleton<IConsoleContextProvider, NotificationTestContext>();
        context.Services.AddSingleton<IConsoleNotificationSource, UnavailableNotificationSource>();
        var rendered = RenderAgentsRoute(context);

        rendered.Find("[data-testid='console-notifications-trigger']").Click();

        rendered.WaitForAssertion(() => Assert.AreEqual(expectedMessage,
            rendered.Find("[data-testid='console-notifications-panel'] [role='alert']").TextContent));
    }

    [TestMethod]
    public async Task NotificationFocusFollowsOpeningAndDismissalButNotRefreshOrNavigation()
    {
        using var context = CreateContext(out _);
        context.Services.AddSingleton<IConsoleContextProvider, NotificationTestContext>();
        var source = new DelayedNotificationSource();
        context.Services.AddSingleton<IConsoleNotificationSource>(source);
        var rendered = RenderAgentsRoute(context);
        const string trigger = "[data-testid='console-notifications-trigger']";
        const string close = "[data-testid='console-notifications-close']";

        var opening = rendered.Find(trigger).ClickAsync(new());
        rendered.WaitForAssertion(() => context.JSInterop.VerifyFocusAsyncInvoke(1));
        Assert.HasCount(1, rendered.FindAll(close));
        Assert.IsEmpty(rendered.FindAll(".notification-filter"));
        source.Load.SetResult(new ConsoleNotificationInbox(
            [new NotificationItem(Guid.NewGuid(), "Backup", "Ready", DateTimeOffset.UnixEpoch, UiStatus.Info)
                { Category = "storage", ActionUrl = "/agents" }], 1)
        { Categories = ["storage"] });
        await opening;
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll(".notification-filter")));
        context.JSInterop.VerifyFocusAsyncInvoke(1);

        rendered.Find(close).Click();
        context.JSInterop.VerifyFocusAsyncInvoke(2);
        rendered.Find(trigger).Click();
        context.JSInterop.VerifyFocusAsyncInvoke(3);
        rendered.Find(trigger).Click();
        context.JSInterop.VerifyFocusAsyncInvoke(4);
        rendered.Find(trigger).Click();
        context.JSInterop.VerifyFocusAsyncInvoke(5);
        rendered.Find(".notice-controls a").Click();
        Assert.IsEmpty(rendered.FindAll(close));
        context.JSInterop.VerifyFocusAsyncInvoke(5);
    }

    [TestMethod]
    [DataRow("en-US", "Category", "Storage", "Sent by Daily backup", "Started by Alice", "View run")]
    [DataRow("fr-FR", "Catégorie", "Stockage", "Émis par Daily backup", "Lancé par Alice", "Voir l’exécution")]
    public void CategorizedNotificationsHaveACompactSummaryAndOrderedDetails(
        string locale, string categoryLabel, string storage, string sender, string initiator, string execution)
    {
        using var culture = new CultureScope(locale);
        using var context = CreateContext(out _);
        context.Services.AddSingleton<IConsoleContextProvider, NotificationTestContext>();
        var reader = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-ui.js");
        int ReaderUpdates() => reader.Invocations.Count(call => call.Identifier == "updateNotificationReader");
        var source = new CategorizedNotificationSource();
        context.Services.AddSingleton<IConsoleNotificationSource>(source);
        var rendered = RenderAgentsRoute(context);

        rendered.Find("[data-testid='console-notifications-trigger']").Click();

        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual(categoryLabel, rendered.Find(".notification-filter span").TextContent);
            Assert.AreEqual(storage, rendered.Find("option[value='storage']").TextContent);
            StringAssert.Contains(rendered.Find(".console-notice").TextContent, sender);
            Assert.AreEqual("5% remaining.", rendered.Find(".notice-preview").TextContent);
            Assert.AreEqual("false", rendered.Find(".notice-toggle").GetAttribute("aria-expanded"));
            Assert.IsEmpty(rendered.FindAll(".notice-description"));
        });

        Assert.AreEqual("/flows/backup?context=%2Finstance#overview", rendered.Find(".notice-controls a").GetAttribute("href"));
        rendered.Find(".notice-toggle").Click();
        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual("true", rendered.Find(".notice-toggle").GetAttribute("aria-expanded"));
            Assert.AreEqual("The next backup may run out of space.", rendered.Find(".notice-description").TextContent);
            CollectionAssert.AreEqual(new[] { "Volume", "Free space" }, rendered.FindAll(".notice-inline-details dt").Select(label => label.TextContent).ToArray());
            Assert.AreEqual(initiator, rendered.Find(".notice-initiator").TextContent);
            Assert.IsFalse(rendered.Find(".console-notice").ClassList.Contains("console-notice-unread"));
            Assert.HasCount(1, rendered.FindAll(".console-notice-unread"));
            Assert.AreEqual(1, source.ReadCalls);
        });
        rendered.Find(".notice-toggle").Click();
        Assert.IsEmpty(rendered.FindAll(".notice-description"));

        rendered.Find(".notification-filter select").Change("storage");
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll(".console-notice")));
        rendered.Find(".notice-title").Click();
        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual("Low disk space", rendered.Find(".reader-content h2").TextContent);
            var groups = rendered.FindAll(".reader-footer[data-modal-flex-footer] > .reader-actions");
            Assert.HasCount(2, groups);
            Assert.IsTrue(groups[0].ClassList.Contains("reader-navigation"));
            Assert.HasCount(2, groups[0].QuerySelectorAll("button"));
            CollectionAssert.AreEqual(new[] { "/flow-runs/daily-backup", "/flows/backup?context=%2Finstance#overview" },
                groups[1].QuerySelectorAll("a").Select(link => link.GetAttribute("href")).ToArray());
            Assert.IsTrue(rendered.FindAll(".reader-actions button")[1].GetAttribute("aria-disabled") == "true");
        });
        rendered.Find(".reader-close").Click();
        Assert.IsEmpty(rendered.FindAll(".reader-content"));

        rendered.Find(".notification-filter select").Change(string.Empty);
        rendered.WaitForAssertion(() => Assert.HasCount(2, rendered.FindAll(".console-notice")));
        rendered.Find(".notice-title").Click();
        var clipboard = rendered.FindComponent<CopyableValue>().Instance.Value;
        Assert.IsNotNull(clipboard);
        StringAssert.Contains(clipboard, "Low disk space");
        StringAssert.Contains(clipboard, "5% remaining.");
        StringAssert.Contains(clipboard, "The next backup may run out of space.");
        StringAssert.Contains(clipboard, sender);
        StringAssert.Contains(clipboard, initiator);
        StringAssert.Contains(clipboard, "Volume — /data");
        StringAssert.Contains(clipboard, "Free space — 12 GB");
        StringAssert.Contains(clipboard, "/flows/backup?context=%2Finstance#overview");
        StringAssert.Contains(clipboard, "/flow-runs/daily-backup");

        Assert.HasCount(2, rendered.FindAll(".reader-actions a"));
        Assert.AreEqual(2, ReaderUpdates());
        rendered.Find("dialog").KeyDown(new KeyboardEventArgs { Key = "ArrowRight" });
        rendered.WaitForAssertion(() =>
        {
            Assert.IsEmpty(rendered.FindAll(".reader-actions a"));
            var content = rendered.Find(".reader-content");
            Assert.AreEqual("0", content.GetAttribute("tabindex"));
            Assert.AreEqual(rendered.Find(".reader-content h2").Id, content.GetAttribute("aria-labelledby"));
            Assert.AreEqual(3, ReaderUpdates());
            Assert.AreEqual("Backup started", rendered.Find(".reader-content h2").TextContent);
            Assert.IsEmpty(rendered.FindAll(".reader-content .notice-initiator"));
            Assert.IsFalse(rendered.FindComponent<CopyableValue>().Instance.Value!.Contains(initiator, StringComparison.Ordinal));
            Assert.IsEmpty(rendered.FindAll(".console-notice-unread"));
            Assert.AreEqual(2, source.ReadCalls);
            Assert.HasCount(1, rendered.FindAll(".reader-footer[data-modal-flex-footer] > .reader-actions"));
            Assert.HasCount(2, rendered.FindAll(".reader-navigation button"));
        });
        rendered.Find("dialog").KeyDown(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.AreEqual("Backup started", rendered.Find(".reader-content h2").TextContent);
        Assert.AreEqual(3, ReaderUpdates());
        rendered.Find("dialog").KeyDown(new KeyboardEventArgs { Key = "ArrowLeft" });
        Assert.AreEqual("Low disk space", rendered.Find(".reader-content h2").TextContent);
        rendered.FindAll(".reader-actions a").Single(link => link.TextContent.Trim() == execution).Click();
        rendered.WaitForAssertion(() => Assert.IsEmpty(rendered.FindAll("[data-testid='console-notifications-panel']")));
    }

    [TestMethod]
    public void NotificationDatesUseCalendarDaysAndLocalizedClockFormats()
    {
        using var culture = new CultureScope("fr-FR");
        using var context = CreateContext(out _);
        context.Services.AddSingleton<TimeProvider>(new NotificationClock());
        var card = context.Render<ConsoleNotificationCard>(parameters => parameters.Add(value => value.Item,
            new NotificationItem(Guid.NewGuid(), "Backup started", "Scheduled for today.", DateTimeOffset.UnixEpoch, UiStatus.Info)));
        Assert.AreEqual("Hier à 00:00", card.Find("time").TextContent);
        card.Render(parameters => parameters.Add(value => value.Item,
            new NotificationItem(Guid.NewGuid(), "Backup started", "Scheduled for today.", DateTimeOffset.UnixEpoch.AddDays(-1), UiStatus.Info)));
        Assert.AreEqual("31/12/1969 à 00:00", card.Find("time").TextContent);
    }

    private sealed class NotificationClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(1);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [TestMethod]
    public void NoActiveDeploymentsRendersAsHealthy()
    {
        using var culture = new CultureScope("fr-FR");
        using var context = CreateContext(out var provider);
        var rendered = RenderAgentsRoute(context);

        provider.Complete(new(UiStatus.Success, PlatformStatusKind.NoActiveDeployments));

        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual("Aucun déploiement actif", rendered.Find(".health-indicator small").TextContent);
            Assert.IsTrue(rendered.Find(".health-indicator .status-badge").ClassList.Contains("status-success"));
        });
    }

    [TestMethod]
    public void FeatureStatusReusesTheConsoleFrameWithoutLoadingOperationalSources()
    {
        using var culture = new CultureScope("en-US");
        using var context = CreateContext(out var provider);
        var rendered = context.Render<MainLayout>(parameters => parameters
            .Add(x => x.SectionTitle, "Feature preparation")
            .Add(x => x.EnableCommandPalette, false)
            .Add(x => x.StatusContent, builder => builder.AddContent(0, "Feature status"))
            .Add(x => x.Body, builder => builder.AddContent(0, "Progress body")));
        Assert.AreEqual(0, provider.Calls);
        Assert.IsTrue(rendered.Find("[data-testid='console-command-trigger']").HasAttribute("disabled"));
        Assert.AreEqual(1, rendered.FindAll("[data-testid='console-sidebar']").Count);
        StringAssert.Contains(rendered.Find("[data-testid='console-breadcrumb']").TextContent, "Feature preparation");
        StringAssert.Contains(rendered.Find(".sidebar-footer").TextContent, "Feature status");
        StringAssert.Contains(rendered.Find("main").TextContent, "Progress body");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task APreviousStatusRefreshCannotOverwriteTheCurrentContext(bool previousFails)
    {
        var provider = new SequencedStatusProvider();
        var state = new PlatformStatusState(provider, NullLogger<PlatformStatusState>.Instance);
        var first = state.RefreshAsync(CancellationToken.None);
        provider.Loads[0].SetResult(new(UiStatus.Warning, PlatformStatusKind.AttentionRequired));
        await first;
        var previous = state.RefreshAsync(CancellationToken.None);
        Assert.AreEqual(PlatformStatusKind.Connecting, state.Kind);
        var current = state.RefreshAsync(CancellationToken.None);
        provider.Loads[2].SetResult(new(UiStatus.Success, PlatformStatusKind.Operational));
        await current;
        if (previousFails) provider.Loads[1].SetException(new HttpRequestException("Previous context failed"));
        else provider.Loads[1].SetResult(new(UiStatus.Warning, PlatformStatusKind.AttentionRequired));
        await previous;
        Assert.AreEqual(PlatformStatusKind.Operational, state.Kind);
        Assert.AreEqual(UiStatus.Success, state.Status);
    }

    private sealed class SequencedStatusProvider : IPlatformStatusProvider
    {
        public List<TaskCompletionSource<PlatformStatusResult>> Loads { get; } = [];
        public Task<PlatformStatusResult> GetStatusAsync(CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource<PlatformStatusResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Loads.Add(completion);
            return completion.Task.WaitAsync(cancellationToken);
        }
    }

    private static BunitContext CreateContext(out ControlledPlatformStatusProvider provider)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddAgentstrationWebComponents();
        var controlledProvider = new ControlledPlatformStatusProvider();
        provider = controlledProvider;
        context.Services.AddScoped<IPlatformStatusProvider>(_ => controlledProvider);
        return context;
    }

    private static IRenderedComponent<MainLayout> RenderAgentsRoute(BunitContext context) =>
        context.Render<MainLayout>(parameters => parameters.Add(
            component => component.Body,
            (RenderFragment)(builder => builder.AddMarkupContent(0, "<p>Agents route</p>"))));

    private sealed class NotificationTestContext : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(
            new ConsoleContextSnapshot(Guid.NewGuid(), "Test user", Guid.NewGuid(), "dev", "Development",
                Guid.NewGuid(), "default", "Default workspace", new HashSet<string> { "runs/read", "runs/execute" }, []));
    }

    private sealed class CategorizedNotificationSource : IConsoleNotificationSource
    {
        private readonly NotificationItem storage = new(Guid.NewGuid(), "Low disk space", "5% remaining.", DateTimeOffset.UnixEpoch, UiStatus.Warning)
        {
            Category = "storage",
            Sender = new("flow", "Daily backup"),
            InitiatedBy = new("principal", "Alice"),
            Description = "The next backup may run out of space.",
            Infos = [KeyValuePair.Create("Volume", "/data"), KeyValuePair.Create("Free space", "12 GB")],
            ExecutionUrl = "/flow-runs/daily-backup",
            ActionUrl = "/flows/backup?context=%2Finstance#overview"
        };

        private readonly NotificationItem other = new(Guid.NewGuid(), "Backup started", "Scheduled for today.", DateTimeOffset.UnixEpoch.AddMinutes(-1), UiStatus.Info)
        {
            Sender = new("principal", "Alice") { Reference = "alice" },
            InitiatedBy = new("principal", "Alice") { Reference = "alice" }
        };

        private readonly HashSet<Guid> readIds = [];
        public int ReadCalls { get; private set; }

        public Task MarkReadAsync(string scopeRef, Guid id, CancellationToken cancellationToken)
        {
            ReadCalls++;
            readIds.Add(id);
            return Task.CompletedTask;
        }

        public Task<ConsoleNotificationInbox> GetAsync(string scopeRef, string? category, CancellationToken cancellationToken) =>
            Task.FromResult(new ConsoleNotificationInbox(
                (category == "storage" ? new[] { storage } : [storage, other])
                    .Select(item => item with { IsRead = readIds.Contains(item.Id) }).ToArray(),
                2 - readIds.Count)
            {
                Categories = ["storage"]
            });

        public Task MarkAllReadAsync(string scopeRef, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class DelayedNotificationSource : IConsoleNotificationSource
    {
        public TaskCompletionSource<ConsoleNotificationInbox> Load { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ConsoleNotificationInbox> GetAsync(string scopeRef, string? category, CancellationToken cancellationToken) =>
            Load.Task.WaitAsync(cancellationToken);
        public Task MarkReadAsync(string scopeRef, Guid id, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkAllReadAsync(string scopeRef, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class UnavailableNotificationSource : IConsoleNotificationSource
    {
        public Task<ConsoleNotificationInbox> GetAsync(string scopeRef, string? category, CancellationToken cancellationToken) =>
            Task.FromException<ConsoleNotificationInbox>(new HttpRequestException("Work API unavailable."));

        public Task MarkReadAsync(string scopeRef, Guid id, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task MarkAllReadAsync(string scopeRef, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ControlledPlatformStatusProvider : IPlatformStatusProvider
    {
        private readonly TaskCompletionSource<PlatformStatusResult> completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public Task<PlatformStatusResult> GetStatusAsync(CancellationToken cancellationToken)
        {
            Calls++;
            Started.TrySetResult();
            return completion.Task.WaitAsync(cancellationToken);
        }

        public void Complete(PlatformStatusResult result) => completion.SetResult(result);
        public void Fail(Exception exception) => completion.SetException(exception);
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo originalCulture = CultureInfo.CurrentCulture;
        private readonly CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;

        public CultureScope(string cultureName)
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
        }

        public void Dispose()
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }
}
