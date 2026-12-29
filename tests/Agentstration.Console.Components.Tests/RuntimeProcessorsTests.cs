using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class RuntimeProcessorsTests
{
    [TestMethod]
    [DataRow("en-US", "Suspend new references", "Test effective rules", "Reset")]
    [DataRow("fr-FR", "Suspendre les nouvelles références", "Tester les règles effectives", "Réinitialiser")]
    public async Task SwitchAndSyntheticPreviewDoNotModifyRules(string locale, string suspend, string test, string reset)
    {
        using var culture = new TestCultureScope(locale);
        var client = new Client();
        using var context = CreateContext(client, new());
        var page = context.Render<RuntimeProcessors>();
        page.WaitForAssertion(() => Assert.Contains("builtin.url", page.Markup));
        Assert.AreEqual("100", page.Find("input[type=number]").GetAttribute("placeholder"));
        await page.FindAll("button").First(x => x.TextContent.Trim() == suspend).ClickAsync();
        Assert.IsFalse(client.Snapshot.IssuanceEnabled);
        await page.FindAll("button").First(x => x.TextContent.Trim() == test).ClickAsync();
        var textarea = page.Find("textarea:not([readonly])");
        await textarea.InputAsync("https://example.test/one");
        await page.Find("[data-testid=rule-simulator] .button-primary").ClickAsync();
        Assert.AreEqual("https://example.test/one", client.Sample);
        await page.FindAll("button").First(x => x.TextContent.Trim() == reset).ClickAsync();
        Assert.IsEmpty(page.FindAll("textarea"));
        Assert.IsEmpty(client.Snapshot.Local.Policies);
    }

    [TestMethod]
    public void ReadOnlyActorCanInspectTheSwitchWithoutChangingIt()
    {
        using var context = CreateContext(new(), new()
        {
            Permissions = new HashSet<string>(StringComparer.Ordinal) { AuthorizationPermissions.ResourcesRead }
        });
        var page = context.Render<RuntimeProcessors>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Find("[data-testid=processor-settings] button").HasAttribute("disabled")));
        Assert.Contains("builtin.url", page.Markup);
    }

    private static BunitContext CreateContext(Client client, ResourceListContextProvider provider)
    {
        var context = new BunitContext().WithCollectionPresentation().WithResourceListContext(provider);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IReferencePoliciesClient>(client);
        return context;
    }

    private sealed class Client : IReferencePoliciesClient
    {
        public string? Sample { get; private set; }
        public ReferencePolicySnapshot Snapshot { get; private set; } = new(ResourceScopeRef.Instance, "revision", new(), true,
            [new(new("builtin.url", "URL", "test"), ResourceScopeRef.Instance, new(true, null, "default_on"),
                new Dictionary<ReferenceOrigin, ReferenceDecision>())],
            [new("references", 100, new(true, null, "default_on"), new Dictionary<ReferenceOrigin, ReferenceDecision>(), null)]);
        public Task<ReferencePolicySnapshot> ReadAsync(CancellationToken ct) => Task.FromResult(Snapshot);
        public Task<ReferencePolicySnapshot> WriteAsync(ReferencePolicyChange change, CancellationToken ct)
        {
            Snapshot = Snapshot with { Local = change.Local, IssuanceEnabled = change.Local.IssuanceEnabled };
            return Task.FromResult(Snapshot);
        }
        public Task<ReferenceSimulationResult> SimulateAsync(ReferenceSimulationRequest request, CancellationToken ct)
        {
            Sample = request.Input;
            return Task.FromResult(new ReferenceSimulationResult(Snapshot.Revision, request.Input, false, false, [], []));
        }
    }
}
