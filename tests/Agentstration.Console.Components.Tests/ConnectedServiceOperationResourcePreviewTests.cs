using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;

using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;

using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ConnectedServiceOperationResourcePreviewTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001"));

    [TestMethod]
    [DataRow("en-US", "Identity", "Configuration")]
    [DataRow("fr-FR", "Identité", "Configuration")]
    public async Task PreviewReusesSavedIdentityAndConfigurationWithOneExactRead(string locale, string identity, string configuration)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new Handler((_, _) => Task.FromResult(Response(Resource("connected-service-operation-a"))));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("connected-service-operation-a"));
        Assert.AreEqual(1, handler.Reads);
        Assert.AreEqual($"/api/connected-service-operations/connected-service-operation-a?scopeRef={Uri.EscapeDataString(Scope.Value)}&namespace=default", handler.LastPath);
        Assert.HasCount(1, cut.FindComponents<ConnectedServiceOperationResourceSummary>());
        Assert.HasCount(1, cut.FindComponents<ResourceIdentitySummary>());
        Assert.AreEqual(identity, cut.Find("[data-testid=connected-service-operation-identity-summary] h2").TextContent);
        Assert.AreEqual(configuration, cut.Find("[data-testid=connected-service-operation-configuration-summary] h2").TextContent);
        Assert.Contains("Saved connected-service-operation-a", cut.Find("[data-testid=connected-service-operation-identity-summary]").TextContent);
        var identityToggle = cut.Find("[data-testid=connected-service-operation-identity-summary] .panel-disclosure");
        Assert.AreEqual("true", identityToggle.GetAttribute("aria-expanded"));
        await identityToggle.ClickAsync(new());
        Assert.AreEqual("false", identityToggle.GetAttribute("aria-expanded"));
        Assert.IsTrue(cut.Find("[data-testid=connected-service-operation-identity-summary] .form-section-body").HasAttribute("hidden"));
        await identityToggle.ClickAsync(new());
        Assert.AreEqual("true", identityToggle.GetAttribute("aria-expanded"));
        Assert.Contains("saved-operation-definition", cut.Find("[data-testid=connected-service-operation-configuration-summary]").TextContent);
        Assert.AreEqual("true", cut.Find("[data-testid=connected-service-operation-configuration-summary] .panel-disclosure").GetAttribute("aria-expanded"));
        Assert.HasCount(1, cut.FindAll("[data-testid=connected-service-operation-preview-open]"));
        Assert.IsEmpty(cut.FindAll("[data-testid=connected-service-operation-preview-edit]"));
        Assert.IsEmpty(cut.FindAll("form, [data-testid=connected-service-operation-summary-reconcile], .declaration-resolution-grid, .collection-view-switch"));
        cut.Render(p => p.Add(c => c.Address, Target("connected-service-operation-a")));
        Assert.AreEqual(1, handler.Reads, "A presentation rerender must not refetch the definition.");
    }

    [TestMethod]
    public async Task OwnerMismatchNeverRendersTheOtherWorkspacesResource()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Resource("connected-service-operation-a") with { ScopeRef = ResourceScopeRef.Instance })));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("connected-service-operation-a"));
        Assert.AreEqual(ResourceLoadStatus.Forbidden, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
        Assert.IsEmpty(cut.FindComponents<ConnectedServiceOperationResourceSummary>());
        Assert.DoesNotContain("Saved connected-service-operation-a", cut.Markup);
    }

    [TestMethod]
    public async Task InheritedResourceOffersInspectionWithoutAnEditShortcut()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Resource("connected-service-operation-a"))));
        using var context = await ContextAsync(handler, selectedScope: "/instance");
        var cut = Render(context, Target("connected-service-operation-a"));
        Assert.HasCount(1, cut.FindAll("[data-testid=connected-service-operation-preview-open]"));
        Assert.IsEmpty(cut.FindAll("[data-testid=connected-service-operation-preview-edit], [data-testid=connected-service-operation-preview-designer]"));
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
        var cut = Render(context, Target("connected-service-operation-a"));
        Assert.AreEqual(expected, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
        Assert.DoesNotContain("Private transport detail", cut.Markup);
        Assert.IsEmpty(cut.FindComponents<ConnectedServiceOperationResourceSummary>());
    }

    [TestMethod]
    public async Task RetryRepeatsOnlyTheSelectedResourceRead()
    {
        var calls = 0;
        using var handler = new Handler((_, _) => Task.FromResult(++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Response(Resource("connected-service-operation-a"))));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("connected-service-operation-a"));
        Assert.AreEqual(ResourceLoadStatus.Failed, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
        await cut.Find("[data-testid=connected-service-operation-preview-retry]").ClickAsync(new());
        Assert.HasCount(1, cut.FindComponents<ConnectedServiceOperationResourceSummary>());
        Assert.AreEqual(2, handler.Reads);
    }

    [TestMethod]
    public async Task ReplacingSelectionCancelsAndRejectsThePreviousLateResponse()
    {
        var old = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("connected-service-operation-a", StringComparison.Ordinal)
            ? old.Task : Task.FromResult(Response(Resource("connected-service-operation-b"))));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("connected-service-operation-a"));
        var oldToken = handler.LastToken;
        Assert.HasCount(1, cut.FindComponents<LoadingState>());
        cut.Render(p => p.Add(c => c.Address, Target("connected-service-operation-b")));
        Assert.IsTrue(oldToken.IsCancellationRequested);
        cut.WaitForAssertion(() => Assert.Contains("Saved connected-service-operation-b", cut.Markup));
        var renders = cut.RenderCount;
        old.SetResult(Response(Resource("connected-service-operation-a")));
        cut.WaitForState(() => cut.RenderCount > renders);
        Assert.Contains("Saved connected-service-operation-b", cut.Markup);
        Assert.DoesNotContain("Saved connected-service-operation-a", cut.Markup);
    }

    [TestMethod]
    public async Task ClosingCancelsThePendingRead()
    {
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler((_, _) => response.Task);
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("connected-service-operation-a"));
        var token = handler.LastToken;
        await context.DisposeComponentsAsync();
        Assert.IsTrue(token.IsCancellationRequested);
        response.SetResult(Response(Resource("connected-service-operation-a")));
    }

    [TestMethod]
    public async Task MissingReadPermissionPerformsNoRequest()
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("Unexpected read."));
        using var context = await ContextAsync(handler, permissions: new HashSet<string>());
        var cut = Render(context, Target("connected-service-operation-a"));
        Assert.AreEqual(0, handler.Reads);
        Assert.AreEqual(ResourceLoadStatus.Forbidden, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
    }

    [TestMethod]
    public async Task MissingOwnerNeverFallsBackToAnUnscopedRead()
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("Unexpected unscoped read."));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("connected-service-operation-a") with { ScopeRef = default });
        Assert.AreEqual(0, handler.Reads);
        Assert.AreEqual(ResourceLoadStatus.Failed, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
    }

    [TestMethod]
    public async Task NamespaceMismatchRejectsTheResponse()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Resource("connected-service-operation-a") with { Metadata = new() { Name = "connected-service-operation-a", Namespace = ResourceNamespace.Parse("other") } })));
        using var context = await ContextAsync(handler);
        var cut = Render(context, Target("connected-service-operation-a"));
        Assert.AreEqual(ResourceLoadStatus.Forbidden, cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
        Assert.IsEmpty(cut.FindComponents<ConnectedServiceOperationResourceSummary>());
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public async Task ReadOnlyOperationOverviewReusesTheSavedSummaryWithoutDiscoveryOrTypeReads(string locale)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new Handler((_, _) => Task.FromResult(Response(Resource("connected-service-operation-a"))));
        using var context = await ContextAsync(handler);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/connected-service-operations/connected-service-operation-a?scopeRef={Uri.EscapeDataString(Scope.Value)}&namespace=default#overview");
        var cut = context.Render<Agentstration.Web.Components.Pages.ConnectedServiceOperationDetails>(p => p.Add(c => c.Name, "connected-service-operation-a"));
        Assert.IsNotNull(cut.FindComponent<ConsoleResourceDetailsTemplate>().Instance.OverviewSummary);
        Assert.HasCount(1, cut.FindComponents<ConnectedServiceOperationResourceSummary>());
        Assert.Contains("saved-operation-definition", cut.Markup);
        Assert.AreEqual(1, handler.Reads);
        Assert.IsEmpty(cut.FindAll("form, [data-testid=connected-service-operation-enabled], [data-testid=operation-schema-create]"));
    }

    [TestMethod]
    [DataRow("match")]
    [DataRow("uid")]
    [DataRow("generation")]
    [DataRow("etag")]
    [DataRow("actor")]
    public async Task PreviewHonorsTheConsumersSavedIdentityAndActor(string change)
    {
        var saved = Resource("observed-resource");
        using var handler = new Handler((_, _) => Task.FromResult(Response(saved)));
        using var context = await ContextAsync(handler);
        var cut = context.Render<ConsoleResourcePreview>(p => p.Add(c => c.Address, Target("observed-resource"))
            .Add(c => c.Expectation, new ResourcePreviewExpectation(change == "actor" ? ResourceScopeRef.Workspace(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001")) : Scope,
                change == "uid" ? Guid.NewGuid() : saved.Uid,
                change == "generation" ? saved.Generation + 1 : saved.Generation,
                change == "etag" ? "stale" : "\"preview\""))
            .Add(c => c.OverviewHref, "/overview").Add(c => c.DefinitionHref, "/definition"));
        Assert.AreEqual(change == "actor" ? 0 : 1, handler.Reads);
        if (change == "match") Assert.HasCount(1, cut.FindComponents<ConnectedServiceOperationResourceSummary>());
        else
        {
            Assert.IsEmpty(cut.FindComponents<ConnectedServiceOperationResourceSummary>());
            Assert.AreEqual(change == "actor" ? ResourceLoadStatus.Forbidden : ResourceLoadStatus.NotFound,
                cut.FindComponent<ResourceLoadFeedback>().Instance.State.Status);
        }
    }

    private static ScopedResourceAddress Target(string name) => ScopedResourceAddress.Create(Scope, ResourceNamespace.Default, ConnectedServiceResourceKinds.ConnectedServiceOperation, name);
    private static ConnectedServiceOperationResource Resource(string name) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ConnectedServiceResourceKinds.ConnectedServiceOperation,
        Metadata = new() { Name = name },
        ScopeRef = Scope,
        Uid = Guid.NewGuid(),
        Generation = 2,
        Definition = new()
        {
            DisplayName = "Saved " + name,
            ExternalId = "external-operation",
            Service = new() { Service = new(ResourceAddress.Create(ResourceNamespace.Default, ConnectedServiceResourceKinds.ConnectedService, "saved-service"), Scope), ServiceUid = Guid.NewGuid(), Generation = 3 },
            Type = new() { Type = new("saved-type", Scope), TypeUid = Guid.NewGuid(), Version = "1.0.0", SchemaDigest = "saved-schema-digest" },
            Definition = JsonSerializer.SerializeToElement(new { saved = "saved-operation-definition" }),
            DefinitionDigest = "saved-definition-digest",
            Provenance = new() { Discovery = ScopedResourceAddress.Create(Scope, ResourceNamespace.Default, "ConnectedServiceOperationDiscovery", "saved-discovery"), DiscoveryUid = Guid.NewGuid(), ManifestDigest = "saved-manifest", DiscoveredAt = DateTimeOffset.UnixEpoch }
        },
        ObservedState = new() { Availability = ConnectedServiceOperationAvailability.Available, ObservedAt = DateTimeOffset.UnixEpoch }
    };
    private static HttpResponseMessage Response(ConnectedServiceOperationResource resource)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(resource) };
        response.Headers.ETag = new("\"preview\"");
        return response;
    }
    private static IRenderedComponent<ConnectedServiceOperationResourcePreview> Render(BunitContext context, ScopedResourceAddress item) => context.Render<ConnectedServiceOperationResourcePreview>(p => p
        .Add(c => c.Address, item).Add(c => c.OverviewHref, "/connected-service-operations/" + item.Name + "#overview")
        .Add(c => c.DefinitionHref, "/connected-service-operations/" + item.Name + "#definition/configuration"));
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
        context.Services.AddSingleton<IConnectedServiceOperationsClient>(new ConnectedServiceOperationsApiClient(http));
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
            Assert.Contains("/api/connected-service-operations/", LastPath);
            return respond(request, cancellationToken);
        }
    }
}
