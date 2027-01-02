using System.Net;
using System.Net.Http.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ScopedBootstrapApplicationDetailsTests
{
    [TestMethod]
    [DataRow("en-US", "Reconciliation required", "The approved inputs could not be verified.", "Review and approve a new preview to continue.")]
    [DataRow("fr-FR", "Rapprochement nécessaire", "Les entrées approuvées n’ont pas pu être vérifiées.", "Examinez et approuvez un nouvel aperçu pour continuer.")]
    public void OpensTheExactInterruptedAttemptAndPreservesPackNavigation(string locale, string status, string diagnostic, string guidance)
    {
        using var culture = new TestCultureScope(locale);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var id = Guid.NewGuid();
        var result = Result(id, scope);
        using var api = new ExactApplicationApi(id, scope, result);
        using var client = new HttpClient(api) { BaseAddress = new("http://localhost") };
        context.Services.AddSingleton<IBootstrapProfilesApiClient>(new BootstrapProfilesApiClient(client));
        var pack = $"/packs/deployments/fixture/archive/{Guid.NewGuid():D}?scopeRef={Uri.EscapeDataString(scope.Value)}";
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/settings/bootstrap/applications/{id:D}?scopeRef={Uri.EscapeDataString(scope.Value)}&from={Uri.EscapeDataString(pack)}");
        var cut = context.Render<ScopedBootstrapApplicationDetails>(parameters => parameters.Add(value => value.ApplicationId, id));

        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(cut.FindAll("li").Any(item => item.TextContent.Contains(status, StringComparison.Ordinal)));
            StringAssert.Contains(cut.Find(".validation-message").TextContent, diagnostic);
            StringAssert.Contains(cut.Find(".validation-message").TextContent, guidance);
            StringAssert.Contains(cut.Markup, "retained-schema");
            Assert.IsTrue(cut.FindAll("a[href]").Any(link => link.GetAttribute("href") == pack));
        });
        Assert.AreEqual(1, api.Reads);
    }

    [TestMethod]
    public void RejectsAnApplicationReturnedForAnotherWorkspace()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var other = ResourceScopeRef.Workspace(Guid.NewGuid());
        var id = Guid.NewGuid();
        using var api = new ExactApplicationApi(id, scope, Result(id, other));
        using var client = new HttpClient(api) { BaseAddress = new("http://localhost") };
        context.Services.AddSingleton<IBootstrapProfilesApiClient>(new BootstrapProfilesApiClient(client));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/settings/bootstrap/applications/{id:D}?scopeRef={Uri.EscapeDataString(scope.Value)}");
        var cut = context.Render<ScopedBootstrapApplicationDetails>(parameters => parameters.Add(value => value.ApplicationId, id));

        cut.WaitForAssertion(() => Assert.AreEqual(1, api.Reads));
        Assert.IsFalse(cut.Markup.Contains("retained-schema", StringComparison.Ordinal));
        Assert.IsFalse(cut.Markup.Contains("bootstrap_plan_approval_stale", StringComparison.Ordinal));
    }

    private static ScopedBootstrapApplication Result(Guid id, ResourceScopeRef scope)
    {
        var retained = new ResourceAddress(ResourceNamespace.Default, "Schema", "retained-schema");
        var deferred = new ResourceAddress(ResourceNamespace.Default, "Flow", "requested-flow");
        var effects = new BootstrapDeclarationEffect[]
        {
            new(new("retain", BootstrapDeclarativeActionKind.Retain, retained, scope, null, null, ResourceGovernance.User, [], []),
                BootstrapDeclarativeStepState.Retained, null, 1, null, DateTimeOffset.UtcNow),
            new(new("reconcile", BootstrapDeclarativeActionKind.Create, deferred, scope, null, null, null, ["retain"], []),
                BootstrapDeclarativeStepState.Uncertain, null, 1, "bootstrap_execution_reconciliation_required", null),
            new(new("approve", BootstrapDeclarativeActionKind.Create, deferred, scope, null, null, null, ["retain"], []),
                BootstrapDeclarativeStepState.AwaitingApproval, null, 1, "bootstrap_plan_approval_stale", null)
        };
        return new(id, id, scope, BootstrapApplicationSource.Manual, DateTimeOffset.UtcNow, null, BootstrapApplicationStatus.Interrupted,
            [], [], [new(string.Empty, string.Empty, retained.Kind, retained.Name, BootstrapResourceDisposition.Skip)])
        {
            Declaration = new(new string('a', 64), Guid.NewGuid(), BootstrapDeclarativeSelectionMode.DependenciesOnly,
                new(BootstrapProfileScope.Workspace, scope, null), "ollama", effects)
        };
    }

    private sealed class ExactApplicationApi(Guid id, ResourceScopeRef scope, ScopedBootstrapApplication result) : HttpMessageHandler
    {
        internal int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual($"/api/bootstrap/scoped-applications/{id:D}?scope={Uri.EscapeDataString(scope.Value)}",
                request.RequestUri!.PathAndQuery);
            Reads++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
}
