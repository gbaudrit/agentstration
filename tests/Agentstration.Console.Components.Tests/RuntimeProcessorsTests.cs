using System.Text;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class RuntimeProcessorsTests
{
    [TestMethod]
    [DataRow("en-US", "Processor settings", "Test effective rules", "Reset", "Owner")]
    [DataRow("fr-FR", "Paramètres des processeurs", "Tester les règles effectives", "Réinitialiser", "Propriétaire")]
    public async Task SwitchAndSyntheticPreviewDoNotModifyRules(string locale, string settings, string test, string reset, string owner)
    {
        using var culture = new TestCultureScope(locale);
        var client = new Client();
        using var context = CreateContext(client, new());
        var page = context.Render<RuntimeProcessors>();
        page.WaitForAssertion(() => Assert.Contains("builtin.url", page.Markup));
        Assert.IsEmpty(page.FindAll("dialog"));
        var identity = page.Find(".collection-identity");
        var link = identity.QuerySelector("a.resource-name-link")!;
        Assert.AreEqual("URL", link.TextContent.Trim());
        Assert.AreEqual("/settings/runtime-processors/builtin.url#overview", link.GetAttribute("href"));
        Assert.AreEqual("builtin.url", identity.QuerySelector(".collection-qualified-name code")?.TextContent);
        Assert.HasCount(1, identity.QuerySelectorAll("a"));
        Assert.IsNotNull(identity.QuerySelector(".collection-icon-badges .resource-owner-icon"));
        Assert.IsFalse(page.FindAll("thead th").Any(heading => heading.TextContent.Trim() == owner));
        await page.FindAll("button").First(x => x.TextContent.Trim() == settings).ClickAsync();
        Assert.AreEqual("100", page.Find("dialog input[type=number]").GetAttribute("placeholder"));
        await page.Find("[data-testid=reference-issuance]").ChangeAsync(false);
        Assert.IsFalse(client.Snapshot.IssuanceEnabled);
        await page.Find("dialog .icon-button").ClickAsync();

        await page.FindAll("button").First(x => x.TextContent.Trim() == test).ClickAsync();
        var simulator = page.Find("dialog [data-testid=rule-simulator]");
        await simulator.QuerySelector("select")!.ChangeAsync("_selection");
        await page.Find("dialog input[role=switch][aria-label=URL]").ChangeAsync(true);
        var sample = "<rss><description>" + new string('a', 138000) + "</description><link>https://example.test/one</link></rss>";
        SetupSample(context, sample);
        await page.Find("[data-testid=rule-simulator] .button-primary").ClickAsync();
        Assert.AreEqual(sample, client.Request?.Input);
        CollectionAssert.AreEqual(new[] { "builtin.url" }, client.Request?.SelectedRuleIds?.ToArray());
        await page.FindAll("dialog button").First(x => x.TextContent.Trim() == reset).ClickAsync();
        Assert.AreEqual("", page.Find("textarea:not([readonly])").TextContent);
        Assert.IsEmpty(client.Snapshot.Local.Policies);
    }

    [TestMethod]
    public async Task ReadOnlyActorCanInspectTheSwitchWithoutChangingIt()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(new(), new()
        {
            Permissions = new HashSet<string>(StringComparer.Ordinal) { AuthorizationPermissions.ResourcesRead }
        });
        var page = context.Render<RuntimeProcessors>();
        await page.FindAll("button").First(x => x.TextContent.Trim() == "Processor settings").ClickAsync();
        Assert.IsTrue(page.Find("[data-testid=reference-issuance]").HasAttribute("disabled"));
        Assert.IsTrue(page.Find("[data-limit=MaximumInputLength]").HasAttribute("disabled"));
        Assert.Contains("builtin.url", page.Markup);
    }

    [TestMethod]
    public async Task InstanceCanSaveAndClearOneLimitOverride()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new Client();
        using var context = CreateContext(client, new());
        var page = context.Render<RuntimeProcessors>();
        await page.FindAll("button").First(button => button.TextContent.Trim() == "Processor settings").ClickAsync();
        var limits = "[data-testid=reference-processing-limits]";
        await page.Find(limits + " button.panel-disclosure").ClickAsync();
        var field = limits + " [data-limit=MaximumInputLength]";
        Assert.AreEqual(client.Snapshot.DeploymentLimits.MaximumInputLength.ToString(System.Globalization.CultureInfo.CurrentCulture), page.Find(field).GetAttribute("placeholder"));
        await page.Find(field).ChangeAsync("200000");
        await page.Find("dialog .form-actions .button-primary").ClickAsync();
        Assert.AreEqual(200000, client.Snapshot.Local.LimitOverrides[ReferenceProcessingLimit.MaximumInputLength]);
        await page.Find(field).ChangeAsync("");
        await page.Find("dialog .form-actions .button-primary").ClickAsync();
        Assert.IsEmpty(client.Snapshot.Local.LimitOverrides);
    }

    [TestMethod]
    public async Task RuleDetailCanRunTheSavedRuleInIsolation()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new Client();
        using var context = CreateContext(client, new());
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/settings/runtime-processors/builtin.url#execution");
        var page = context.Render<RuntimeProcessors>(parameters => parameters.Add(value => value.RuleId, "builtin.url"));

        page.WaitForElement("[data-testid=runtime-processor-rule] [data-testid=rule-simulator]");
        Assert.IsEmpty(page.FindAll("dialog"));
        SetupSample(context, "https://example.test/rule");
        await page.Find("[data-testid=rule-simulator] .button-primary").ClickAsync();
        Assert.AreEqual("builtin.url", client.Request?.RuleId);
        Assert.IsNull(client.Request?.SelectedRuleIds);
    }

    [TestMethod]
    public async Task DisableAllLeavesImposedOptionsOnAndResetClearsTheRunSelection()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(new(), new());
        var scope = ResourceScopeRef.Instance;
        ModelInputOverrides? value = null;
        var panel = context.Render<ModelInputOverrideFields>(parameters => parameters
            .Add(component => component.Scope, scope)
            .Add(component => component.LoadOptions, _ => Task.FromResult(new ModelInputOverrideCatalog(scope,
                [new("references", null, false, true), new("builtin.url", "URL", true, true), new("builtin.uuid", "UUID", true, false)])))
            .Add(component => component.ValueChanged, selected => value = selected));
        await panel.Find("button").ClickAsync();
        Assert.IsTrue(panel.Find("input[aria-label=URL]").HasAttribute("disabled"));
        await panel.FindAll("button").First(button => button.TextContent.Trim() == "Disable all optional items").ClickAsync();
        Assert.IsNotNull(value);
        CollectionAssert.AreEqual(new[] { "builtin.uuid" }, value.DisabledRules.ToArray());
        Assert.IsEmpty(value.DisabledProcessors);
        panel.Render(parameters => parameters.Add(component => component.Value, value));
        await panel.FindAll("button").First(button => button.TextContent.Trim() == "Use saved settings").ClickAsync();
        Assert.IsNull(value);
    }

    private static BunitContext CreateContext(Client client, ResourceListContextProvider provider)
    {
        var context = new BunitContext().WithCollectionPresentation().WithResourceListContext(provider);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IReferencePoliciesClient>(client);
        return context;
    }

    private static void SetupSample(BunitContext context, string input)
    {
        var module = context.JSInterop.SetupModule("./_content/Agentstration.Console.Components/reference-simulation.js");
        module.Setup<RuntimeProcessors.SampleTransfer>("readReferenceSample", _ => true)
            .SetResult(new(new SampleStream(Encoding.UTF8.GetBytes(input))));
    }

    private sealed class SampleStream(byte[] bytes) : IJSStreamReference
    {
        public long Length => bytes.LongLength;
        public ValueTask<Stream> OpenReadStreamAsync(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.IsTrue(Length <= maxAllowedSize);
            return ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Client : IReferencePoliciesClient
    {
        public ReferenceSimulationRequest? Request { get; private set; }
        public ReferencePolicySnapshot Snapshot { get; private set; } = new(ResourceScopeRef.Instance, "revision", new(), true,
            [new(new("builtin.url", "URL", "test"), ResourceScopeRef.Instance, new(true, null, "default_on"),
                new Dictionary<ReferenceOrigin, ReferenceDecision>())],
            [new("references", 100, new(true, null, "default_on"), new Dictionary<ReferenceOrigin, ReferenceDecision>(), null)]);
        public Task<ReferencePolicySnapshot> ReadAsync(CancellationToken ct) => Task.FromResult(Snapshot);
        public Task<ModelInputOverrideCatalog> ReadExecutionOptionsAsync(CancellationToken ct) =>
            Task.FromResult(new ModelInputOverrideCatalog(Snapshot.Scope, []));
        public Task<ReferencePolicySnapshot> WriteAsync(ReferencePolicyChange change, CancellationToken ct)
        {
            Snapshot = Snapshot with { Local = change.Local, IssuanceEnabled = change.Local.IssuanceEnabled };
            return Task.FromResult(Snapshot);
        }
        public Task<ReferenceSimulationResult> SimulateAsync(ReferenceSimulationRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new ReferenceSimulationResult(Snapshot.Revision, request.Input, false, false, [], []));
        }
    }
}
