using System.Net;
using System.Net.Http.Json;
using Agentstration.Api.Contracts;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Models;
using Agentstration.Models.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Bootstrap;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed partial class BootstrapProgressComponentTests
{
    private const string FoundryChat = "Agentstration:Bootstrap:Parameters:NantesFoundryChatModel";
    private const string FoundryClassification = "Agentstration:Bootstrap:Parameters:NantesFoundryClassificationModel";
    private const string OllamaModel = "Agentstration:Bootstrap:Parameters:NantesOllamaModel";

    [TestMethod]
    public async Task FixedEchoUsesOnlyTheDestinationStepAndNeverReadsProviderModels()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new StubClient { MixedCatalog = true, WorkspaceProfile = new("echo", "Echo", null, BootstrapProfileScope.Workspace, 2, 2, new string('a', 64), []) };
        using var provider = new InfrastructureModelsHandler();
        using var http = new HttpClient(provider) { BaseAddress = new("https://agentstration.test/") };
        using var context = Context(client, application: false);
        context.Services.AddSingleton<IModelProvidersClient>(new ModelProvidersApiClient(http));
        var page = context.Render<BootstrapProfiles>();
        await page.InvokeAsync(() => page.Find("[data-profile-name='echo']").ChangeAsync(new() { Value = true }));

        page.WaitForAssertion(() =>
        {
            var steps = page.FindAll("[data-wizard-step]").Select(step => step.GetAttribute("data-wizard-step")).ToArray();
            CollectionAssert.AreEqual(new[] { "destination" }, steps, $"Observed steps: {string.Join(", ", steps)}");
        });
        Assert.IsEmpty(page.FindAll("[data-testid='bootstrap-infrastructure-variant']"));
        await page.InvokeAsync(() => page.Find("[data-target-profile='echo']").ChangeAsync(new() { Value = StubClient.WorkspaceId.ToString("D") }));
        await page.InvokeAsync(() => page.Find("[data-testid='bootstrap-profile-preview']").ClickAsync(new()));
        Assert.AreEqual(1, client.Previews);
        Assert.IsNull(client.LastSelection?.Variant);
        Assert.IsEmpty(client.LastSelection?.Inputs ?? []);
        Assert.IsEmpty(provider.Requests);
    }

    [TestMethod]
    [DataRow("en-US", "Tool-enabled chat", "JSON classification")]
    [DataRow("fr-FR", "Conversation avec outils", "Classification JSON")]
    public void ConfigurableWorkspaceReadsOnlyTheActiveProviderAndPreservesCompatibleChoices(
        string locale, string toolChat, string classification)
    {
        using var culture = new TestCultureScope(locale);
        var client = new StubClient { MixedCatalog = true, WorkspaceProfile = NantesProfile("workspace") };
        using var provider = new InfrastructureModelsHandler();
        using var http = new HttpClient(provider) { BaseAddress = new("https://agentstration.test/") };
        using var context = Context(client, application: false);
        context.Services.AddSingleton<IModelProvidersClient>(new ModelProvidersApiClient(http));
        var page = context.Render<BootstrapProfiles>();
        page.Find("[data-profile-name='workspace']").Change(true);
        page.Find("[data-target-profile='workspace']").Change(StubClient.WorkspaceId.ToString("D"));
        page.Find("[data-wizard-step='infrastructure']").Click();
        Assert.IsTrue(page.WaitForElement("[data-testid='bootstrap-profile-preview']").HasAttribute("disabled"));
        Assert.IsEmpty(provider.Requests);

        page.Find("[data-testid='bootstrap-infrastructure-variant']").Change("foundry");
        var tool = Configuration(page, FoundryChat);
        var json = Configuration(page, FoundryClassification);
        CollectionAssert.AreEquivalent(new[] { "", "both", "tools-only" }, OptionValues(tool));
        CollectionAssert.AreEquivalent(new[] { "", "both", "json-only", "schema-only" }, OptionValues(json));
        Assert.Contains(toolChat, page.FindAll("[data-testid='bootstrap-infrastructure-role']")[0].TextContent);
        Assert.Contains(classification, page.FindAll("[data-testid='bootstrap-infrastructure-role']")[1].TextContent);
        Assert.AreEqual(("foundry", ResourceScopeRef.Workspace(StubClient.WorkspaceId).Value), provider.Requests.Single());
        tool.Change("both");
        json.Change("both");

        page.Find("[data-testid='bootstrap-infrastructure-variant']").Change("ollama");
        CollectionAssert.AreEqual(new[] { "", "both" }, OptionValues(Configuration(page, OllamaModel)));
        Assert.AreEqual(("bootstrap-ollama", ResourceScopeRef.Workspace(StubClient.WorkspaceId).Value), provider.Requests[^1]);
        Assert.IsEmpty(page.FindAll($"[data-configuration='{FoundryChat}']"));

        page.Find("[data-testid='bootstrap-infrastructure-variant']").Change("foundry");
        Assert.AreEqual("both", Configuration(page, FoundryChat).GetAttribute("value"));
        Assert.AreEqual("both", Configuration(page, FoundryClassification).GetAttribute("value"));
        provider.Revoked = true;
        page.Find("[data-testid='bootstrap-profile-preview']").Click();
        Assert.AreEqual(0, client.Previews);
        Assert.IsEmpty(page.FindAll("[data-testid='bootstrap-infrastructure-role']"));
        Assert.IsNotEmpty(page.FindAll("[role='alert']"));
        Assert.IsTrue(page.Find("[data-testid='bootstrap-profile-preview']").HasAttribute("disabled"));

        provider.Revoked = false;
        page.FindAll("button").Single(button => button.TextContent.Trim() == (locale == "fr-FR" ? "Vérifier à nouveau les modèles" : "Check models again")).Click();
        page.WaitForAssertion(() => Assert.IsFalse(page.Find("[data-testid='bootstrap-profile-preview']").HasAttribute("disabled")));
        page.Find("[data-testid='bootstrap-profile-preview']").Click();
        Assert.AreEqual(1, client.Previews);
        Assert.AreEqual("foundry", client.LastSelection?.Variant);
        Assert.AreEqual(StubClient.WorkspaceId, client.LastSelection?.Target?.WorkspaceId);
        var inputs = client.LastSelection!.Inputs!;
        CollectionAssert.AreEquivalent(new[] { FoundryChat, FoundryClassification }, inputs.Select(input => input.Configuration).ToArray());
        Assert.IsTrue(inputs.All(input => input.Kind == "literal" && input.Literal?.GetString() == "both"));
        Assert.AreEqual(1, provider.Requests.Count(request => request.Provider == "bootstrap-ollama"));
        Assert.AreEqual(0, client.Submissions);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public void NantesBindsASelectedModelProviderAtTheDestinationScope(bool direct, bool prospective)
    {
        using var culture = new TestCultureScope("en-US");
        const string binding = "model-provider";
        var saved = NantesProfile("nantes");
        var summary = saved with
        {
            Bindings = [new(binding, BootstrapBindingTargetKind.ModelProvider, "Model Provider", null, Required: true)],
            Infrastructure = saved.Infrastructure! with
            {
                Variants = saved.Infrastructure.Variants.Select(variant => variant with
                { ProviderContributionId = variant.Name == "foundry" ? "microsoft-foundry" : "ollama" }).ToArray()
            },
            InfrastructureModelInputs = saved.InfrastructureModelInputs!.Select(input => input with { Provider = null, ProviderBinding = binding }).ToArray()
        };
        var local = summary with { Name = "rss-2-0-complete", Version = "2.0.2", RequiresDeclarativePlan = true };
        var client = new StubClient { MixedCatalog = true, PackSummary = summary, WorkspaceProfile = direct ? local : null };
        using var provider = new InfrastructureModelsHandler();
        using var http = new HttpClient(provider) { BaseAddress = new("https://agentstration.test/") };
        using var context = Context(client, application: false);
        context.Services.AddSingleton<IModelProvidersClient>(new ModelProvidersApiClient(http));
        var archive = new PackArchivePin(new("agentstration", "nantes"), "1.0.0", "sha256:" + new string('a', 64));
        var packProfile = new PackAvailableProfile(new(new("agentstration.nantes"), "nantes", "1.0.0"), "nantes/profile.json", summary.Digest, 2);
        var version = new PackAvailableVersion(archive, [packProfile], Guid.NewGuid());
        if (!direct)
            context.Services.GetRequiredService<NavigationManager>().NavigateTo(PackProfileNavigation.ForBootstrap(version, packProfile, null));
        var page = context.Render<BootstrapProfiles>();
        if (direct) page.Find("[data-profile-name='rss-2-0-complete']").Change(true);
        const string prefix = "[data-testid='bootstrap-workspace-destination-";
        if (prospective)
        {
            page.Find(prefix + "open']").Click();
            page.Find(prefix + "tenant']").Change(StubClient.TenantId.ToString("D"));
            page.Find(prefix + "name']").Input("future");
            page.Find(prefix + "display-name']").Input("Future Nantes");
            page.Find(prefix + "check']").Click();
            page.WaitForElement(prefix + "summary']");
        }
        else page.Find("[data-target-profile='rss-2-0-complete']").Change(StubClient.WorkspaceId.ToString("D"));
        page.Find("[data-wizard-step='infrastructure']").Click();
        page.WaitForElement("[data-testid='bootstrap-infrastructure-variant']").Change(prospective ? "foundry" : "ollama");
        Assert.IsEmpty(provider.Requests);
        var dropdown = page.Find("[data-testid='bootstrap-infrastructure-provider']");
        var option = dropdown.QuerySelectorAll("option").Single(item => item.GetAttribute("value")?.StartsWith("/instance", StringComparison.Ordinal) == true);
        var providerName = prospective ? "team-foundry" : "nantes-ollama";
        var scope = prospective ? ResourceScopeRef.Tenant(StubClient.TenantId) : ResourceScopeRef.Workspace(StubClient.WorkspaceId);
        Assert.AreEqual(scope.Value, provider.ProviderListScopes.Single());
        dropdown.Change(option.GetAttribute("value"));
        Assert.AreEqual((providerName, scope.Value), provider.Requests.Single());
        Configuration(page, prospective ? FoundryChat : OllamaModel).Change("both");
        if (prospective) Configuration(page, FoundryClassification).Change("both");
        page.Find("[data-testid='bootstrap-profile-preview']").Click();
        Assert.AreEqual(prospective ? null : StubClient.WorkspaceId, client.LastSelection?.Target?.WorkspaceId);
        var selected = client.LastSelection!.Bindings!.Single();
        Assert.AreEqual(direct ? local.Name : summary.Name, selected.Profile);
        Assert.AreEqual(binding, selected.Name);
        Assert.AreEqual(new ResourceReference(providerName, ResourceScopeRef.Instance, new("shared")), selected.Target);
        Assert.AreEqual(prospective ? "future" : null, client.LastSelection?.DeclarativePlanOptions?.PlannedWorkspace?.Name);
        Assert.AreEqual(prospective ? StubClient.TenantId : null, client.LastSelection?.DeclarativePlanOptions?.PlannedWorkspace?.TenantId);
        Assert.AreEqual(prospective ? "foundry" : "ollama", client.LastSelection?.Variant);
        var pin = client.LastSelection!.Composition!.Profiles.Single();
        if (direct)
        {
            Assert.AreEqual(local.Name, pin.LocalProfile);
            Assert.AreEqual(local.Version, pin.Version);
            Assert.AreEqual(local.Digest, pin.Digest);
        }
        else Assert.AreEqual(archive, pin.Pack?.Selection.Archive);
        Assert.IsTrue(client.LastSelection.Inputs!.All(input => input.Profile == (direct ? local.Name : summary.Name)));
        Assert.AreEqual(0, client.Submissions);
    }

    private static AngleSharp.Dom.IElement Configuration(IRenderedComponent<BootstrapProfiles> page, string key) =>
        page.WaitForElement($"[data-configuration='{key}']");

    private static string[] OptionValues(AngleSharp.Dom.IElement select) =>
        select.QuerySelectorAll("option").Select(option => option.GetAttribute("value")!).ToArray();

    private static BootstrapProfileSummary NantesProfile(string name)
    {
        BootstrapInfrastructureModelRole[] roles =
        [
            new(BootstrapModelRole.ToolChat, new("nantes-tool-chat")),
            new(BootstrapModelRole.JsonClassification, new("nantes-json-classifier"))
        ];
        var foundry = new ResourceReference("foundry", ResourceScopeRef.Instance, ResourceNamespace.Default);
        var ollama = new ResourceReference("bootstrap-ollama", ResourceScopeRef.Instance, ResourceNamespace.Default);
        return new(name, "Nantes", null, BootstrapProfileScope.Workspace, 2, 2, new string('b', 64), [])
        {
            Infrastructure = new([new("ollama", ["ollama.yaml"], roles), new("foundry", ["foundry.yaml"], roles)]),
            InfrastructureModelInputs =
            [
                new("ollama", BootstrapModelRole.ToolChat, ollama, OllamaModel, null, null, null),
                new("ollama", BootstrapModelRole.JsonClassification, ollama, OllamaModel, null, null, "JsonObject"),
                new("foundry", BootstrapModelRole.ToolChat, foundry, FoundryChat, null, null, null),
                new("foundry", BootstrapModelRole.JsonClassification, foundry, FoundryClassification, null, null, "JsonObject")
            ]
        };
    }

    private sealed class InfrastructureModelsHandler : HttpMessageHandler
    {
        public List<(string Provider, string Scope)> Requests { get; } = [];
        public List<string> ProviderListScopes { get; } = [];
        public bool Revoked { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.IsNotNull(request.RequestUri);
            var path = request.RequestUri.AbsolutePath.Split('/');
            var scope = request.Headers.GetValues("X-Agentstration-Context").Single();
            if (path[^1] == "modelproviders")
            {
                ProviderListScopes.Add(scope);
                ModelProviderResponse[] providers = [Provider("nantes-ollama", "ollama"), Provider("team-foundry", "microsoft-foundry")];
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ValueResponse<ModelProviderResponse>(providers)) });
            }
            Assert.AreEqual("models", path[^1]);
            Requests.Add((path[^2], scope));
            if (Revoked) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            AvailableModelResponse[] models =
            [
                Model("both", true, ModelStructuredOutputFormat.JsonObject),
                Model("tools-only", true, null),
                Model("json-only", false, ModelStructuredOutputFormat.JsonObject),
                Model("schema-only", false, ModelStructuredOutputFormat.JsonSchema),
                Model("old", true, ModelStructuredOutputFormat.JsonObject) with { Status = "unavailable" }
            ];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ValueResponse<AvailableModelResponse>(models)) });
        }

        private static ModelProviderResponse Provider(string name, string contribution) => new(name, name,
            new(name, "aep", contribution, contribution, "default", "test", "available", null, 1), "shared", ResourceScopeRef.Instance);

        private static AvailableModelResponse Model(string name, bool tools, ModelStructuredOutputFormat? format) => new(name, name, "available",
            new ModelSpecification
            {
                Features = new()
                {
                    Tools = tools ? new() { Support = ModelFeatureSupport.Native } : null,
                    StructuredOutput = format is { } output ? new()
                    {
                        Support = ModelFeatureSupport.Native,
                        Formats = new Dictionary<ModelStructuredOutputFormat, ModelStructuredOutputFormatSpecification> { [output] = new() }
                    } : null
                }
            });
    }

    [TestMethod]
    [DataRow("en-US", "View YAML files", "Profile file")]
    [DataRow("fr-FR", "Voir les fichiers YAML", "Fichier du profil")]
    public void OriginalProfileYamlIsLoadedOnDemandAndRemainsReadOnly(string cultureName, string button, string fileLabel)
    {
        using var culture = new TestCultureScope(cultureName);
        var api = new StubClient();
        using var context = Context(api, application: false);
        var cut = context.Render<BootstrapProfileSourceViewer>(p => p.Add(x => x.Profile, "nantes-alertes"));
        Assert.AreEqual(0, api.FileReads);
        cut.Find("button").Click();
        cut.WaitForAssertion(() => Assert.AreEqual("kind: BootstrapProfile", cut.Find("textarea").GetAttribute("value")));
        Assert.IsTrue(cut.Find("textarea").HasAttribute("readonly"));
        StringAssert.Contains(cut.Markup, button);
        StringAssert.Contains(cut.Markup, fileLabel);
        Assert.AreEqual(2, api.FileReads);
        cut.Render(p => p.Add(x => x.Profile, "another-profile"));
        Assert.AreEqual(0, cut.FindAll("textarea").Count);
    }

    [TestMethod]
    [DataRow("en-US", "Required version", "Required by resource")]
    [DataRow("fr-FR", "Version attendue", "Requise par la ressource")]
    public void MissingContributionShowsItsExactSelectorAndConsumer(string cultureName, string versionLabel, string consumerLabel)
    {
        using var culture = new TestCultureScope(cultureName);
        using var context = Context(new StubClient(), application: false);
        var cut = context.Render<BootstrapDependencyDetails>(p => p
            .Add(x => x.Dependency, new("agentstration.extensions.postgresql", "StorageType", "postgresql.jsonb", "1.0.0", null, "Storage", "nantes-alertes-jsonb"))
            .Add(x => x.Reason, "contribution_unavailable"));
        foreach (var value in new[] { versionLabel, consumerLabel, "StorageType", "postgresql.jsonb", "1.0.0", "Storage/nantes-alertes-jsonb" })
            StringAssert.Contains(cut.Find("[data-testid='bootstrap-dependency-details']").TextContent, value);
    }

    [TestMethod]
    public void SourceReadFailuresExposeNoTransportDetailsAndCanBeRetried()
    {
        var api = new StubClient { FailFiles = true };
        using var context = Context(api, application: false);
        var cut = context.Render<BootstrapProfileSourceViewer>(p => p.Add(x => x.Profile, "nantes-alertes"));
        cut.Find("button").Click();
        cut.WaitForAssertion(() => Assert.AreEqual(1, cut.FindAll("[role='alert']").Count));
        Assert.DoesNotContain("private-transport-sentinel", cut.Markup, StringComparison.Ordinal);
        Assert.AreEqual(0, cut.FindAll("textarea").Count);
        api.FailFiles = false;
        cut.Find(".button-secondary").Click();
        cut.WaitForAssertion(() => Assert.AreEqual("kind: BootstrapProfile", cut.Find("textarea").GetAttribute("value")));
        Assert.AreEqual(0, cut.FindAll("[role='alert']").Count);
    }

    [TestMethod]
    public void DeniedYamlKeepsTheExactProfileDigestAndDisplaysNoFile()
    {
        var client = new StubClient { DenyFiles = true };
        using var context = Context(client, application: false);
        var cut = context.Render<BootstrapProfileSourceViewer>(p => p.Add(value => value.Profile, "fixture")
            .Add(value => value.ExpectedDigest, "selected-digest"));
        Assert.AreEqual("false", cut.Find("button").GetAttribute("aria-expanded"));

        cut.Find("button").Click();

        Assert.AreEqual("true", cut.Find("button").GetAttribute("aria-expanded"));
        Assert.AreEqual("selected-digest", client.LastFileRequest?.ExpectedDigest);
        Assert.HasCount(1, cut.FindAll("[role='alert']"));
        Assert.HasCount(0, cut.FindAll("textarea"));
    }

    [TestMethod]
    [DataRow("en-US", "Waiting for a Worker", "View discovery Flow Run")]
    [DataRow("fr-FR", "En attente d’un Worker", "Voir l’exécution de la découverte")]
    public void DiscoveryWaitUsesLocalizedDurableStageAndLogicalRunContext(string cultureName, string stage, string link)
    {
        using var culture = new TestCultureScope(cultureName);
        using var context = Context(new StubClient());
        var application = new BootstrapApplicationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Metadata = new() { Name = "discovery" },
            Definition = new()
            {
                Profiles = ["nantes-alertes"],
                CurrentResource = new("nantes-alertes", "60.yaml", "ConnectedServiceOperationDiscovery", "nantes", BootstrapResourceDisposition.Create),
                Operation = new("waiting_worker", DateTimeOffset.UnixEpoch, "flowrun-discovery")
            }
        };
        var cut = context.Render<BootstrapApplicationProgress>(p => p.Add(x => x.Application, application));
        StringAssert.Contains(cut.Find("[data-testid='bootstrap-operation-stage']").TextContent, stage);
        var anchor = cut.Find("[data-testid='bootstrap-operation-stage'] a");
        Assert.AreEqual(link, anchor.TextContent);
        Assert.AreEqual("/flow-runs/flowrun-discovery?context=%2Finstance", anchor.GetAttribute("href"));
        Assert.HasCount(0, cut.FindAll("[data-testid='bootstrap-operation-stage'] progress"));
    }

    [TestMethod]
    [DataRow("en-US", "Awaiting provider", "Created", "Updated", "Unlisted", "Deleted", "Already present")]
    [DataRow("fr-FR", "En attente du fournisseur", "Créées", "Mises à jour", "Dérépertoriées", "Supprimées", "Déjà présentes")]
    public async Task DeclarativeProgressUsesTheJournalAndKeepsTotalsWhileInspecting(
        string locale, string waiting, string created, string updated, string unlisted, string deleted, string retained)
    {
        using var culture = new TestCultureScope(locale);
        using var context = Context(new StubClient());
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var id = Guid.NewGuid();
        var actions = Enumerable.Range(1, 30).Select(index => new BootstrapDeclarativePlanAction("parameter-" + index,
            index switch
            {
                2 => BootstrapDeclarativeActionKind.Retain,
                3 or 6 => BootstrapDeclarativeActionKind.Update,
                4 or 7 => BootstrapDeclarativeActionKind.Unlist,
                5 or 8 => BootstrapDeclarativeActionKind.Delete,
                _ => BootstrapDeclarativeActionKind.Create
            },
            new(ResourceNamespace.Default, "Parameter", "parameter-" + index), owner, null, null, null, [], ["profile:fixture"])).ToArray();
        BootstrapDeclarativeStepState[] states =
        [
            BootstrapDeclarativeStepState.Committed, BootstrapDeclarativeStepState.Retained,
            BootstrapDeclarativeStepState.Committed, BootstrapDeclarativeStepState.Committed, BootstrapDeclarativeStepState.Committed
        ];
        var journal = actions.Select((action, index) => new BootstrapDeclarativeStep(action.Id, action.Id,
            index < states.Length ? states[index] : index == 28 ? BootstrapDeclarativeStepState.AwaitingProvider : BootstrapDeclarativeStepState.Pending,
            index == 28 ? 1 : 0)).ToArray();
        var plan = new BootstrapDeclarativePlan("agentstration-bootstrap-application-plan-v1", new string('b', 64), Guid.NewGuid(),
            BootstrapDeclarativeSelectionMode.Explicit, new(BootstrapProfileScope.Workspace, owner, null), null, 30, [], actions, []);
        var application = new BootstrapApplicationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = BootstrapKinds.BootstrapApplication,
            Metadata = new() { Name = id.ToString("N") },
            ScopeRef = owner,
            Definition = new() { DeclarativeExecution = new(id, plan, journal) }
        };
        var cut = context.Render<BootstrapApplicationProgress>(parameters => parameters.Add(value => value.Application, application));
        Assert.Contains(waiting, cut.Find("[data-testid=bootstrap-journal-active-operation]").TextContent);
        Assert.Contains("parameter-29", cut.Find("[data-progress-current='true']").TextContent);
        Assert.AreEqual("30", cut.Find("progress").GetAttribute("max"));
        Assert.AreEqual("5", cut.Find("progress").GetAttribute("value"));
        Assert.AreEqual("5/30 · fixture", cut.Find(".step-progress-summary").TextContent.Trim());
        var metrics = cut.FindAll(".bootstrap-application-metrics .metric-card").ToDictionary(
            card => card.QuerySelector(".metric-label")!.TextContent.Trim(), card => card.QuerySelector("strong")!.TextContent.Trim());
        Assert.AreEqual("1", metrics[created]);
        Assert.AreEqual("1", metrics[updated]);
        Assert.AreEqual("1", metrics[unlisted]);
        Assert.AreEqual("1", metrics[deleted]);
        Assert.AreEqual("1", metrics[retained]);

        await cut.InvokeAsync(cut.FindComponent<StepProgress>().Instance.PauseFollowingAsync);
        cut.Find("input[type=search]").Input("parameter-11");
        Assert.HasCount(1, cut.FindAll("[data-testid=bootstrap-application-resource]"));
        Assert.AreEqual("30", cut.Find("progress").GetAttribute("max"));
        Assert.AreEqual("5", cut.Find("progress").GetAttribute("value"));
        cut.Find(".step-progress-follow").Click();
        Assert.Contains("parameter-29", cut.Find("[data-progress-current='true']").TextContent);
    }

    [TestMethod]
    public async Task FollowingTracksTheActiveResourcePageAndTerminalFailureWithoutStealingManualInspection()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = Context(new StubClient());
        var plan = Enumerable.Range(1, 60).Select(index => new BootstrapPlannedResource("batch", index + ".yaml", "Parameter", "parameter-" + index)).ToArray();
        var application = new BootstrapApplicationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Metadata = new() { Name = "follow" },
            Definition = new()
            {
                Profiles = ["batch"],
                TotalResources = 60,
                ResourcePlan = plan,
                CurrentResource = new("batch", "41.yaml", "Parameter", "parameter-41", BootstrapResourceDisposition.Create)
            }
        };
        var cut = context.Render<BootstrapApplicationProgress>(p => p.Add(x => x.Application, application));
        StringAssert.Contains(cut.Find("[data-progress-current='true']").TextContent, "parameter-41");
        Assert.HasCount(25, cut.FindAll("[data-testid='bootstrap-application-resource']"));
        application = application with
        {
            Definition = application.Definition with
            {
                CurrentResource = null,
                Resources = plan.Take(41).Select(row => new BootstrapAppliedResource(row.Profile, row.Location, row.Kind, row.Name, BootstrapResourceDisposition.Create)).ToArray()
            }
        };
        cut.Render(p => p.Add(x => x.Application, application));
        StringAssert.Contains(cut.Find("[data-progress-current='true']").TextContent, "parameter-41");
        await cut.InvokeAsync(cut.FindComponent<StepProgress>().Instance.PauseFollowingAsync);
        cut.Find("input[type='search']").Input("parameter-26");
        application = application with { Definition = application.Definition with { CurrentResource = new("batch", "52.yaml", "Parameter", "parameter-52", BootstrapResourceDisposition.Create) } };
        cut.Render(p => p.Add(x => x.Application, application));
        StringAssert.Contains(cut.Markup, "parameter-26");
        cut.Find(".step-progress-follow").Click();
        StringAssert.Contains(cut.Find("[data-progress-current='true']").TextContent, "parameter-52");
        var failure = new BootstrapFailure("validation", "data_source_profile_not_published", "test-log-reference");
        application = application with
        {
            Definition = application.Definition with
            {
                Status = BootstrapApplicationStatus.PartiallyApplied,
                CurrentResource = null,
                Failure = failure,
                ResourcePlan = [.. plan, new("next", "failure.yaml", "DataSourceProfile", "failed-profile")],
                Resources = [.. plan.Select(row => new BootstrapAppliedResource(row.Profile, row.Location, row.Kind, row.Name, BootstrapResourceDisposition.Create)),
                new("next", "failure.yaml", "DataSourceProfile", "failed-profile", BootstrapResourceDisposition.Failed, "PRIVATE-ERROR-BODY") { Failure = failure }]
            }
        };
        cut.Render(p => p.Add(x => x.Application, application));
        StringAssert.Contains(cut.Find("[role='tabpanel']").TextContent, "data_source_profile_not_published");
        StringAssert.Contains(cut.Markup, "test-log-reference");
        Assert.IsFalse(cut.Markup.Contains("PRIVATE-ERROR-BODY", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("en-US", "Processed 1 of 512 resources", "Created", "Resource 2:")]
    [DataRow("fr-FR", "1 ressources traitées sur 512", "Créées", "Ressource 2 :")]
    public void ReloadResumesPersistedProgressWithoutSubmittingAgain(string locale, string progress, string created, string current)
    {
        using var culture = new TestCultureScope(locale);
        var client = new StubClient();
        using var context = Context(client);
        var rendered = context.Render<BootstrapProfiles>();
        rendered.WaitForAssertion(() =>
        {
            var panel = rendered.Find("[data-testid='bootstrap-application-progress']");
            StringAssert.Contains(panel.TextContent, progress);
            Assert.AreEqual("1", panel.QuerySelector(".metric-card strong")?.TextContent.Trim());
            StringAssert.Contains(panel.QuerySelector(".metric-card")!.TextContent, created);
            Assert.IsTrue(panel.QuerySelector(".step-progress") is not null);
            StringAssert.Contains(panel.TextContent, current);
            Assert.AreEqual("512", panel.QuerySelector("progress")?.GetAttribute("max"));
            Assert.AreEqual("1", panel.QuerySelector("progress")?.GetAttribute("value"));
            StringAssert.Contains(panel.TextContent, "Parameter/bootstrap-load-test-002");
        });
        Assert.AreEqual(0, client.Submissions);
    }

    [TestMethod]
    public void PinnedIdentitySurvivesANewerApplicationInHistory()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new StubClient { IncludeNewerApplication = true };
        using var context = Context(client);
        context.Services.GetRequiredService<NavigationManager>()
            .NavigateTo("/settings/bootstrap?applicationId=retained-application");
        var rendered = context.Render<BootstrapProfiles>();
        rendered.WaitForAssertion(() => Assert.AreEqual("retained-application",
            rendered.Find("#bootstrap-application-detail").GetAttribute("data-application-id")));
        Assert.AreEqual(0, client.Submissions);
    }

    [TestMethod]
    public void SelectingHistoryPinsItsIdentityForReload()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = Context(new StubClient(), application: false);
        var rendered = context.Render<BootstrapProfiles>();
        rendered.FindAll("button").Single(button => button.TextContent == "View").Click();
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        Assert.AreEqual("?applicationId=retained-application", new Uri(navigation.Uri).Query);
    }

    [TestMethod]
    public void ObservationRetriesSameApplicationAndReachesTerminalState()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new StubClient { DisconnectOnce = true };
        using var context = Context(client);
        var rendered = context.Render<BootstrapProfiles>();
        rendered.WaitForAssertion(() => StringAssert.Contains(rendered.Markup,
            "Progress updates are temporarily unavailable"), TimeSpan.FromSeconds(5));
        rendered.WaitForAssertion(() =>
        {
            StringAssert.Contains(rendered.Find("[data-testid='bootstrap-application-progress']").TextContent, "Succeeded");
            Assert.AreEqual("2", rendered.Find("progress").GetAttribute("value"));
        }, TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, client.Submissions);
        Assert.IsTrue(client.Observations >= 2);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CancelRequestsCancellationForExistingIdentity(bool changeSelection)
    {
        using var culture = new TestCultureScope("en-US");
        var client = new StubClient { ExposeCatalog = changeSelection };
        using var context = Context(client);
        var rendered = context.Render<BootstrapProfiles>();
        if (changeSelection)
        {
            rendered.FindAll("button").Single(button => button.TextContent == "Back to preparation").Click();
            rendered.Find("[data-profile-name='base']").Change(true);
            rendered.FindAll("button").Single(button => button.TextContent == "View").Click();
        }
        rendered.FindAll("button").Single(button => button.TextContent == "Cancel application").Click();
        rendered.WaitForAssertion(() => StringAssert.Contains(rendered.Markup, "Cancellation requested."));
        Assert.AreEqual("retained-application", client.CancelledId);
        Assert.AreEqual(0, client.Submissions);
    }

    [TestMethod]
    public void CatalogUsesTheSharedListAndPreviewStillPrecedesConfirmedSubmission()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new StubClient { ExposeCatalog = true };
        using var context = Context(client, application: false);
        var cut = context.Render<BootstrapProfiles>();
        Assert.AreEqual(1, cut.FindComponents<ResourceCollectionTemplate<BootstrapProfileSummary>>().Count);
        cut.Find("[data-profile-name='base']").Change(true);
        Assert.AreEqual(0, client.Submissions);
        cut.FindAll("button").Single(button => button.TextContent == "Preview application").Click();
        Assert.AreEqual(1, client.Previews);
        Assert.AreEqual(0, client.Submissions);
        StringAssert.Contains(cut.Find(".bootstrap-preview-summary").TextContent, "Ready");
        cut.FindAll("button").Single(button => button.TextContent == "Apply preview").Click();
        Assert.AreEqual(0, client.Submissions);
        cut.Find("[role='dialog']").QuerySelectorAll("button").Single(button => button.TextContent == "Apply profiles").Click();
        Assert.AreEqual(1, client.Submissions);
        Assert.AreEqual(1, cut.FindAll("[data-testid='bootstrap-manual-step-progress']").Count);
    }

    [TestMethod]
    public async Task ReturningFromPreviewRestoresTheFilteredPageAndKeepsTheSelectedVersion()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new StubClient { ExposeCatalog = true, AdditionalProfiles = 24 };
        using var context = Context(client, application: false);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var cut = context.Render<BootstrapProfiles>();
        var query = new CollectionQuery { Search = "Base" }.WithFilter("scope", new("Instance")) with { Page = 2 };
        await cut.InvokeAsync(() => cut.FindComponent<ResourceCollectionTemplate<BootstrapProfileSummary>>().Instance.QueryChanged.InvokeAsync(query));
        Assert.HasCount(5, cut.FindAll("[data-testid='bootstrap-profile-row']"));
        Assert.Contains("catalogPage=2", navigation.Uri, StringComparison.Ordinal);
        await cut.InvokeAsync(() => cut.Find("[data-profile-name='base-21']").ChangeAsync(new() { Value = true }));
        await cut.InvokeAsync(() => cut.FindAll("button").Single(button => button.TextContent == "Preview application").ClickAsync(new()));
        Assert.AreEqual(new BootstrapProfileRevision("base-21", "2.3.4", new string('a', 64)), client.LastSelection?.ExpectedProfiles?.Single());

        await cut.InvokeAsync(() => cut.FindAll("button").Single(button => button.TextContent == "Back to preparation").ClickAsync(new()));

        Assert.Contains("catalogSearch=Base", navigation.Uri, StringComparison.Ordinal);
        Assert.Contains("catalogScope=Instance", navigation.Uri, StringComparison.Ordinal);
        Assert.Contains("catalogPage=2", navigation.Uri, StringComparison.Ordinal);
        Assert.HasCount(5, cut.FindAll("[data-testid='bootstrap-profile-row']"));
        Assert.IsTrue(cut.Find("[data-profile-name='base-21']").HasAttribute("checked"));
        Assert.AreEqual(1, context.JSInterop.Invocations.Count(call => call.Identifier == "Blazor._internal.domWrapper.focus"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AuthoritativePreviewReplacesLegacyRowsAndNeverSubmitsAnApplication(bool blocksApproval)
    {
        using var culture = new TestCultureScope("en-US");
        var fingerprint = "sha256:" + new string('f', 64);
        var client = new StubClient
        {
            ExposeCatalog = true,
            AuthorizedPlan = new("agentstration-bootstrap-application-plan-v1", fingerprint, Guid.NewGuid(),
                BootstrapDeclarativeSelectionMode.Explicit, new(BootstrapProfileScope.Instance, ResourceScopeRef.Instance, null),
                "selected-variant", 3, [], [],
                blocksApproval ? [new("bootstrap_plan_effect_budget_exceeded")] : [])
        };
        using var context = Context(client, application: false);
        var cut = context.Render<BootstrapProfiles>();
        cut.Find("[data-profile-name='base']").Change(true);
        cut.FindAll("button").Single(button => button.TextContent == "Preview application").Click();

        var plan = cut.Find("[data-testid='bootstrap-declarative-plan']").TextContent;
        Assert.Contains(fingerprint, plan);
        Assert.Contains("selected-variant", plan);
        Assert.AreEqual(blocksApproval, plan.Contains("Blocks approval", StringComparison.Ordinal));
        Assert.IsEmpty(cut.FindAll(".bootstrap-preview-summary"));
        Assert.IsEmpty(cut.FindAll("button").Where(button => button.TextContent == "Apply preview"));
        Assert.AreEqual(1, client.Previews);
        Assert.AreEqual(0, client.Submissions);
    }

    [TestMethod]
    public void MismatchedPlanFingerprintDoesNotFallBackToLegacyPreviewOrApply()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new StubClient
        {
            ExposeCatalog = true,
            PreviewDigest = "sha256:" + new string('b', 64),
            AuthorizedPlan = new("agentstration-bootstrap-application-plan-v1", "sha256:" + new string('a', 64), Guid.NewGuid(),
                BootstrapDeclarativeSelectionMode.Explicit, new(BootstrapProfileScope.Instance, ResourceScopeRef.Instance, null),
                null, 3, [], [], [])
        };
        using var context = Context(client, application: false);
        var cut = context.Render<BootstrapProfiles>();
        cut.Find("[data-profile-name='base']").Change(true);
        cut.FindAll("button").Single(button => button.TextContent == "Preview application").Click();

        Assert.Contains("The exact plan preview is unavailable.", cut.Find("[role=alert]").TextContent);
        Assert.IsEmpty(cut.FindAll(".bootstrap-preview-summary, [data-testid='bootstrap-declarative-plan']"));
        Assert.IsEmpty(cut.FindAll("button").Where(button => button.TextContent == "Apply preview"));
        Assert.AreEqual(0, client.Submissions);
    }

    [TestMethod]
    public void InvalidPreviewIsAPreparationFailureWithoutPretendingResourcesWereApplied()
    {
        using var context = Context(new StubClient());
        var application = new BootstrapApplicationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = BootstrapKinds.BootstrapApplication,
            Metadata = new() { Name = "invalid" },
            Definition = new()
            {
                Status = BootstrapApplicationStatus.Failed,
                Error = "bootstrap_application_invalid",
                TotalResources = 1,
                ResourcePlan = [new("base", "one.yaml", "Parameter", "one")]
            }
        };
        var cut = context.Render<BootstrapApplicationProgress>(p => p.Add(x => x.Application, application));
        Assert.IsTrue(cut.Find("[data-step-id='prepare']").ClassList.Contains("status-failed"));
        Assert.IsTrue(cut.Find("[data-step-id='resources']").ClassList.Contains("status-interrupted"));
        Assert.AreEqual("true", cut.Find("[data-step-id='prepare']").GetAttribute("aria-selected"));
    }

    [TestMethod]
    [DataRow("en-US", "Application order", "Move profile Base down")]
    [DataRow("fr-FR", "Ordre d’application", "Descendre le profil Base")]
    public void ReorderingProfilesKeepsTheOpenYamlWithItsProfile(string locale, string heading, string moveDown)
    {
        using var culture = new TestCultureScope(locale);
        var client = new StubClient { MixedCatalog = true };
        using var context = Context(client, application: false);
        var cut = context.Render<BootstrapProfiles>();
        cut.Find("[data-profile-name='base']").Change(true);
        Assert.AreEqual(heading, cut.Find(".bootstrap-preparation h2").TextContent.Trim());
        Assert.IsEmpty(cut.FindAll(".bootstrap-order-actions"));
        cut.Find("[data-profile-name='extra']").Change(true);
        cut.Find("[data-profile-name='tenant']").Change(true);
        Assert.HasCount(3, cut.FindAll(".bootstrap-profile-card.selected"));
        Assert.IsEmpty(cut.FindAll("[data-bootstrap-profile='tenant'] .bootstrap-order-actions"));
        const string first = "[data-bootstrap-profile='base']";
        cut.Find(first + " .bootstrap-source-toggle").Click();
        Assert.IsTrue(cut.Find(first + " textarea").HasAttribute("readonly"));
        var moves = cut.FindAll(first + " .bootstrap-order-actions button");
        Assert.IsTrue(moves[0].HasAttribute("disabled"));
        Assert.AreEqual(moveDown, moves[1].GetAttribute("aria-label"));
        moves[1].Click();
        Assert.AreEqual("2", cut.Find(first + " .bootstrap-position").TextContent);
        Assert.AreEqual("3", cut.Find("[data-bootstrap-profile='tenant'] .bootstrap-position").TextContent);
        Assert.HasCount(1, cut.FindAll(first + " textarea"));
        Assert.AreEqual(2, client.FileReads);
        cut.Find(first + " .bootstrap-source-toggle").Click();
        Assert.IsEmpty(cut.FindAll(".bootstrap-order textarea"));
        Assert.AreEqual(0, client.Submissions);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MixedScopesHaveIndividualTargetsAndPreviewIsASeparateScreenWithPreservedPreparation(bool plannedTargets)
    {
        using var culture = new TestCultureScope("en-US");
        var client = new StubClient { MixedCatalog = true };
        using var context = Context(client, application: false);
        var cut = context.Render<BootstrapProfiles>();
        foreach (var name in new[] { "workspace", "tenant", "base" })
            await cut.InvokeAsync(() => cut.Find($"[data-profile-name='{name}']").ChangeAsync(new() { Value = true }));
        CollectionAssert.AreEqual(new[] { "base", "tenant", "workspace" }, cut.FindAll("[data-bootstrap-profile]").Select(node => node.GetAttribute("data-bootstrap-profile")).ToArray());
        await cut.InvokeAsync(() => ChooseTargetAsync("tenant", "future-tenant", StubClient.TenantId));
        await cut.InvokeAsync(() => ChooseTargetAsync("workspace", "future-workspace", StubClient.WorkspaceId));
        await cut.InvokeAsync(() => cut.FindAll("button").Single(button => button.TextContent == "Preview application").ClickAsync(new()));
        var selection = client.LastSelection;
        Assert.IsNotNull(selection);
        Assert.IsNotNull(selection.Applications);
        CollectionAssert.AreEqual(new[] { "base", "tenant", "workspace" }, selection.Applications.Select(item => item.Profile).ToArray());
        CollectionAssert.AreEqual(new[] { "base", "tenant", "workspace" }, selection.ExpectedProfiles!.Select(item => item.Name).ToArray());
        Assert.AreEqual(0, cut.FindAll("[data-testid='distribution-bootstrap-profiles']").Count);
        Assert.AreEqual(1, cut.FindAll(".bootstrap-preview-summary").Count);
        Assert.HasCount(3, cut.FindAll(".bootstrap-preview-targets .bootstrap-source-toggle"));
        Assert.HasCount(3, cut.FindAll(".bootstrap-preview-target-label"));
        Assert.AreEqual(0, client.Submissions);
        await cut.InvokeAsync(() => cut.FindAll("button").Single(button => button.TextContent == "Back to preparation").ClickAsync(new()));
        Assert.AreEqual(1, cut.FindAll("[data-testid='distribution-bootstrap-profiles']").Count);
        Assert.AreEqual(0, cut.FindAll(".bootstrap-preview-summary").Count);
        Assert.IsFalse(string.IsNullOrEmpty(cut.Find("[data-target-profile='workspace']").GetAttribute("value")));
        Assert.HasCount(3, cut.FindAll("input[data-profile-name]:checked"));

        Task ChooseTargetAsync(string profile, string plannedName, Guid existing)
        {
            var select = cut.Find($"[data-target-profile='{profile}']");
            var value = plannedTargets ? select.QuerySelectorAll("option").Single(option => option.TextContent.Contains(plannedName, StringComparison.Ordinal)).GetAttribute("value")
                : existing.ToString();
            return select.ChangeAsync(new() { Value = value });
        }
    }

    [TestMethod]
    [DataRow("en-US", "Applied by", "Pack origin")]
    [DataRow("fr-FR", "Appliqué par", "Pack d’origine")]
    public void AppliedByShowsBootstrapAlongsidePackOrigin(string locale, string applicationLabel, string originLabel)
    {
        using var culture = new TestCultureScope(locale);
        using var context = Context(new StubClient(), application: false);
        var provenance = new ResourceBootstrapApplication("profile-id", "development", "1.2.0", Guid.NewGuid(),
            ResourceScopeRef.Instance, "development/10-pack.yaml document 1");
        var rendered = context.Render<BootstrapResourceProvenance>(parameters => parameters
            .Add(value => value.AppliedBy, provenance)
            .Add(value => value.Origin, new ResourceOrigin { Kind = ResourceOriginKind.Pack, Reference = "example/fixture", Version = "2.4.0" }));
        var panel = rendered.Find("[data-testid='bootstrap-resource-provenance']");
        StringAssert.Contains(panel.TextContent, applicationLabel);
        StringAssert.Contains(panel.TextContent, originLabel);
        StringAssert.Contains(panel.TextContent, "Bootstrap development 1.2.0");
        StringAssert.Contains(panel.TextContent, "example/fixture 2.4.0");
        Assert.HasCount(0, panel.QuerySelectorAll("a"));
    }

    [TestMethod]
    public void AppliedProfileListUsesTheSharedBannerAndFiltersTheAuthorizedProfiles()
    {
        using var culture = new TestCultureScope("fr-FR");
        var client = new StubClient
        {
            AppliedProfiles =
            [
                new("base", "base", "Local development", BootstrapProfileScope.Instance),
                new("workspace", "workspace-example", "Workspace example", BootstrapProfileScope.Workspace)
            ]
        };
        using var context = Context(client, application: false);
        var cut = context.Render<AppliedBootstrapProfiles>();

        Assert.AreEqual("Profils de bootstrap appliqués", cut.Find(".page-header h1").TextContent);
        Assert.AreEqual("Profil de bootstrap", cut.Find("th").TextContent);
        Assert.AreEqual("2", cut.Find(".metric-card strong").TextContent);
        Assert.HasCount(2, cut.FindAll("[data-testid='applied-bootstrap-profile-row']"));

        cut.Find("[data-filter-key='scope'] select").Change("Workspace");
        Assert.HasCount(1, cut.FindAll("[data-testid='applied-bootstrap-profile-row']"));
        Assert.AreEqual("Workspace example", cut.Find(".resource-name-link").TextContent);
        cut.Find("input[type='search']").Input("workspace-example");
        cut.Find("[data-testid='applied-bootstrap-profiles-refresh']").Click();
        Assert.AreEqual("Workspace example", cut.Find(".resource-name-link").TextContent);
        Assert.AreEqual("2", cut.Find(".metric-card strong").TextContent);
        cut.Find("input[type='search']").Input("Local development");
        Assert.HasCount(0, cut.FindAll("[data-testid='applied-bootstrap-profile-row']"));
    }

    [TestMethod]
    public void AppliedProfileDetailShowsTheSelectedVersionAndItsResourceOutcomes()
    {
        using var culture = new TestCultureScope("fr-FR");
        var registered = new AppliedBootstrapVersion("base", "1.2.3", BootstrapProfileScope.Instance, "profile-digest", DateTimeOffset.UnixEpoch, null);
        var latest = new ScopedBootstrapApplication(Guid.NewGuid(), Guid.NewGuid(), ResourceScopeRef.Instance, BootstrapApplicationSource.Startup,
            DateTimeOffset.UnixEpoch.AddMinutes(1), null, BootstrapApplicationStatus.Succeeded, [registered], [],
            [new("base", "parameter.yaml", "Parameter", "fixture", BootstrapResourceDisposition.Create)]);
        var client = new StubClient
        {
            AppliedProfiles = [new("base", "base", "Local development", BootstrapProfileScope.Instance)],
            AppliedVersions = [registered],
            AppliedHistory = [latest, latest with { Id = Guid.NewGuid(), StartedAt = DateTimeOffset.UnixEpoch, Resources = [] }]
        };
        using var context = Context(client, application: false);
        var cut = context.Render<AppliedBootstrapProfiles>(parameters => parameters.Add(page => page.ProfileId, "base"));

        Assert.AreEqual("Profil de bootstrap", cut.Find(".resource-type").TextContent);
        StringAssert.Contains(cut.Find(".resource-version-badge").TextContent, "1.2.3");
        Assert.AreEqual(("base", "1.2.3", ResourceScopeRef.Instance), client.HistoryRequest);
        var applications = cut.FindAll("[data-testid='bootstrap-scoped-application']");
        Assert.HasCount(2, applications);
        Assert.IsTrue(applications[0].HasAttribute("open"));
        Assert.IsFalse(applications[1].HasAttribute("open"));
        StringAssert.Contains(applications[0].QuerySelector("summary")!.TextContent, "1 ressource");
        StringAssert.Contains(applications[0].QuerySelector("tbody")!.TextContent, "fixture");
        StringAssert.Contains(applications[0].QuerySelector("tbody")!.TextContent, "Créée");
        Assert.IsFalse(cut.Find("[data-testid='bootstrap-profile-versions']").TextContent.Contains("profile-digest", StringComparison.Ordinal));
        var identity = cut.Find("[data-testid='resource-identity-popover']");
        StringAssert.Contains(identity.TextContent, "Empreinte du profil");
        StringAssert.Contains(identity.TextContent, "profile-digest");
    }

    [TestMethod]
    public void AppliedResourcesSearchAndFilterBeforePagingAndKeepEachApplicationIndependent()
    {
        using var culture = new TestCultureScope("fr-FR");
        var registered = new AppliedBootstrapVersion("base", "1.0.0", BootstrapProfileScope.Instance, "digest", DateTimeOffset.UnixEpoch, null);
        var rows = Enumerable.Range(1, 512).Select(index => new BootstrapAppliedResource("base", $"manifest.yaml document {index}",
            index == 512 ? "Flow" : "Parameter", $"resource-{index:D3}",
            index > 510 ? BootstrapResourceDisposition.Conflict : BootstrapResourceDisposition.Create)).ToArray();
        var latest = new ScopedBootstrapApplication(Guid.NewGuid(), Guid.NewGuid(), ResourceScopeRef.Instance, BootstrapApplicationSource.Manual,
            DateTimeOffset.UnixEpoch.AddMinutes(1), null, BootstrapApplicationStatus.Succeeded, [registered], [], rows);
        var previous = latest with { Id = Guid.NewGuid(), StartedAt = DateTimeOffset.UnixEpoch, Resources = [rows[0]] };
        var client = new StubClient
        {
            AppliedProfiles = [new("base", "base", "Local development", BootstrapProfileScope.Instance)],
            AppliedVersions = [registered],
            AppliedHistory = [latest, previous]
        };
        using var context = Context(client, application: false);
        var cut = context.Render<AppliedBootstrapProfiles>(parameters => parameters.Add(page => page.ProfileId, "base"));
        var grids = cut.FindComponents<BootstrapAppliedResources>();
        Assert.HasCount(2, grids);
        var grid = grids[0];
        const string resourceRow = "[data-testid='bootstrap-applied-resource-row']";

        Assert.HasCount(10, grid.FindAll(resourceRow));
        CollectionAssert.AreEqual(new[] { "10", "25", "50", "100" }, grid.FindAll(".collection-pager select option")
            .Select(option => option.GetAttribute("value")).ToArray());
        StringAssert.Contains(grid.Find(".collection-pager [role='status']").TextContent, "512");
        grid.Find(".collection-pager button[aria-label='Page 52']").Click();
        Assert.HasCount(2, grid.FindAll(resourceRow));
        StringAssert.Contains(grid.FindAll(resourceRow)[^1].TextContent, "resource-512");

        grid.Find("[data-filter-key='result'] select").Change("Conflict");
        Assert.HasCount(2, grid.FindAll(resourceRow));
        grid.Find("[data-filter-key='kind'] select").Change("Flow");
        StringAssert.Contains(grid.Find(resourceRow).TextContent, "resource-512");
        Assert.HasCount(1, grid.FindAll(resourceRow));
        grid.Find("input[type='search']").Input("resource-001");
        Assert.HasCount(0, grid.FindAll(resourceRow));
        grid.FindAll("button").Single(button => button.TextContent.Trim() == "Effacer les filtres").Click();
        Assert.HasCount(10, grid.FindAll(resourceRow));
        grid.Find(".collection-pager select").Change("50");
        Assert.HasCount(50, grid.FindAll(resourceRow));
        grid.Find("input[type='search']").Input("document 512");
        Assert.HasCount(1, grid.FindAll(resourceRow));
        StringAssert.Contains(grid.Find(resourceRow).TextContent, "resource-512");
        StringAssert.Contains(grids[1].Find(resourceRow).TextContent, "resource-001");
    }

    [TestMethod]
    [DataRow("en-US", "Connected Service")]
    [DataRow("fr-FR", "Service connecté")]
    public void InstanceConnectionBindingLoadsOptionsAndRetainsItsExactReference(string locale, string label)
    {
        using var culture = new TestCultureScope(locale);
        var client = new StubClient { ExposeCatalog = true, ConnectionBinding = true };
        using var context = Context(client, application: false);
        var cut = context.Render<BootstrapProfiles>();
        cut.Find("[data-profile-name='base']").Change(true);
        cut.WaitForAssertion(() => Assert.IsTrue(cut.FindAll(".bootstrap-binding-grid option").Any(option => option.TextContent.Contains("Managed PostgreSQL", StringComparison.Ordinal))));
        StringAssert.Contains(cut.Find(".bootstrap-binding-grid").TextContent, label);
        Assert.IsTrue(client.BindingTargetReads > 0);
        var option = cut.FindAll(".bootstrap-binding-grid option").Single(option => option.TextContent.Contains("Managed PostgreSQL", StringComparison.Ordinal));
        cut.Find(".bootstrap-binding-grid select").Change(option.GetAttribute("value"));
        cut.FindAll("button").Single(button => button.TextContent == (locale == "fr-FR" ? "Prévisualiser l’application" : "Preview application")).Click();
        var binding = client.LastSelection!.Bindings!.Single();
        Assert.AreEqual("managed-postgresql", binding.Target.Name);
        Assert.AreEqual(ResourceScopeRef.Instance, binding.Target.ScopeRef);
        Assert.AreEqual(ResourceNamespace.Default, binding.Target.Namespace);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task SharedPreviewUsesTheExactProvisionalStageForApprovalAndCancellation(bool cancel, bool wrongStage)
    {
        using var culture = new TestCultureScope("en-US");
        var scope = ResourceScopeRef.Tenant(StubClient.TenantId);
        var stage = new AepProvisionalInstallationPin(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 3, "staged", scope,
            AepEnrollmentMode.PairingCode, "fixture.extension", "1.1.0", DateTimeOffset.UtcNow.AddMinutes(2));
        var digest = "sha256:" + new string('b', 64);
        var catalogue = new BootstrapProvisionalAepCataloguePin(stage, "units", "1.0.0", digest);
        var root = new BootstrapCatalogUnitPin(new(new("aep.fixture.extension", "units"),
            new("Parameter", ResourceNamespace.Default, "fixture", "1.1.0")), digest, digest, digest)
        { ProvisionalAep = catalogue };
        var selection = new BootstrapProfileSelection([], new(StubClient.TenantId))
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Tenant, [], [root]),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 10)
        };
        var enrollment = new BootstrapDeclarativePlanAction("enroll", BootstrapDeclarativeActionKind.Enroll, null, scope, null, null, null, [], [])
        {
            ProvisionalCatalogues = [wrongStage ? catalogue with { Installation = stage with { StageId = Guid.NewGuid() } } : catalogue]
        };
        var plan = new BootstrapDeclarativePlan("agentstration-bootstrap-plan-v1", digest, Guid.NewGuid(),
            BootstrapDeclarativeSelectionMode.Explicit, new(BootstrapProfileScope.Tenant, scope, null), null, 10, [], [enrollment], []);
        var preview = new BootstrapCompositionPreview([], BootstrapProfileScope.Tenant, selection.Target, [], digest, []) { DeclarativePlan = plan };
        var client = new StubClient { MixedCatalog = true, AuthorizedPlan = plan, AcceptExactPlan = true };
        using var context = Context(client, application: false);
        var handoff = new BootstrapAepSelectionHandoff();
        context.Services.AddSingleton(handoff);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var page = context.Render<BootstrapProfiles>();
        var href = handoff.Stage(new(selection, preview), "extensions/enrollment/fixture");
        await page.InvokeAsync(() => navigation.NavigateTo(href));
        var approve = page.WaitForElement("[data-testid=bootstrap-aep-approval-open]", TimeSpan.FromSeconds(15));
        Assert.AreEqual(wrongStage, approve.HasAttribute("disabled"));
        Assert.AreEqual(0, client.Submissions);
        if (wrongStage) return;

        await approve.ClickAsync(new());
        Assert.Contains(digest, page.Find("dialog").TextContent);
        if (cancel)
        {
            await page.Find("dialog button.button-secondary").ClickAsync(new());
            Assert.AreEqual(stage, client.CancelledAepStage?.Stage);
            Assert.AreEqual(selection.Target, client.CancelledAepStage?.Target);
            Assert.AreEqual(0, client.Submissions);
            StringAssert.EndsWith(navigation.Uri, "/extensions/enrollment/fixture");
        }
        else
        {
            await page.Find("dialog button.button-primary").ClickAsync(new());
            Assert.AreEqual(1, client.Submissions);
            Assert.AreEqual(selection, client.SubmittedExactSelection);
            Assert.AreEqual(digest, client.SubmittedExactDigest);
            Assert.IsNull(client.CancelledAepStage);
        }
    }

    private static BunitContext Context(StubClient client, bool application = true)
    {
        var context = new BunitContext();
        context.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetVoidResult();
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/collection-ui.js").Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/step-progress.js").Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IBootstrapProfilesApiClient>(client);
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/dialog.js").Mode = JSRuntimeMode.Loose;
        if (application) context.Services.GetRequiredService<NavigationManager>().NavigateTo("/settings/bootstrap?applicationId=retained-application");
        return context;
    }

    [TestMethod]
    [DataRow("en-US", "Planned destination", "Cancel", "already in use")]
    [DataRow("fr-FR", "Destination prévue", "Annuler", "déjà utilisé")]
    public void WorkspaceDestinationIsExplicitAndAConflictOrCancellationDoesNotSelectIt(
        string locale, string summary, string cancel, string conflict)
    {
        using var culture = new TestCultureScope(locale);
        var client = new StubClient { MixedCatalog = true, DestinationConflict = true };
        using var context = Context(client, application: false);
        var cut = context.Render<BootstrapProfiles>();
        cut.Find("[data-profile-name='workspace']").Change(true);

        const string prefix = "[data-testid='bootstrap-workspace-destination-";
        const string target = "[data-target-profile='workspace']";
        Assert.AreEqual(string.Empty, cut.Find(target).GetAttribute("value") ?? string.Empty);
        cut.Find(prefix + "open']").Click();
        var tenant = cut.Find(prefix + "tenant']");
        cut.Find(prefix + "name']").Input("future");
        cut.Find(prefix + "display-name']").Input("Future Workspace");
        Assert.IsTrue(cut.Find(prefix + "check']").HasAttribute("disabled"));
        tenant.Change(StubClient.TenantId.ToString("D"));
        cut.Find(prefix + "check']").Click();
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find("dialog [role='alert']").TextContent, conflict));
        Assert.HasCount(0, cut.FindAll(prefix + "summary']"));
        cut.FindAll("dialog button").Single(button => button.TextContent.Trim() == cancel).Click();
        Assert.HasCount(0, cut.FindAll("dialog"));

        client.DestinationConflict = false;
        cut.Find(prefix + "open']").Click();
        cut.Find(prefix + "tenant']").Change(StubClient.TenantId.ToString("D"));
        cut.Find(prefix + "name']").Input("future");
        cut.Find(prefix + "display-name']").Input("Future Workspace");
        cut.Find(prefix + "check']").Click();
        cut.WaitForAssertion(() => StringAssert.Contains(cut.Find(prefix + "summary']").TextContent, summary));
        StringAssert.Contains(cut.Find(prefix + "summary']").TextContent, "Future Workspace");
        StringAssert.Contains(cut.Find("[data-testid='bootstrap-workspace-destination']").TextContent, "Managed PostgreSQL");
        Assert.AreEqual(0, client.Previews);
        Assert.AreEqual(0, client.Submissions);

        cut.Find(target).Change(StubClient.WorkspaceId.ToString());
        Assert.HasCount(0, cut.FindAll(prefix + "summary']"));
        Assert.AreEqual(2, client.DestinationChecks);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void EmptyWorkspaceListOnlyAllowsPlanningWhenATenantIsAvailable(bool hasTenant)
    {
        using var culture = new TestCultureScope("en-US");
        var client = new StubClient { MixedCatalog = true, EmptyWorkspaces = true, EmptyTenants = !hasTenant };
        using var context = Context(client, application: false);
        var cut = context.Render<BootstrapProfiles>();
        cut.Find("[data-profile-name='workspace']").Change(true);

        Assert.HasCount(1, cut.FindAll("[data-target-profile='workspace'] option"));
        StringAssert.Contains(cut.Find("[data-bootstrap-profile='workspace']").TextContent, "No existing Workspace");
        Assert.HasCount(hasTenant ? 1 : 0, cut.FindAll("[data-testid='bootstrap-workspace-destination-open']"));
        if (!hasTenant)
            StringAssert.Contains(cut.Find("[data-bootstrap-profile='workspace']").TextContent, "No active Tenant");
        Assert.AreEqual(0, client.DestinationChecks);
    }

    [TestMethod]
    [DataRow(false, "Resume approved application")]
    [DataRow(true, "Check the uncertain effect")]
    public async Task RecoveryTargetsTheSameApprovalAndKeepsConfirmedEffects(bool uncertain, string label)
    {
        using var culture = new TestCultureScope("en-US");
        var id = Guid.NewGuid();
        var scope = ResourceScopeRef.Workspace(StubClient.WorkspaceId);
        var actions = new BootstrapDeclarativePlanAction[]
        {
            new("first", BootstrapDeclarativeActionKind.Create, new(ResourceNamespace.Default, "Parameter", "confirmed"),
                scope, null, null, null, [], []),
            new("next", BootstrapDeclarativeActionKind.Create, new(ResourceNamespace.Default, "Parameter", "interrupted"),
                scope, null, null, null, ["first"], [])
        };
        var plan = new BootstrapDeclarativePlan("agentstration-bootstrap-application-plan-v1", new string('b', 64), Guid.NewGuid(),
            BootstrapDeclarativeSelectionMode.Explicit, new(BootstrapProfileScope.Workspace, scope, null), null, 2, [], actions, []);
        var state = uncertain ? BootstrapDeclarativeStepState.Uncertain : BootstrapDeclarativeStepState.AwaitingProvider;
        var app = new BootstrapApplicationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = BootstrapKinds.BootstrapApplication,
            Metadata = new() { Name = id.ToString("N") },
            ScopeRef = scope,
            Definition = new()
            {
                Status = BootstrapApplicationStatus.Interrupted,
                DeclarativeExecution = new(id, plan,
                    [new("first", "confirmed-key", BootstrapDeclarativeStepState.Committed, 1), new("next", "pending-key", state, 1)])
            }
        };
        var client = new StubClient { ApplicationOverride = app, IncludeNewerApplication = true };
        using var context = Context(client, application: false);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/settings/bootstrap?applicationId={id:N}");
        var cut = context.Render<BootstrapProfiles>();
        var button = cut.FindAll("button").Single(button => button.TextContent.Trim() == label);
        Assert.IsNull(client.ResumeRequest);
        Assert.AreEqual("1", cut.Find("progress").GetAttribute("value"));
        await button.ClickAsync(new());
        Assert.AreEqual((id.ToString("N"), plan.Fingerprint), client.ResumeRequest);
        Assert.AreEqual(0, client.Submissions);
        Assert.AreEqual("1", cut.Find("progress").GetAttribute("value"));
        Assert.Contains(id.ToString("N"), navigation.Uri);
    }

    private sealed class StubClient : IBootstrapProfilesApiClient
    {
        public int FileReads { get; private set; }
        public bool FailFiles { get; set; }
        public bool DenyFiles { get; init; }
        public BootstrapProfileFilesRequest? LastFileRequest { get; private set; }
        public Task<BootstrapProfileFiles> GetFilesAsync(BootstrapProfileFilesRequest request, CancellationToken cancellationToken)
        {
            FileReads++;
            LastFileRequest = request;
            if (FailFiles) throw new HttpRequestException("private-transport-sentinel");
            if (DenyFiles) throw new AgentstrationApiException("private-file-details", "fixture", System.Net.HttpStatusCode.Forbidden);
            return Task.FromResult(new BootstrapProfileFiles(request.Profile, "digest", ["profile.yaml"], request.File,
                request.File is null ? null : "kind: BootstrapProfile"));
        }
        private readonly BootstrapApplicationResource application = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = BootstrapKinds.BootstrapApplication,
            Metadata = new() { Name = "retained-application" },
            Definition = new()
            {
                Profiles = ["load-test"],
                Status = BootstrapApplicationStatus.Running,
                StartedAt = DateTimeOffset.UnixEpoch,
                TotalResources = 512,
                ResourcePlan = Enumerable.Range(1, 512).Select(index => new BootstrapPlannedResource("load-test", $"10-parameters.yaml#{index}", "Parameter", $"bootstrap-load-test-{index:D3}")).ToArray(),
                Resources = [new("load-test", "10-parameters.yaml#1", "Parameter", "bootstrap-load-test-001", BootstrapResourceDisposition.Create)],
                CurrentResource = new("load-test", "10-parameters.yaml#2", "Parameter", "bootstrap-load-test-002", BootstrapResourceDisposition.Create)
            }
        };
        public bool ExposeCatalog { get; init; }
        public int AdditionalProfiles { get; init; }
        public bool MixedCatalog { get; init; }
        public bool EmptyWorkspaces { get; init; }
        public bool EmptyTenants { get; init; }
        public bool DestinationConflict { get; set; }
        public BootstrapProfileSummary? WorkspaceProfile { get; init; }
        public BootstrapProfileSummary? PackSummary { get; init; }
        public ScopedBootstrapApplication? ScopedApplicationOverride { get; init; }
        public (Guid Id, ResourceScopeRef Scope)? ScopedApplicationRequest { get; private set; }
        public BootstrapDeclarativePlan? AuthorizedPlan { get; set; }
        public string? PreviewDigest { get; init; }
        public int DestinationChecks { get; private set; }
        public IReadOnlyList<AppliedBootstrapProfile> AppliedProfiles { get; init; } = [];
        public IReadOnlyList<AppliedBootstrapVersion> AppliedVersions { get; init; } = [];
        public IReadOnlyList<ScopedBootstrapApplication> AppliedHistory { get; init; } = [];
        public (string ProfileId, string Version, ResourceScopeRef Scope) HistoryRequest { get; private set; }
        public bool ConnectionBinding { get; init; }
        public int BindingTargetReads { get; private set; }
        public BootstrapProfileSelection? LastSelection { get; private set; }
        public static Guid TenantId { get; } = Guid.NewGuid();
        public static Guid WorkspaceId { get; } = Guid.NewGuid();
        private IReadOnlyList<BootstrapProfileSummary> MixedProfiles =>
        [
            CatalogProfile with { Topology = [new("Tenant", "future-tenant")] },
            CatalogProfile with { Name = "extra", DisplayName = "Extra" },
            new("tenant", "Tenant fixture", null, BootstrapProfileScope.Tenant, 1, 1, "tenant-digest", []) { Topology = [new("Workspace", "future-workspace")] },
            WorkspaceProfile ?? new("workspace", "Workspace fixture", null, BootstrapProfileScope.Workspace, 1, 1, "workspace-digest", [])
        ];
        public int Previews { get; private set; }
        private BootstrapApplicationResource? submitted;
        private BootstrapProfileSummary CatalogProfile => new("base", "Base", "Fixture profile", BootstrapProfileScope.Instance, 1, 1, new string('a', 64),
            ConnectionBinding ? [new("database", BootstrapBindingTargetKind.ConnectedService, "Database", null, true, null)] : []);
        private IReadOnlyList<BootstrapProfileSummary> CatalogProfiles => MixedCatalog ? MixedProfiles : ExposeCatalog
            ? [CatalogProfile, .. Enumerable.Range(1, AdditionalProfiles).Select(index => CatalogProfile with { Name = $"base-{index:D2}", Version = "2.3.4" })]
            : [];
        public bool DisconnectOnce { get; init; }
        public bool IncludeNewerApplication { get; init; }
        public BootstrapApplicationResource? ApplicationOverride { get; init; }
        public (string Id, string Fingerprint)? ResumeRequest { get; private set; }
        private BootstrapApplicationResource Newer => application with
        {
            Metadata = application.Metadata with { Name = "newer-application" },
            Definition = application.Definition with { StartedAt = DateTimeOffset.UnixEpoch.AddMinutes(1) }
        };
        public bool AcceptExactPlan { get; init; }
        public (HttpStatusCode Status, string Code)? RejectedApproval { get; init; }
        public Guid? SubmittedRequestId { get; private set; }
        public Guid? SupersededApplicationId { get; private set; }
        public BootstrapAepCatalogueCancellation? CancelledAepStage { get; private set; }
        public BootstrapProfileSelection? SubmittedExactSelection { get; private set; }
        public string? SubmittedExactDigest { get; private set; }
        public int Submissions { get; private set; }
        public int Observations { get; private set; }
        public string? CancelledId { get; private set; }
        public Task<BootstrapManagementView> GetAsync(CancellationToken cancellationToken) => Task.FromResult(
            new BootstrapManagementView(new(null, false, [], CatalogProfiles),
                MixedCatalog && !EmptyTenants ? [new(TenantId, "current", "Current Tenant")] : [],
                MixedCatalog && !EmptyWorkspaces ? [new(TenantId, "current", "Current Tenant", WorkspaceId, "current", "Current Workspace")] : [],
                IncludeNewerApplication ? [Newer, ApplicationOverride ?? application] : [ApplicationOverride ?? application]));
        public Task<IReadOnlyList<AppliedBootstrapProfile>> ListAppliedProfilesAsync(CancellationToken cancellationToken) => Task.FromResult(AppliedProfiles);
        public Task<IReadOnlyList<AppliedBootstrapVersion>> ListVersionsAsync(string profileId, CancellationToken cancellationToken) => Task.FromResult(AppliedVersions);
        public Task<IReadOnlyList<ScopedBootstrapApplication>> ListHistoryAsync(string profileId, string version, ResourceScopeRef scope, CancellationToken cancellationToken)
        {
            HistoryRequest = (profileId, version, scope);
            return Task.FromResult(AppliedHistory);
        }
        public Task<BootstrapApplicationResource?> GetApplicationAsync(string applicationId, CancellationToken cancellationToken)
        {
            if (ApplicationOverride?.Metadata.Name == applicationId) return Task.FromResult<BootstrapApplicationResource?>(ApplicationOverride);
            if (submitted?.Metadata.Name == applicationId) return Task.FromResult<BootstrapApplicationResource?>(submitted);
            if (applicationId == "newer-application") return Task.FromResult<BootstrapApplicationResource?>(Newer);
            Assert.AreEqual(application.Metadata.Name, applicationId);
            Observations++;
            if (DisconnectOnce && Observations == 2) throw new HttpRequestException("Synthetic disconnect");
            if (!DisconnectOnce || Observations == 1) return Task.FromResult<BootstrapApplicationResource?>(application);
            return Task.FromResult<BootstrapApplicationResource?>(application with
            {
                Definition = application.Definition with
                {
                    Status = BootstrapApplicationStatus.Succeeded,
                    CurrentResource = null,
                    Resources = [.. application.Definition.Resources,
                        new("load-test", "10-parameters.yaml#2", "Parameter", "bootstrap-load-test-002", BootstrapResourceDisposition.Skip)]
                }
            });
        }
        public Task<BootstrapApplicationResource?> ResumeAsync(string applicationId, string expectedFingerprint, CancellationToken cancellationToken)
        {
            ResumeRequest = (applicationId, expectedFingerprint);
            return Task.FromResult(ApplicationOverride);
        }
        public Task<BootstrapApplicationResource> CancelAsync(string applicationId, CancellationToken cancellationToken)
        {
            CancelledId = applicationId;
            return Task.FromResult(application with { Definition = application.Definition with { CancellationRequested = true } });
        }
        public Task<BootstrapApplicationResource> ApplyAsync(BootstrapProfileSelection selection, string expectedDigest, CancellationToken cancellationToken, Guid? requestId = null)
        {
            Submissions++;
            SubmittedRequestId = requestId;
            if (RejectedApproval is { } rejection)
                throw new AgentstrationApiException("stale", "fixture", rejection.Status) { ProblemCode = rejection.Code };
            if (AcceptExactPlan && AuthorizedPlan is { } plan)
            {
                SubmittedExactSelection = selection;
                SubmittedExactDigest = expectedDigest;
                var id = Guid.NewGuid();
                submitted = application with
                {
                    ScopeRef = plan.Target.ExistingScope!.Value,
                    Metadata = application.Metadata with { Name = id.ToString("N") },
                    Definition = application.Definition with
                    {
                        Digest = plan.Fingerprint,
                        DeclarativeExecution = new(id, plan, [])
                    }
                };
                return Task.FromResult(submitted);
            }
            submitted = application with { Metadata = application.Metadata with { Name = "submitted" }, Definition = new() { Profiles = selection.Profiles, Status = BootstrapApplicationStatus.Running } };
            return Task.FromResult(submitted);
        }
        public Task<BootstrapApplicationResource> ApplyReplacementAsync(BootstrapProfileSelection selection, string expectedDigest, Guid supersedes,
            Guid requestId, CancellationToken cancellationToken)
        {
            SupersededApplicationId = supersedes;
            return ApplyAsync(selection, expectedDigest, cancellationToken, requestId);
        }

        public Task<bool> CancelAepCatalogueAsync(BootstrapAepCatalogueCancellation request, CancellationToken cancellationToken)
        {
            CancelledAepStage = request;
            return Task.FromResult(true);
        }
        public Task<BootstrapProfileSummary> GetSourceProfileAsync(BootstrapSourceProfileSelection selection, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<BootstrapBindingTargetOption>> GetBindingTargetsAsync(BootstrapBindingTargetsRequest request, CancellationToken cancellationToken)
        {
            Assert.IsTrue(ConnectionBinding);
            Assert.IsNull(request.Target);
            Assert.AreEqual(BootstrapBindingTargetKind.ConnectedService, request.TargetKind);
            BindingTargetReads++;
            return Task.FromResult<IReadOnlyList<BootstrapBindingTargetOption>>([new("managed-postgresql", "default", "Managed PostgreSQL", ScopeRef: ResourceScopeRef.Instance)]);
        }
        public Task<BootstrapCompositionPreview> PreviewAsync(BootstrapProfileSelection selection, CancellationToken cancellationToken)
        {
            Previews++;
            LastSelection = selection;
            if (PackSummary is { } bundled && selection is { Composition: not null, DeclarativePlanOptions: null })
                return Task.FromResult(new BootstrapCompositionPreview([bundled], bundled.Scope, selection.Target, [], new string('a', 64), []));
            if (AuthorizedPlan is { } plan)
                return Task.FromResult(new BootstrapCompositionPreview([CatalogProfile], plan.Target.Scope, selection.Target, [], PreviewDigest ?? plan.Fingerprint,
                    [new("base", "legacy.yaml", "Parameter", "legacy", BootstrapResourceDisposition.Create)])
                { ActiveVariant = plan.Variant, DeclarativePlan = plan });
            if (PackSummary is { } pack && selection.Composition is not null)
                return Task.FromResult(new BootstrapCompositionPreview([pack], pack.Scope, selection.Target, [], new string('a', 64), []));
            if (selection.Applications is { Count: > 0 } applications)
                return Task.FromResult(new BootstrapCompositionPreview(applications.Select(item => MixedProfiles.Single(profile => profile.Name == item.Profile)).ToArray(), BootstrapProfileScope.Instance, null, [], new string('a', 64),
                    applications.Select(item => new BootstrapResourcePreview(item.Profile, item.Profile + ".yaml", "Parameter", item.Profile, BootstrapResourceDisposition.Create)).ToArray())
                { Applications = applications.Select(item => new BootstrapProfileApplicationPreview(item.Profile, MixedProfiles.Single(profile => profile.Name == item.Profile).Scope, item.PlannedTarget?.TenantName ?? item.Target?.TenantId?.ToString() ?? "/instance", item.PlannedTarget is not null)).ToArray() });
            var profile = CatalogProfiles.Single(item => item.Name == selection.Profiles.Single());
            return Task.FromResult(new BootstrapCompositionPreview([profile], BootstrapProfileScope.Instance, null, [], new string('a', 64),
                [new("base", "one.yaml", "Parameter", "one", BootstrapResourceDisposition.Create)]));
        }
        public Task<BootstrapProfileSummary> GetPackProfileAsync(BootstrapPinnedProfile selection, CancellationToken cancellationToken) =>
            Task.FromResult(PackSummary ?? throw new InvalidOperationException("The fixture has no Pack profile."));
        public Task<ScopedBootstrapApplication?> GetScopedApplicationAsync(Guid id, ResourceScopeRef scope, CancellationToken cancellationToken)
        {
            ScopedApplicationRequest = (id, scope);
            return Task.FromResult(ScopedApplicationOverride);
        }
        public Task<BootstrapWorkspaceDestination> PreviewWorkspaceDestinationAsync(
            BootstrapWorkspaceDestinationRequest request, CancellationToken cancellationToken)
        {
            DestinationChecks++;
            Assert.AreEqual(TenantId, request.TenantId);
            if (DestinationConflict)
                throw new AgentstrationApiException("private-transport-sentinel", "fixture", System.Net.HttpStatusCode.Conflict)
                { ProblemCode = "bootstrap_workspace_name_conflict" };
            return Task.FromResult(new BootstrapWorkspaceDestination(request.TenantId, "Current Tenant", new("current", request.Name),
                request.DisplayName, [new("ConnectedService", "default", "postgresql", "Managed PostgreSQL", ResourceScopeKind.Instance)]));
        }
    }
}
