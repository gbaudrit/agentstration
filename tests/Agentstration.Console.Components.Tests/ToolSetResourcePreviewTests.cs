using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Web.Components;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ToolSetResourcePreviewTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001"));

    [TestMethod]
    [DataRow("en-US", "Identity", "Configuration")]
    [DataRow("fr-FR", "Identité", "Configuration")]
    public async Task PreviewReusesSavedIdentityAndConfigurationWithOneExactRead(string locale, string identity, string configuration)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new Handler((_, _) => Task.FromResult(Response(Resource("tool-set-a"))));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("tool-set-a"));
        Assert.AreEqual(1, handler.Reads);
        Assert.AreEqual($"/api/toolsets/tool-set-a?scopeRef={Uri.EscapeDataString(Scope.Value)}", handler.LastPath);
        Assert.HasCount(1, cut.FindComponents<ToolSetResourceSummary>());
        Assert.HasCount(1, cut.FindComponents<ResourceIdentitySummary>());
        Assert.AreEqual(identity, cut.Find("[data-testid=tool-set-identity-summary] h2").TextContent);
        Assert.AreEqual(configuration, cut.Find("[data-testid=tool-set-configuration-summary] h2").TextContent);
        Assert.Contains("Saved tool-set-a", cut.Find("[data-testid=tool-set-identity-summary]").TextContent);
        var identityToggle = cut.Find("[data-testid=tool-set-identity-summary] .panel-disclosure");
        Assert.AreEqual("true", identityToggle.GetAttribute("aria-expanded"));
        await identityToggle.ClickAsync(new());
        Assert.AreEqual("false", identityToggle.GetAttribute("aria-expanded"));
        Assert.IsTrue(cut.Find("[data-testid=tool-set-identity-summary] .form-section-body").HasAttribute("hidden"));
        await identityToggle.ClickAsync(new());
        Assert.AreEqual("true", identityToggle.GetAttribute("aria-expanded"));
        Assert.Contains("1.0.0", cut.Find("[data-testid=tool-set-configuration-summary]").TextContent);
        Assert.AreEqual("true", cut.Find("[data-testid=tool-set-configuration-summary] .panel-disclosure").GetAttribute("aria-expanded"));
        Assert.HasCount(1, cut.FindAll("[data-testid=tool-set-preview-open]"));
        Assert.IsEmpty(cut.FindAll("[data-testid=tool-set-preview-edit]"));
        Assert.Contains("2.0.0", cut.Find("[data-testid=tool-set-identity-summary]").TextContent);
        Assert.HasCount(1, cut.FindAll("[data-testid=tool-set-preview-versions]"));
        Assert.IsEmpty(cut.FindAll("form, [data-testid=tool-set-summary-reconcile], .declaration-resolution-grid, .collection-view-switch"));
        cut.Render(p => p.Add(c => c.Address, Target("tool-set-a")));
        Assert.AreEqual(1, handler.Reads, "A presentation rerender must not refetch the definition.");
    }

    [TestMethod]
    public async Task ToolSetDetailsKeepAccessOnTheLiveIdentityInsteadOfTheDefinitionVersion()
    {
        using var handler = new Handler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new Agentstration.Api.Contracts.ValueResponse<ToolSetVersionResource>([])) }
                : Response(Resource("tool-set-a"))));
        using var context = await ContextAsync(handler);
        var location = $"http://localhost/tools/sets/tool-set-a?namespace=default&scopeRef={Uri.EscapeDataString(Scope.Value)}&context={Uri.EscapeDataString(Scope.Value)}#overview";
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(location);
        var navigation = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        navigation.Mode = JSRuntimeMode.Loose;
        navigation.Setup<string>("currentLocation", _ => true).SetResult(location);
        navigation.Setup<string>("navigate", _ => true).SetResult(location);
        var page = context.Render<Agentstration.Web.Components.Pages.ToolSetDetails>(p => p.Add(c => c.Name, "tool-set-a"));
        page.WaitForAssertion(() => Assert.IsNotNull(page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.Resource));
        var frame = page.FindComponent<ConsoleResourceDetailsTemplate>().Instance;
        Assert.IsNull(frame.AccessVersion, "A ToolSet definition version is not a top-level catalog identity version.");
        Assert.AreEqual("1.0.0", ((ToolSetResource)frame.Resource!).Definition.Version);
    }

    [TestMethod]
    public async Task OwnerMismatchNeverRendersTheOtherWorkspacesResource()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Resource("tool-set-a") with { ScopeRef = ResourceScopeRef.Instance })));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("tool-set-a"));
        Assert.AreEqual(ResourceLoadStatus.Forbidden, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
        Assert.IsEmpty(cut.FindComponents<ToolSetResourceSummary>());
        Assert.DoesNotContain("Saved tool-set-a", cut.Markup);
    }

    [TestMethod]
    public async Task InheritedResourceOffersInspectionWithoutAnEditShortcut()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Resource("tool-set-a"))));
        using var context = await ContextAsync(handler, selectedScope: "/instance");
        var cut = Render(context, Target("tool-set-a"));
        Assert.HasCount(1, cut.FindAll("[data-testid=tool-set-preview-open]"));
        Assert.IsEmpty(cut.FindAll("[data-testid=tool-set-preview-edit], [data-testid=tool-set-preview-designer]"));
        Assert.IsTrue(cut.FindComponent<ManagedResourceBadge>().Instance.IsReadOnly);
    }

    [TestMethod]
    [DataRow(403, ResourceLoadStatus.Forbidden)]
    [DataRow(404, ResourceLoadStatus.NotFound)]
    public async Task ExpectedReadFailuresUseSharedFeedbackWithoutLeakingTransportContent(int status, ResourceLoadStatus expected)
    {
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        { Content = JsonContent.Create(new { title = "Private transport detail", status }) }));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("tool-set-a"));
        Assert.AreEqual(expected, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
        Assert.DoesNotContain("Private transport detail", cut.Markup);
        Assert.IsEmpty(cut.FindComponents<ToolSetResourceSummary>());
    }

    [TestMethod]
    public async Task RetryRepeatsOnlyTheSelectedResourceRead()
    {
        var calls = 0;
        using var handler = new Handler((_, _) => Task.FromResult(++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Response(Resource("tool-set-a"))));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("tool-set-a"));
        Assert.AreEqual(ResourceLoadStatus.Failed, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
        await cut.Find("[data-testid=tool-set-preview-retry]").ClickAsync(new());
        Assert.HasCount(1, cut.FindComponents<ToolSetResourceSummary>());
        Assert.AreEqual(2, handler.Reads);
    }

    [TestMethod]
    public async Task ReplacingSelectionCancelsAndRejectsThePreviousLateResponse()
    {
        var old = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("tool-set-a", StringComparison.Ordinal)
            ? old.Task : Task.FromResult(Response(Resource("tool-set-b"))));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("tool-set-a"));
        var oldToken = handler.LastToken;
        Assert.HasCount(1, cut.FindComponents<LoadingState>());
        cut.Render(p => p.Add(c => c.Address, Target("tool-set-b")));
        Assert.IsTrue(oldToken.IsCancellationRequested);
        cut.WaitForAssertion(() => Assert.Contains("Saved tool-set-b", cut.Markup));
        var renders = cut.RenderCount;
        old.SetResult(Response(Resource("tool-set-a")));
        cut.WaitForState(() => cut.RenderCount > renders);
        Assert.Contains("Saved tool-set-b", cut.Markup);
        Assert.DoesNotContain("Saved tool-set-a", cut.Markup);
    }

    [TestMethod]
    public async Task ClosingCancelsThePendingRead()
    {
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler((_, _) => response.Task);
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("tool-set-a"));
        var token = handler.LastToken;
        await context.DisposeComponentsAsync();
        Assert.IsTrue(token.IsCancellationRequested);
        response.SetResult(Response(Resource("tool-set-a")));
    }

    [TestMethod]
    public async Task MissingReadPermissionPerformsNoRequest()
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("Unexpected read."));
        using var context = await ContextAsync(handler, permissions: new HashSet<string>());
        var cut = Render(context, Target("tool-set-a"));
        Assert.AreEqual(0, handler.Reads);
        Assert.AreEqual(ResourceLoadStatus.Forbidden, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
    }

    [TestMethod]
    public async Task MissingOwnerNeverFallsBackToAnUnscopedRead()
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("Unexpected unscoped read."));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("tool-set-a") with { ScopeRef = default });
        Assert.AreEqual(0, handler.Reads);
        Assert.AreEqual(ResourceLoadStatus.Failed, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
    }

    [TestMethod]
    public async Task NamespaceMismatchRejectsTheResponse()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Resource("tool-set-a") with { Metadata = new() { Name = "tool-set-a", Namespace = ResourceNamespace.Parse("other") } })));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("tool-set-a"));
        Assert.AreEqual(ResourceLoadStatus.Forbidden, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
        Assert.IsEmpty(cut.FindComponents<ToolSetResourceSummary>());
    }

    private static ScopedResourceAddress Target(string name) => ScopedResourceAddress.Create(Scope, ResourceNamespace.Default, ToolResourceKinds.ToolSet, name);
    private static ToolSetResource Resource(string name) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.ToolSet,
        Metadata = new() { Name = name },
        ScopeRef = Scope,
        Uid = Guid.NewGuid(),
        PublishedVersion = "2.0.0",
        Definition = new() { DisplayName = "Saved " + name, Version = "1.0.0" }
    };
    private static HttpResponseMessage Response(ToolSetResource resource)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(resource) };
        response.Headers.ETag = new("\"preview\"");
        return response;
    }
    private static IRenderedComponent<ToolSetResourcePreview> Render(BunitContext context, ScopedResourceAddress item) => context.Render<ToolSetResourcePreview>(p => p
        .Add(c => c.Address, item).Add(c => c.OverviewHref, "/toolsets/" + item.Name + "#overview")
        .Add(c => c.DefinitionHref, "/toolsets/" + item.Name + "#definition/configuration"));
    private static async Task<BunitContext> ContextAsync(Handler handler, string? selectedScope = null, IReadOnlySet<string>? permissions = null)
    {
        var context = new BunitContext().WithCollectionPresentation().WithResourceListContext(new()
        {
            Scope = selectedScope ?? Scope.Value,
            Permissions = permissions ?? new HashSet<string> { AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.ResourcesWrite, AuthorizationPermissions.RunsExecute }
        });
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var http = new HttpClient(handler, false) { BaseAddress = new("https://agentstration.test/") };
        context.Services.AddSingleton(http);
        context.Services.AddSingleton<IToolSetsClient>(new ToolSetsApiClient(http));
        await context.Services.GetRequiredService<ConsoleContextState>().EnsureLoadedAsync(CancellationToken.None);
        return context;
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Reads { get; private set; }
        public string? LastPath { get; private set; }
        public CancellationToken LastToken { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Reads++;
            LastPath = request.RequestUri!.PathAndQuery;
            LastToken = cancellationToken;
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.Contains("/api/toolsets/", LastPath);
            return respond(request, cancellationToken);
        }
    }
}
