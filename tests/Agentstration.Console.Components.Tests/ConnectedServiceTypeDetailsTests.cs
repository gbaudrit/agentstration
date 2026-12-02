using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ConnectedServiceTypeDetailsTests
{
    [TestMethod]
    [DataRow("en-US", "Connected Service type", "Versioned contracts")]
    [DataRow("fr-FR", "Type de service connecté", "Contrats versionnés")]
    public void ExactReadShowsNativeReadOnlyIdentityAndVersionedContracts(string locale, string kind, string versions)
    {
        using var culture = new TestCultureScope(locale);
        using var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new("http://localhost/") };
        using var context = new BunitContext().WithCollectionPresentation().WithResourceListContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IConnectedServicesClient>(new ConnectedServicesApiClient(http));
        context.ComponentFactories.AddStub<ResourceAccessPanel>();
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/connected-service-types/service-type?namespace=catalog&scopeRef=%2Finstance");
        ConfigureNavigation(context);
        var page = context.Render<ConnectedServiceTypeDetails>(p => p.Add(c => c.Name, "service-type"));
        page.WaitForElement("[data-testid=connected-service-type-details]");
        StringAssert.Contains(page.Markup, "Saved service type");
        StringAssert.Contains(page.Markup, kind);
        StringAssert.Contains(page.Markup, versions);
        StringAssert.Contains(page.Markup, "sha256:first");
        Assert.AreEqual("/api/connected-service-types/service-type?scopeRef=%2Finstance&namespace=catalog", handler.Path);
        Assert.HasCount(1, page.FindComponents<ConsoleResourceDetailsTemplate>());
        Assert.IsEmpty(page.FindAll("input[role=switch]"), "Consultation must not invent a definition activation command.");
        page.Find("select").Change("2.0.0");
        StringAssert.Contains(page.Markup, "sha256:second");
        var snapshot = page.FindComponent<ConsoleResourceDetailsTemplate>().Instance;
        Assert.AreEqual(handler.Value.Uid, snapshot.Resource!.Uid);
        Assert.IsTrue(snapshot.SectionPresentations!["definition/identity"].ReadOnly);
        Assert.IsTrue(snapshot.SectionPresentations["definition/configuration"].ReadOnly);
        var href = RelatedResourcePresentation.Href(context.Services, handler.Value.Kind, handler.Value.Name, handler.Value.Namespace, handler.Value.ScopeRef!.Value);
        StringAssert.Contains(href!, "/connected-service-types/service-type?");
        StringAssert.Contains(href!, "namespace=catalog");
        StringAssert.Contains(href!, "scopeRef=%2Finstance");
    }

    [TestMethod]
    [DataRow("scope")]
    [DataRow("namespace")]
    [DataRow("name")]
    [DataRow("uid")]
    public void MismatchedResourceNeverAppears(string mismatch)
    {
        using var handler = new Handler();
        handler.Value = mismatch switch
        {
            "scope" => handler.Value with { ScopeRef = ResourceScopeRef.Tenant(Guid.NewGuid()) },
            "namespace" => handler.Value with { Metadata = handler.Value.Metadata with { Namespace = new("foreign") } },
            "name" => handler.Value with { Metadata = handler.Value.Metadata with { Name = "foreign" } },
            _ => handler.Value with { Uid = Guid.Empty }
        };
        using var http = new HttpClient(handler) { BaseAddress = new("http://localhost/") };
        using var context = new BunitContext().WithCollectionPresentation().WithResourceListContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IConnectedServicesClient>(new ConnectedServicesApiClient(http));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/connected-service-types/service-type?namespace=catalog&scopeRef=%2Finstance");
        ConfigureNavigation(context);
        var page = context.Render<ConnectedServiceTypeDetails>(p => p.Add(c => c.Name, "service-type"));
        page.WaitForAssertion(() => Assert.AreEqual(ResourceLoadStatus.NotFound, page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.LoadState!.Status));
        Assert.DoesNotContain("Saved service type", page.Markup);
    }

    [TestMethod]
    public async Task RefreshAuthorizationFailureClearsPreviouslyVisibleContracts()
    {
        using var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new("http://localhost/") };
        using var context = new BunitContext().WithCollectionPresentation().WithResourceListContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IConnectedServicesClient>(new ConnectedServicesApiClient(http));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/connected-service-types/service-type?namespace=catalog&scopeRef=%2Finstance");
        ConfigureNavigation(context);
        var page = context.Render<ConnectedServiceTypeDetails>(p => p.Add(c => c.Name, "service-type"));
        page.WaitForAssertion(() => StringAssert.Contains(page.Markup, "sha256:first"));
        handler.Status = HttpStatusCode.Forbidden;
        await page.InvokeAsync(() => page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.OnRefresh.InvokeAsync());
        Assert.AreEqual(ResourceLoadStatus.Forbidden, page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.LoadState!.Status);
        Assert.DoesNotContain("sha256:first", page.Markup);
        Assert.DoesNotContain("Saved service type", page.Markup);
    }

    private static void ConfigureNavigation(BunitContext context)
    {
        var module = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        module.Mode = JSRuntimeMode.Loose;
        var uri = context.Services.GetRequiredService<NavigationManager>().Uri.Split('#')[0];
        foreach (var path in new[] { "overview", "definition/identity", "definition/configuration", "access", "yaml" })
            module.Setup<string>("navigate", call => call.Arguments[0] is string value && value.EndsWith("#" + path, StringComparison.Ordinal)).SetResult(uri + "#" + path);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string? Path { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public ConnectedServiceTypeResource Value { get; set; } = new()
        {
            Uid = Guid.NewGuid(), Generation = 1, ApiVersion = ResourceApiVersions.CoreV1, Kind = "ConnectedServiceType",
            ScopeRef = ResourceScopeRef.Instance, Metadata = new() { Name = "service-type", Namespace = new("catalog") },
            Definition = new() { DisplayName = "Saved service type", PreferredVersion = "1.0.0", Versions =
                [new("1.0.0", "sha256:first", JsonSerializer.SerializeToElement(new { type = "object", title = "First" }), [], []),
                 new("2.0.0", "sha256:second", JsonSerializer.SerializeToElement(new { type = "object", title = "Second" }), [], [])] }
        };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Path = request.RequestUri!.PathAndQuery;
            var response = new HttpResponseMessage(Status) { Content = JsonContent.Create(Value) };
            response.Headers.ETag = new EntityTagHeaderValue("\"type-1\"");
            return Task.FromResult(response);
        }
    }
}
