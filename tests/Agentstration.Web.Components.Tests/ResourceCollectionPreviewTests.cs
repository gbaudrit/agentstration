using Agentstration.Resources;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Components.Tests;

[TestClass]
public sealed class ResourceCollectionPreviewTests
{
    private static readonly ScopedResourceAddress Target = ScopedResourceAddress.Create(ResourceScopeRef.Workspace(Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001")), new("team.demo"), "Agent", "same-name");

    [TestMethod]
    public async Task ClosingAnEmbeddedPreviewRestoresItsNativeSectionFragment()
    {
        using var context = Context();
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/agents?context=%2Finstance#queries");
        var cut = Render(context);
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        await cut.InvokeAsync(cut.Instance.Close);
        Assert.AreEqual("#queries", new Uri(navigation.Uri).Fragment);
        Assert.Contains("context=%2Finstance", navigation.Uri);
        Assert.IsEmpty(cut.FindAll("dialog"));
    }

    [TestMethod]
    public async Task ServerNavigationShowsTheSelectionBeforeTheBrowserAcknowledgesTheFragment()
    {
        using var context = Context();
        var navigation = new DeferredNavigation();
        context.Services.AddSingleton<NavigationManager>(navigation);
        var cut = Render(context);
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent);
        cut.Render();
        Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent);
        await cut.InvokeAsync(navigation.Acknowledge);
        Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent);
    }

    [TestMethod]
    public async Task ExternalCloseBeforeBrowserAcknowledgmentClearsTheSelectionAndPendingFragment()
    {
        using var context = Context();
        var navigation = new DeferredNavigation();
        context.Services.AddSingleton<NavigationManager>(navigation);
        var cut = Render(context);
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        Assert.HasCount(1, cut.FindAll("dialog"));
        await cut.InvokeAsync(cut.Instance.Close);
        Assert.IsEmpty(cut.FindAll("dialog"));
        await cut.InvokeAsync(navigation.Acknowledge);
        Assert.AreEqual(string.Empty, new Uri(navigation.Uri).Fragment);
        Assert.IsEmpty(cut.FindAll("dialog"));
    }

    [TestMethod]
    public async Task ReturningToTheAnchoredCollectionReopensTheExactPreviewWithoutChangingTheQuery()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/agents?context=%2Finstance&top=20");
        var cut = Render(context);
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        var source = nav.Uri;
        Assert.Contains("#preview/Agent/%2Fworkspaces%2F", source);
        Assert.Contains("context=%2Finstance&top=20", source);
        cut.WaitForAssertion(() => Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent));
        nav.NavigateTo("/agents/same-name#overview");
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll("dialog")));
        nav.NavigateTo(source);
        cut.WaitForAssertion(() => Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent));
        await cut.InvokeAsync(cut.Instance.Close);
        Assert.AreEqual("", new Uri(nav.Uri).Fragment);
        Assert.Contains("context=%2Finstance&top=20", nav.Uri);
    }

    [TestMethod]
    public async Task ANewCollectionInstanceRestoresThePreviewFromItsAddressOutsideTheLoadedWindow()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/agents");
        var original = Render(context);
        await original.InvokeAsync(() => original.Instance.Open(Target));
        var source = nav.Uri;
        await context.DisposeComponentsAsync();
        nav.NavigateTo(source);
        var restored = Render(context);
        Assert.AreEqual(Target.ToString(), restored.Find("p").TextContent);
    }

    [TestMethod]
    public async Task BrowserBackAndForwardWithinTheCollectionFollowTheFragment()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/agents");
        var cut = Render(context);
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        var source = nav.Uri;
        nav.NavigateTo("/agents");
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll("dialog")));
        nav.NavigateTo(source);
        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll("dialog")));
    }

    [TestMethod]
    public async Task ContextReplacementClearsTheOpenPreviewAndItsFragment()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/agents");
        var cut = Render(context);
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        cut.Render(p => p.Add(c => c.ContextKey, "another-principal-or-scope"));
        Assert.IsEmpty(cut.FindAll("dialog"));
        Assert.AreEqual("", new Uri(nav.Uri).Fragment);
    }

    [TestMethod]
    [DataRow("#preview/Flow/%2Finstance/default/flow")]
    [DataRow("#preview/Agent/unknown/default/agent")]
    [DataRow("#preview/Agent/%2Finstance/default")]
    [DataRow("#overview")]
    public void InvalidOrOtherFamilyFragmentsDoNotMountContent(string fragment)
    {
        using var context = Context();
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/agents" + fragment);
        var cut = Render(context);
        Assert.IsEmpty(cut.FindAll("dialog, p"));
    }

    [TestMethod]
    public void DisabledPreviewDoesNotMountItsContentFromAnIncomingAnchor()
    {
        using var context = Context();
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/agents#preview/Agent/%2Finstance/default/agent");
        var cut = context.Render<ResourceCollectionPreview>(p => p.Add(c => c.ResourceKind, "Agent").Add(c => c.Enabled, false)
            .Add(c => c.ChildContent, _ => builder => builder.AddMarkupContent(0, "<p>Authorized content</p>")));
        Assert.IsEmpty(cut.FindAll("dialog, p"));
        cut.Render(p => p.Add(c => c.Enabled, true));
        Assert.AreEqual("Authorized content", cut.Find("p").TextContent);
    }

    [TestMethod]
    public async Task NativeHashNavigationReopensAfterCloseWithoutAddingHistoryOrLosingSelectionOnRerender()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/agents?top=20");
        var cut = Render(context);
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        var source = nav.Uri;
        await cut.InvokeAsync(cut.Instance.Close);
        var closed = nav.Uri;
        await cut.Instance.RestoreBrowserLocation(source, 0);
        Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent);
        Assert.AreEqual(closed, nav.Uri, "The browser observer must not push or replace navigation entries.");
        cut.Render();
        Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent);
        await cut.Instance.RestoreBrowserLocation(closed, 0);
        Assert.IsEmpty(cut.FindAll("dialog, p"));
    }

    [TestMethod]
    [DataRow("https://other.test/agents#preview/Agent/%2Finstance/default/agent")]
    [DataRow("https://agentstration.test/flows#preview/Agent/%2Finstance/default/agent")]
    [DataRow("invalid")]
    public async Task BrowserObserverRejectsOtherOriginsRoutesAndMalformedLocations(string location)
    {
        using var context = Context();
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/agents");
        var cut = Render(context);
        await cut.Instance.RestoreBrowserLocation(location, 0);
        Assert.IsEmpty(cut.FindAll("dialog, p"));
    }

    [TestMethod]
    public async Task LateBrowserObservationCannotReopenAPreviewFromThePreviousContext()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/agents?context=%2Finstance");
        var cut = Render(context);
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        var oldLocation = nav.Uri;
        nav.NavigateTo("/agents?context=%2Fworkspaces%2Fbbbbbbbb-0000-0000-0000-000000000001");
        cut.Render(p => p.Add(c => c.ContextKey, "principal|workspace"));
        await cut.Instance.RestoreBrowserLocation(oldLocation, 0);
        Assert.IsEmpty(cut.FindAll("dialog, p"));
        Assert.AreEqual(string.Empty, new Uri(nav.Uri).Fragment);
    }

    [TestMethod]
    public async Task ContextReplacementRejectsPendingCallbacksEvenWhenTheQueryIsUnchanged()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/agents?top=20");
        var module = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/preview-location.js");
        var observer = module.SetupModule("observePreviewLocation", _ => true);
        observer.SetupVoid("setContextVersion", _ => true).SetVoidResult();
        observer.SetupVoid("dispose", _ => true).SetVoidResult();
        var cut = Render(context);
        var originalVersion = (int)module.Invocations["observePreviewLocation"].Single().Arguments[1]!;
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        var oldLocation = nav.Uri;

        cut.Render(p => p.Add(c => c.ContextKey, "another-principal-or-scope"));
        var newVersion = (int)observer.Invocations["setContextVersion"].Single().Arguments[0]!;
        Assert.AreNotEqual(originalVersion, newVersion);
        var closed = nav.Uri;
        await cut.Instance.RestoreBrowserLocation(oldLocation, originalVersion);
        await cut.Instance.NavigatePreviewLocation(oldLocation, originalVersion);
        Assert.IsEmpty(cut.FindAll("dialog, p"));
        Assert.AreEqual(closed, nav.Uri);

        var next = Target with { Name = "next" };
        await cut.InvokeAsync(() => cut.Instance.Open(next));
        var current = nav.Uri;
        await cut.Instance.RestoreBrowserLocation(oldLocation, originalVersion);
        await cut.Instance.RestoreBrowserLocation(closed, originalVersion);
        Assert.AreEqual(next.ToString(), cut.Find("p").TextContent);
        Assert.AreEqual(current, nav.Uri);

        // A native fragment change in the current context is still authoritative.
        await cut.Instance.RestoreBrowserLocation(closed, newVersion);
        Assert.IsEmpty(cut.FindAll("dialog, p"));
        await cut.Instance.RestoreBrowserLocation(current, newVersion);
        Assert.AreEqual(next.ToString(), cut.Find("p").TextContent);
    }

    [TestMethod]
    public async Task LateBrowserObservationCannotCloseTheNewQuerySelection()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/agents?top=20");
        var oldLocation = nav.Uri;
        var cut = Render(context);
        nav.NavigateTo("/agents?top=50");
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        var selected = nav.Uri;
        await cut.Instance.RestoreBrowserLocation(oldLocation, 0);
        Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent);
        Assert.AreEqual(selected, nav.Uri);
    }

    [TestMethod]
    public void InitialContextBootstrapPreservesTheDirectFragmentWithoutMountingUnauthorizedContent()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/agents?keep=1#preview/Agent/%2Finstance/default/agent");
        var anchored = nav.Uri;
        var cut = context.Render<ResourceCollectionPreview>(p => p.Add(c => c.ResourceKind, "Agent")
            .Add(c => c.ContextKey, "loading").Add(c => c.Enabled, false)
            .Add(c => c.ChildContent, address => builder => builder.AddContent(0, address.Name)));
        Assert.IsEmpty(cut.FindAll("dialog"));
        cut.Render(p => p.Add(c => c.ContextKey, "authenticated|scope").Add(c => c.Enabled, true));
        Assert.AreEqual(anchored, nav.Uri);
        Assert.Contains("agent", cut.Find("dialog").TextContent);
    }

    [TestMethod]
    public async Task LosingAnEstablishedContextClearsTheFragmentBeforeAnotherContextCanEnableIt()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/agents");
        var cut = Render(context);
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        cut.Render(p => p.Add(c => c.ContextKey, (string?)null).Add(c => c.Enabled, false));
        Assert.IsEmpty(cut.FindAll("dialog"));
        Assert.AreEqual("", new Uri(nav.Uri).Fragment);
        cut.Render(p => p.Add(c => c.ContextKey, "different|scope").Add(c => c.Enabled, true));
        Assert.IsEmpty(cut.FindAll("dialog"));
    }

    [TestMethod]
    public async Task NativeFragmentPushWaitsForNavigationAcceptanceBeforeMountingContent()
    {
        using var context = Context();
        var navigation = new DeferredNavigation();
        context.Services.AddSingleton<NavigationManager>(navigation);
        var cut = Render(context);
        await cut.Instance.NavigatePreviewLocation("https://agentstration.test/agents#preview/Agent/%2Fworkspaces%2Fbbbbbbbb-0000-0000-0000-000000000001/team.demo/same-name", 0);
        Assert.IsEmpty(cut.FindAll("dialog, p"));
        Assert.AreEqual(1, navigation.Requests);
        await cut.InvokeAsync(navigation.Acknowledge);
        Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent);
    }

    [TestMethod]
    public async Task ReplacingContextSupersedesANativePreviewAwaitingNavigationAcceptance()
    {
        using var context = Context();
        var navigation = new DeferredNavigation();
        context.Services.AddSingleton<NavigationManager>(navigation);
        var cut = Render(context);
        var collection = navigation.Uri;
        var preview = collection + "#preview/Agent/%2Fworkspaces%2Fbbbbbbbb-0000-0000-0000-000000000001/team.demo/same-name";
        await cut.Instance.NavigatePreviewLocation(preview, 0);
        Assert.IsEmpty(cut.FindAll("dialog, p"));

        cut.Render(p => p.Add(c => c.ContextKey, "other"));
        await cut.InvokeAsync(navigation.Acknowledge);
        Assert.IsEmpty(cut.FindAll("dialog, p"));
        Assert.AreEqual(collection, navigation.Uri);

        await cut.Instance.NavigatePreviewLocation(preview, 1);
        await cut.InvokeAsync(navigation.Acknowledge);
        Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent);
    }

    [TestMethod]
    [DataRow("https://other.test/agents#preview/Agent/%2Finstance/default/a")]
    [DataRow("https://agentstration.test/flows#preview/Agent/%2Finstance/default/a")]
    [DataRow("https://agentstration.test/agents?context=%2Fother#preview/Agent/%2Finstance/default/a")]
    [DataRow("https://agentstration.test/agents#overview")]
    public async Task NativeFragmentPushCannotNavigateOutsideItsCollectionQuery(string location)
    {
        using var context = Context();
        var navigation = new DeferredNavigation();
        context.Services.AddSingleton<NavigationManager>(navigation);
        var cut = Render(context);
        await cut.Instance.NavigatePreviewLocation(location, 0);
        Assert.AreEqual(0, navigation.Requests);
        Assert.IsEmpty(cut.FindAll("dialog, p"));
    }

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        return context;
    }
    [TestMethod]
    public async Task MixedCatalogUsesOneExplicitKindSetAndRejectsUnrelatedFragments()
    {
        using var context = Context();
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/settings/resource-scopes?context=%2Finstance");
        var cut = context.Render<ResourceCollectionPreview>(p => p.Add(c => c.ResourceKind, "")
            .Add(c => c.ResourceKinds, new HashSet<string> { "Agent", "Flow" }).Add(c => c.ContextKey, "principal|scope")
            .Add(c => c.ChildContent, address => builder => { builder.OpenElement(0, "p"); builder.AddContent(1, address.ToString()); builder.CloseElement(); }));
        await cut.InvokeAsync(() => cut.Instance.Open(Target));
        Assert.AreEqual(Target.ToString(), cut.Find("p").TextContent);
        var next = Target with { Kind = "Flow" };
        await cut.InvokeAsync(() => cut.Instance.Open(next));
        Assert.AreEqual(next.ToString(), cut.Find("p").TextContent);
        Assert.Contains("?context=%2Finstance#preview/Flow/", nav.Uri);
        Assert.ThrowsExactly<ArgumentException>(() => cut.Instance.Open(Target with { Kind = "Parameter" }));
        await cut.InvokeAsync(() => nav.NavigateTo("/settings/resource-scopes?context=%2Finstance#preview/Parameter/%2Finstance/default/name"));
        Assert.IsEmpty(cut.FindAll("dialog, p"));
    }

    private static IRenderedComponent<ResourceCollectionPreview> Render(BunitContext context) => context.Render<ResourceCollectionPreview>(p => p
        .Add(c => c.ResourceKind, "Agent").Add(c => c.ContextKey, "principal|scope")
        .Add(c => c.ChildContent, address => builder => { builder.OpenElement(0, "p"); builder.AddContent(1, address.ToString()); builder.CloseElement(); }));

    private sealed class DeferredNavigation : NavigationManager
    {
        private string? pending;
        public int Requests { get; private set; }
        public DeferredNavigation() => Initialize("https://agentstration.test/", "https://agentstration.test/agents");
        protected override void NavigateToCore(string uri, bool forceLoad) { Requests++; pending = ToAbsoluteUri(uri).AbsoluteUri; }
        protected override void NavigateToCore(string uri, NavigationOptions options) { Requests++; pending = ToAbsoluteUri(uri).AbsoluteUri; }
        public void Acknowledge()
        {
            Uri = pending!;
            NotifyLocationChanged(false);
        }
    }
}
