using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Extensions.Contracts;
using Agentstration.Models;
using Agentstration.Models.Contracts;
using Agentstration.Parameters;
using Agentstration.Parameters.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Models;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed partial class ModelProviderNavigationTests
{
    private static readonly Guid ProviderUid = Guid.Parse("b8049b46-4416-4cb6-8acd-7bc135dc26be");
    private static readonly ResourceNamespace ProviderNamespace = new("shared.models");
    private static readonly ResourceScopeRef WorkspaceScope = ResourceScopeRef.Workspace(Guid.Parse("b07e7249-b525-4c32-a7bb-5e805fc768e7"));

    [TestMethod]
    public async Task UnavailableExtensionMetadataDoesNotEraseSavedProviderBindings()
    {
        using var culture = new TestCultureScope("en-US");
        ExtensionResponse extension = new(
            RegistrationName: "ollama-extension", RegistrationNamespace: ProviderNamespace.Value,
            Endpoint: new Uri("http://localhost:5260"), Status: "unavailable", Extension: null,
            Contributions: [], OptionSets: [], Usages: [], Providers: [], Details: null, DiscoverySource: "manual");
        using var context = CreateContext(out var providers, [extension]);
        providers.InitialBindings = [ModelProviderValueBinding.FromLiteral("endpoint", JsonSerializer.SerializeToElement("http://saved-ollama:11434"))];
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/modelproviders/ollama-local?namespace=shared.models");
        var rendered = context.Render<ModelProviderDetails>(parameters => parameters.Add(value => value.Name, "ollama-local"));
        await ProviderSectionAsync(context, rendered, "definition/configuration");
        var editor = (ModelProviderEditorModel)rendered.FindComponent<ResourceDefinitionForm>().Instance.EditContext.Model;
        Assert.AreEqual("http://saved-ollama:11434", editor.ToPutRequest().Properties.ValueBindings.Single().Literal!.Value.GetString());
    }

    [TestMethod]
    [DataRow("en-US", "Model discovery completed")]
    [DataRow("fr-FR", "Découverte des modèles terminée")]
    public void ProviderOverviewRendersWhileExtensionMetadataIsStillPending(string cultureName, string discoveryLabel)
    {
        using var culture = new TestCultureScope(cultureName);
        using var context = CreateContext(out _, []);
        var extensionsClient = (StubExtensionsClient)context.Services.GetRequiredService<IExtensionsClient>();
        extensionsClient.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/modelproviders/ollama-local?namespace=shared.models");
        var rendered = context.Render<ModelProviderDetails>(parameters => parameters.Add(value => value.Name, "ollama-local"));
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.FindAll(".metric-card").Any(card => card.TextContent.Contains(discoveryLabel, StringComparison.Ordinal))));
        Assert.IsFalse(extensionsClient.Pending.Task.IsCompleted);
        Assert.AreEqual("Local Ollama", rendered.Find("h1").TextContent.Trim());
    }

    [TestMethod]
    public async Task LateProviderMetadataKeepsTheDraftAndItsOriginalEtag()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(out _);
        var extensions = (StubExtensionsClient)context.Services.GetRequiredService<IExtensionsClient>();
        extensions.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var rendered = RenderFoundationProvider(context);
        await ProviderSectionAsync(context, rendered, "definition/identity");
        rendered.Find("[data-testid=model-provider-display-name]").Change("My draft");
        var form = rendered.FindComponent<ResourceDefinitionForm>().Instance;
        var etag = rendered.Find("[data-testid=model-provider-form]").GetAttribute("data-resource-etag");
        extensions.Pending.SetResult([new("ollama-extension", ProviderNamespace.Value, new Uri("http://localhost:5260"), "available",
            new("ollama.extension", "Ollama", "1.0.0", null), [new("model-provider", "ollama")], [], [], [], null, "manual")]);
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid=model-provider-extension] option[value='shared.models:ollama-extension']").HasAttribute("disabled")));
        Assert.AreSame(form.EditContext, rendered.FindComponent<ResourceDefinitionForm>().Instance.EditContext);
        Assert.AreEqual("My draft", rendered.Find("[data-testid=model-provider-display-name]").GetAttribute("value"));
        Assert.AreEqual(etag, rendered.Find("[data-testid=model-provider-form]").GetAttribute("data-resource-etag"));
        Assert.IsTrue(rendered.FindComponent<ConsoleResourceDetailsTemplate>().Instance.HasDraft);
    }

    [TestMethod]
    public async Task LeavingModelProfileDuringUsageLoadingCancelsTheRemainingLoad()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(out _);
        var response = new TaskCompletionSource<ModelProfileUsagesResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var profiles = new ExistingModelProfilesClient { PendingUsages = response.Task };
        context.Services.AddSingleton<IModelProfilesClient>(profiles);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelprofiles/shared-reasoning?scopeRef=%2Finstance&context=%2Finstance");
        var rendered = context.Render<ObservedModelProfileEditor>(parameters => parameters
            .Add(value => value.Name, "shared-reasoning"));
        var completion = rendered.Instance.ParameterCompletion;
        Assert.IsFalse(completion.IsCompleted);
        await context.DisposeComponentsAsync();
        response.SetResult(new([], 0));
        await Assert.ThrowsAsync<OperationCanceledException>(() => completion);
        Assert.IsNull(profiles.RequestedResolutionContextScope);
    }

    private sealed class ObservedModelProfileEditor : ModelProfileEditor
    {
        public Task ParameterCompletion { get; private set; } = Task.CompletedTask;
        protected override Task OnParametersSetAsync() => ParameterCompletion = base.OnParametersSetAsync();
    }

    [TestMethod]
    public async Task ProviderDetailsOffersModelProfileCreationWithProviderContext()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(out _);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/modelproviders/ollama%2Flocal?namespace=shared.models");

        var rendered = context.Render<ModelProviderDetails>(parameters => parameters
            .Add(component => component.Name, "ollama/local"));

        rendered.WaitForElement(".resource-identity-summary");
        Assert.IsFalse(rendered.Markup.Contains("data-testid=\"model-provider-form\"", StringComparison.Ordinal));
        await ProviderSectionAsync(context, rendered, "models");
        rendered.WaitForAssertion(() =>
        {
            var link = rendered.FindAll("a").Single(element => element.TextContent.Contains("Create model profile", StringComparison.Ordinal));
            Assert.AreEqual(
                "/modelprofiles/new?namespace=shared.models&provider=ollama%2Flocal&providerNamespace=shared.models",
                link.GetAttribute("href"));
            var discoveredModelLink = rendered.Find("[data-testid='create-profile-for-model']");
            Assert.AreEqual(
                "/modelprofiles/new?namespace=shared.models&provider=ollama%2Flocal&providerNamespace=shared.models&model=qwen3",
                discoveredModelLink.GetAttribute("href"));
            Assert.AreEqual(
                "/models/ollama-local.qwen3-deadbeef?namespace=shared.models&context=%2Finstance#overview",
                rendered.Find("[data-testid='open-model-details']").GetAttribute("href"));
            CollectionAssert.AreEqual(new[] { "overview", "definition/identity", "definition/configuration", "models", "usages", "relations", "access", "yaml" }, rendered.FindComponent<ResourceNavigation>().Instance.Items.Where(item => item.Navigable).Select(item => item.Path).ToArray());
            Assert.IsFalse(rendered.Markup.Contains("data-testid=\"model-provider-form\"", StringComparison.Ordinal));
        });

        await ProviderSectionAsync(context, rendered, "definition/configuration");
        Assert.IsNotNull(rendered.Find("[data-testid='model-provider-form']"));
        Assert.AreEqual("true", rendered.Find("[data-testid=model-provider-form]").GetAttribute("data-interactive"));
        Assert.IsEmpty(rendered.FindAll("[data-testid=model-provider-refresh]"));
        await ProviderSectionAsync(context, rendered, "models");
        rendered.Find("[data-testid='model-provider-refresh']").Click();

        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual(1, context.Services.GetRequiredService<IModelProvidersClient>() is StubModelProvidersClient stub ? stub.RefreshCalls : -1);
            StringAssert.Contains(rendered.Find("[data-testid='model-discovery-state']").TextContent, "queued");
            Assert.AreEqual(1, rendered.FindAll("[data-testid='open-model-details']").Count);
        });

        await ProviderSectionAsync(context, rendered, "access");
        rendered.WaitForAssertion(() =>
        {
            Assert.IsNotNull(rendered.Find("[data-testid='resource-access-panel']"));
            Assert.IsNotNull(rendered.Find(".access-identity"));
            Assert.IsNotNull(rendered.Find("[data-testid='resource-access-target']"));
            Assert.IsFalse(rendered.Markup.Contains("Resource identity unavailable", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public async Task CreatingProviderReturnsWithoutRequestingSynchronousDiscovery()
    {
        using var culture = new TestCultureScope("en-US");
        ExtensionResponse extension = new(
            RegistrationName: "ollama-extension", RegistrationNamespace: ResourceNamespace.DefaultValue,
            Endpoint: new Uri("http://localhost:5260"), Status: "available",
            Extension: new ExtensionIdentityResponse("ollama.extension", "Ollama", "1.0.0", null),
            Contributions: [new ExtensionContributionResponse("model-provider", "ollama")],
            OptionSets: [], Usages: [], Providers: [], Details: null, DiscoverySource: "manual");
        using var context = CreateContext(out var providers, [extension]);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelproviders/new?extension=ollama-extension&extensionNamespace=default&contributionId=ollama");
        var rendered = context.Render<ModelProviderDetails>();
        rendered.WaitForElement("[data-testid='model-provider-name']").Change("ollama-local");
        rendered.Find("[data-testid='model-provider-display-name']").Change("Ollama local");

        await rendered.Find("[data-testid='model-provider-form']").SubmitAsync();

        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual(0, providers.RefreshCalls);
            Assert.IsTrue(context.Services.GetRequiredService<NavigationManager>().Uri.Contains("/modelproviders/ollama-local", StringComparison.Ordinal));
            Assert.IsTrue(context.Services.GetRequiredService<NotificationState>().Items.Any(item => item.Title == "Model provider created"));
            Assert.AreEqual(1, providers.CreatedRequest is null ? 0 : 1);
            Assert.AreEqual(ResourceScopeRef.Instance, providers.CreatedRequest!.ScopeRef);
        });
    }

    [TestMethod]
    public async Task CreatingProviderDoesNotDependOnDiscoveryAvailability()
    {
        using var culture = new TestCultureScope("en-US");
        ExtensionResponse extension = new(
            RegistrationName: "ollama-extension", RegistrationNamespace: ResourceNamespace.DefaultValue,
            Endpoint: new Uri("http://localhost:5260"), Status: "available",
            Extension: new ExtensionIdentityResponse("ollama.extension", "Ollama", "1.0.0", null),
            Contributions: [new ExtensionContributionResponse("model-provider", "ollama")],
            OptionSets: [], Usages: [], Providers: [], Details: null, DiscoverySource: "manual");
        using var context = CreateContext(out var providers, [extension]);
        providers.FailRefresh = true;
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelproviders/new?extension=ollama-extension&extensionNamespace=default&contributionId=ollama");
        var rendered = context.Render<ModelProviderDetails>();
        rendered.WaitForElement("[data-testid='model-provider-name']").Change("ollama-local");
        rendered.Find("[data-testid='model-provider-display-name']").Change("Ollama local");

        await rendered.Find("[data-testid='model-provider-form']").SubmitAsync();

        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual(0, providers.RefreshCalls);
            Assert.IsTrue(context.Services.GetRequiredService<NavigationManager>().Uri.Contains("/modelproviders/ollama-local", StringComparison.Ordinal));
            Assert.IsFalse(context.Services.GetRequiredService<NotificationState>().Items.Any(item => item.Status == UiStatus.Warning));
        });
    }

    [TestMethod]
    public async Task CreatingProviderKeepsUnconfiguredOptionalRequirementEditableAfterNavigation()
    {
        using var culture = new TestCultureScope("en-US");
        ExtensionResponse extension = new(
            RegistrationName: "typed-extension", RegistrationNamespace: ResourceNamespace.DefaultValue,
            Endpoint: new Uri("http://localhost:5000"), Status: "available",
            Extension: new ExtensionIdentityResponse("typed.extension", "Typed extension", "1.0.0", null),
            Contributions: [new ExtensionContributionResponse("model-provider", "typed")],
            OptionSets: [], Usages: [], Providers: [], Details: null, DiscoverySource: "manual",
            ValueRequirements: [new("model-provider", "typed", "apiVersion", false, "string", "standard", "API version")]);
        using var context = CreateContext(out var providers, [extension]);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelproviders/new?extension=typed-extension&extensionNamespace=default&contributionId=typed");
        var rendered = context.Render<ModelProviderDetails>();
        rendered.WaitForElement("[data-testid='model-provider-name']").Change("typed-provider");
        rendered.Find("[data-testid='model-provider-display-name']").Change("Typed provider");

        await rendered.Find("[data-testid='model-provider-form']").SubmitAsync();
        Assert.IsNotNull(providers.CreatedRequest);
        providers.Replacement = new ModelProviderResource { ApiVersion = ResourceApiVersions.CoreV1, Kind = ModelResourceKinds.ModelProvider, Metadata = new() { Name = providers.CreatedRequest.Name }, ScopeRef = ResourceScopeRef.Instance, Definition = providers.CreatedRequest.Properties };
        rendered.Render(parameters => parameters.Add(component => component.Name, providers.CreatedRequest.Name));
        rendered.WaitForElement(".resource-identity-summary");
        await ProviderSectionAsync(context, rendered, "definition/configuration");

        rendered.WaitForAssertion(() =>
        {
            Assert.IsNotNull(rendered.Find("[data-testid='model-provider-form']"));
            Assert.IsNotNull(rendered.Find("[data-requirement-id='apiVersion']"));
        });
    }

    [TestMethod]
    public void ProviderDetailsSuppressesNavigationAndEditorsUntilRouteReloadIsConsistent()
    {
        using var context = CreateContext(out var providers);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/modelproviders/ollama%2Flocal?namespace=shared.models");
        var rendered = context.Render<ModelProviderDetails>(parameters => parameters.Add(component => component.Name, "ollama/local"));
        rendered.WaitForElement(".resource-identity-summary");
        providers.DelayUsages();
        rendered.Render(parameters => parameters.Add(component => component.Name, "ollama/reloaded"));
        Assert.AreEqual(ResourceLoadStatus.Loading, rendered.FindComponent<ConsoleResourceDetailsTemplate>().Instance.LoadState!.Status);
        Assert.IsEmpty(rendered.FindAll("form, .resource-navigation"));
        providers.CompleteUsages();
        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual(ResourceLoadStatus.Ready, rendered.FindComponent<ConsoleResourceDetailsTemplate>().Instance.LoadState!.Status);
            Assert.IsNotNull(rendered.Find(".resource-identity-summary"));
        });
    }

    [TestMethod]
    [DataRow("available")]
    [DataRow("incompatible")]
    public void NewProviderDisplaysCanonicalRequirementTypeAndFormat(string extensionStatus)
    {
        using var culture = new TestCultureScope("fr-FR");
        ExtensionResponse extension = new(
            RegistrationName: "typed-extension",
            RegistrationNamespace: ResourceNamespace.DefaultValue,
            Endpoint: new Uri("http://localhost:5000"),
            Status: extensionStatus,
            Extension: new ExtensionIdentityResponse("typed.extension", "Typed extension", "1.0.0", null),
            Contributions: [new ExtensionContributionResponse("model-provider", "typed")],
            OptionSets: [],
            Usages: [],
            Providers: [],
            Details: null,
            DiscoverySource: "manual",
            ValueRequirements:
            [
                new ExtensionValueRequirementResponse(
                    "model-provider", "typed", "endpoint", true, "string", "standard", null, "uri")
            ]);
        using var context = CreateContext(out _, [extension]);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelproviders/new?extension=typed-extension&extensionNamespace=default&contributionId=typed");

        var rendered = context.Render<ModelProviderDetails>();

        rendered.WaitForAssertion(() =>
        {
            var requirement = rendered.Find("[data-requirement-id='endpoint']");
            StringAssert.Contains(requirement.TextContent, "Type attendu: string");
            StringAssert.Contains(requirement.TextContent, "Format: uri");
            Assert.IsFalse(requirement.TextContent.Contains("unknown", StringComparison.OrdinalIgnoreCase));
        });
    }

    [TestMethod]
    public void NewProviderOpensReusableContextualParameterCreator()
    {
        using var culture = new TestCultureScope("fr-FR");
        ExtensionResponse extension = new(
            RegistrationName: "typed-extension",
            RegistrationNamespace: ResourceNamespace.DefaultValue,
            Endpoint: new Uri("http://localhost:5000"),
            Status: "available",
            Extension: new ExtensionIdentityResponse("typed.extension", "Typed extension", "1.0.0", null),
            Contributions: [new ExtensionContributionResponse("model-provider", "typed")],
            OptionSets: [], Usages: [], Providers: [], Details: null, DiscoverySource: "manual",
            ValueRequirements: [new("model-provider", "typed", "projectEndpoint", true, "string", "standard", "Project endpoint", "uri")]);
        using var context = CreateContext(out _, [extension]);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelproviders/new?extension=typed-extension&extensionNamespace=default&contributionId=typed");

        var rendered = context.Render<ModelProviderDetails>();
        var create = rendered.WaitForElement("[data-testid='model-provider-binding-create']:not([disabled])");
        create.Click();

        rendered.WaitForAssertion(() =>
        {
            Assert.IsNotNull(rendered.Find("[data-testid='contextual-parameter-creator']"));
            Assert.AreEqual("mp-typed-projectendpoint", rendered.Find("[data-testid='contextual-parameter-name']").GetAttribute("value"));
            Assert.AreEqual(ParameterValueType.Text.ToString(), rendered.Find("[data-testid='contextual-parameter-value-type']").GetAttribute("value"));
            StringAssert.Contains(rendered.Markup, "Format attendu : uri");
        });
    }

    [TestMethod]
    public void NewProviderProjectsAllowedValuesIntoTheReusableParameterCreator()
    {
        using var culture = new TestCultureScope("fr-FR");
        ExtensionResponse extension = new(
            RegistrationName: "typed-extension",
            RegistrationNamespace: ResourceNamespace.DefaultValue,
            Endpoint: new Uri("http://localhost:5000"),
            Status: "available",
            Extension: new ExtensionIdentityResponse("typed.extension", "Typed extension", "1.0.0", null),
            Contributions: [new ExtensionContributionResponse("model-provider", "typed")],
            OptionSets: [], Usages: [], Providers: [], Details: null, DiscoverySource: "manual",
            ValueRequirements:
            [
                new("model-provider", "typed", "authenticationMode", true, "string", "standard", "Authentication mode",
                    AllowedValues:
                    [
                        JsonSerializer.SerializeToElement("ApiKey"),
                        JsonSerializer.SerializeToElement("ManagedIdentity"),
                        JsonSerializer.SerializeToElement("WorkloadIdentity"),
                        JsonSerializer.SerializeToElement("Development")
                    ])
            ]);
        using var context = CreateContext(out _, [extension]);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelproviders/new?extension=typed-extension&extensionNamespace=default&contributionId=typed");

        var rendered = context.Render<ModelProviderDetails>();
        rendered.WaitForElement("[data-testid='model-provider-binding-create']:not([disabled])").Click();

        var select = rendered.WaitForElement("select[data-testid='contextual-parameter-value']");
        CollectionAssert.AreEqual(
            new[] { string.Empty, "ApiKey", "ManagedIdentity", "WorkloadIdentity", "Development" },
            select.QuerySelectorAll("option").Select(option => option.GetAttribute("value")).ToArray());
        Assert.AreEqual("ApiKey", ((AngleSharp.Html.Dom.IHtmlSelectElement)select).Value);
    }

    [TestMethod]
    public void ContextuallyCreatedParameterBecomesTheVisibleBindingSelection()
    {
        using var culture = new TestCultureScope("en-US");
        ExtensionResponse extension = new(
            RegistrationName: "typed-extension", RegistrationNamespace: ResourceNamespace.DefaultValue,
            Endpoint: new Uri("http://localhost:5000"), Status: "available",
            Extension: new ExtensionIdentityResponse("typed.extension", "Typed extension", "1.0.0", null),
            Contributions: [new ExtensionContributionResponse("model-provider", "typed")],
            OptionSets: [], Usages: [], Providers: [], Details: null, DiscoverySource: "manual",
            ValueRequirements: [new("model-provider", "typed", "projectEndpoint", true, "string", "standard", "Project endpoint", "uri"),
                new("model-provider", "typed", "inferenceEndpoint", true, "string", "standard", "Inference endpoint", "uri")]);
        using var context = CreateContext(out _, [extension]);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelproviders/new?extension=typed-extension&extensionNamespace=default&contributionId=typed");
        var rendered = context.Render<ModelProviderDetails>();
        rendered.WaitForElement("[data-testid='model-provider-name']").Change("foundry");
        rendered.WaitForElement("[data-requirement-id='projectEndpoint'] [data-testid='model-provider-binding-create']:not([disabled])").Click();
        rendered.WaitForElement("[data-testid='contextual-parameter-value']").Change("https://example.test/projects/demo");
        rendered.Find("[data-testid='contextual-parameter-create']").Click();

        rendered.WaitForAssertion(() =>
        {
            var target = rendered.Find("[data-requirement-id='projectEndpoint'] [data-testid='model-provider-binding-target']");
            Assert.AreEqual($"{ResourceScopeRef.Instance.Value}|default|mp-foundry-projectendpoint", ((AngleSharp.Html.Dom.IHtmlSelectElement)target).Value);
            Assert.AreEqual($"{ResourceScopeRef.Instance.Value}|default|mp-foundry-projectendpoint", target.QuerySelector("option[selected]")?.GetAttribute("value"));
            StringAssert.Contains(target.TextContent, "projectEndpoint");
            Assert.IsFalse(rendered.Markup.Contains("contextual-parameter-creator", StringComparison.Ordinal));
        });

        rendered.Find("[data-requirement-id='inferenceEndpoint'] [data-testid='model-provider-binding-create']").Click();
        rendered.WaitForElement("[data-testid='contextual-parameter-value']").Change("https://example.test/openai/v1");
        rendered.Find("[data-testid='contextual-parameter-create']").Click();
        rendered.WaitForAssertion(() =>
        {
            var target = rendered.Find("[data-requirement-id='inferenceEndpoint'] [data-testid='model-provider-binding-target']");
            Assert.AreEqual($"{ResourceScopeRef.Instance.Value}|default|mp-foundry-inferenceendpoint", ((AngleSharp.Html.Dom.IHtmlSelectElement)target).Value);
            Assert.HasCount(0, rendered.FindAll("[data-testid='contextual-parameter-creator']"));
        });
    }

    [TestMethod]
    public void ContextuallyCreatedSecretBecomesTheVisibleBindingSelectionWithoutRenderingItsValue()
    {
        using var culture = new TestCultureScope("en-US");
        ExtensionResponse extension = new(
            RegistrationName: "secured-extension", RegistrationNamespace: ResourceNamespace.DefaultValue,
            Endpoint: new Uri("http://localhost:5000"), Status: "available",
            Extension: new ExtensionIdentityResponse("secured.extension", "Secured extension", "1.0.0", null),
            Contributions: [new ExtensionContributionResponse("model-provider", "secured")],
            OptionSets: [], Usages: [], Providers: [], Details: null, DiscoverySource: "manual",
            ValueRequirements: [new("model-provider", "secured", "credential", true, "string", "secured", "API credential")]);
        using var context = CreateContext(out _, [extension]);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelproviders/new?extension=secured-extension&extensionNamespace=default&contributionId=secured");
        var rendered = context.Render<ModelProviderDetails>();
        rendered.WaitForElement("[data-testid='model-provider-name']").Change("foundry");
        rendered.WaitForElement("[data-testid='model-provider-binding-create']:not([disabled])").Click();
        Assert.AreEqual("mp-foundry-credential", rendered.WaitForElement("[data-testid='contextual-secret-name']").GetAttribute("value"));
        rendered.WaitForElement("[data-testid='contextual-secret-value']").Change("browser-secret-must-disappear");
        rendered.Find("[data-testid='contextual-secret-create']").Click();

        rendered.WaitForAssertion(() =>
        {
            var target = rendered.Find("[data-testid='model-provider-binding-target']");
            var expected = $"{ResourceScopeRef.Instance.Value}|default|mp-foundry-credential";
            Assert.AreEqual(expected, ((AngleSharp.Html.Dom.IHtmlSelectElement)target).Value);
            Assert.AreEqual(expected, target.QuerySelector("option[selected]")?.GetAttribute("value"));
            Assert.IsFalse(rendered.Markup.Contains("browser-secret-must-disappear", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public void NewModelProfilePreselectsAndLoadsSuggestedProvider()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(out var providers);
        context.Services.AddSingleton<IModelProfilesClient>(new StubModelProfilesClient());
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelprofiles/new?namespace=shared.models&provider=ollama%2Flocal&providerNamespace=shared.models");

        var rendered = context.Render<ModelProfileEditor>();

        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual(ProviderNamespace, providers.RequestedModelNamespace);
            Assert.AreEqual("ollama/local", providers.RequestedModelProvider);
            var provider = rendered.FindAll("select").Single(element =>
                element.QuerySelector("option[value='shared.models:ollama/local']") is not null);
            Assert.AreEqual("shared.models:ollama/local", provider.GetAttribute("value"));
        });
    }

    [TestMethod]
    public void NewModelProfilePreselectsDiscoveredDeployment()
    {
        using var culture = new TestCultureScope("fr-FR");
        using var context = CreateContext(out var providers);
        context.Services.AddSingleton<IModelProfilesClient>(new StubModelProfilesClient());
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelprofiles/new?namespace=shared.models&provider=ollama%2Flocal&providerNamespace=shared.models&model=qwen3");

        var rendered = context.Render<ModelProfileEditor>();

        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual("ollama/local", providers.RequestedModelProvider);
            Assert.AreEqual("qwen3", rendered.Find("[data-testid='model-profile-model']").GetAttribute("value"));
            Assert.IsTrue(rendered.Find("[data-testid='model-profile-model']").TextContent.Contains("Qwen 3", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public void ModelProfileGenerationUsesLocalizedExplanatoryTooltips()
    {
        using var culture = new TestCultureScope("fr-FR");
        using var context = CreateContext(out _);
        context.Services.AddSingleton<IModelProfilesClient>(new StubModelProfilesClient());
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/modelprofiles/new");

        var rendered = context.Render<ModelProfileEditor>();

        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual(7, rendered.FindAll(".metric-help").Count);
            Assert.IsTrue(rendered.FindAll(".metric-help").All(element => element.GetAttribute("tabindex") == "0"));
            Assert.IsTrue(rendered.FindAll(".metric-tooltip").All(element => element.GetAttribute("role") == "tooltip"));
            Assert.IsTrue(rendered.FindAll(".form-field label").Any(element => element.TextContent.StartsWith("Seed", StringComparison.Ordinal)));
            Assert.IsFalse(rendered.Markup.Contains("Graine", StringComparison.Ordinal));
            Assert.IsTrue(rendered.FindAll(".metric-tooltip").Any(element => element.TextContent.Contains("variabilité des réponses", StringComparison.Ordinal)));
            Assert.IsTrue(rendered.FindAll(".metric-tooltip").Any(element => element.TextContent.Contains("visible depuis ce périmètre", StringComparison.Ordinal)));
        });
    }

    [TestMethod]
    public async Task ExistingModelProfileShowsTheSameCrossScopeImpactAndUsageList()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(out var providers);
        context.Services.AddSingleton<IModelProfilesClient>(new ExistingModelProfilesClient());
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelprofiles/shared-reasoning?scopeRef=%2Finstance&context=%2Finstance");

        var rendered = context.Render<ModelProfileEditor>(parameters => parameters
            .Add(value => value.Name, "shared-reasoning"));

        rendered.WaitForAssertion(() =>
        {
            Assert.IsTrue(rendered.Markup.Contains("Changing this profile will affect 2 agents.",
                StringComparison.Ordinal), rendered.Markup);
            Assert.HasCount(1, rendered.FindAll("[data-testid='model-profile-impact-banner']"));
            Assert.IsTrue(rendered.Markup.Contains("Review these dependencies", StringComparison.Ordinal));
        });
        Assert.AreEqual("page", rendered.Find("[data-resource-section='overview']").GetAttribute("aria-current"));
        await rendered.InvokeAsync(() => context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            context.Services.GetRequiredService<NavigationManager>().Uri.Split('#')[0] + "#definition/identity"));
        Assert.AreEqual("page", rendered.Find("[data-resource-section='definition/identity']").GetAttribute("aria-current"));
        Assert.IsNull(rendered.Find("[data-resource-section='overview']").GetAttribute("aria-current"));
        rendered.Find("[data-testid='model-profile-review-usages']").Click();

        rendered.WaitForAssertion(() =>
        {
            Assert.HasCount(2, rendered.FindAll("[data-testid='model-profile-usage']"));
            Assert.HasCount(2, rendered.FindAll(".model-profile-usage-card"));
            Assert.IsTrue(rendered.FindAll(".model-profile-usage-card a").All(link =>
                link.GetAttribute("target") is null
                && link.GetAttribute("rel") is null
                && link.GetAttribute("data-enhance-nav") is null));
            Assert.IsTrue(rendered.Markup.Contains("Instance assistant", StringComparison.Ordinal));
            Assert.IsTrue(rendered.Markup.Contains("Workspace assistant", StringComparison.Ordinal));
            Assert.IsTrue(rendered.Markup.Contains("Default workspace", StringComparison.Ordinal));
            Assert.AreEqual(ResourceScopeRef.Instance, providers.RequestedContextScope);
            Assert.AreEqual(ResourceScopeRef.Instance, providers.RequestedModelContextScope);
            var profiles = context.Services.GetRequiredService<IModelProfilesClient>() as ExistingModelProfilesClient;
            Assert.IsNotNull(profiles);
            Assert.AreEqual(ResourceScopeRef.Instance, profiles.RequestedProfileContextScope);
            Assert.AreEqual(ResourceScopeRef.Instance, profiles.RequestedUsageContextScope);
            Assert.AreEqual(ResourceScopeRef.Instance, profiles.RequestedResolutionContextScope);
            var workspaceLink = rendered.FindAll("[data-testid='model-profile-usage'] a")
                .Single(value => value.TextContent.Contains("Workspace assistant", StringComparison.Ordinal));
            var returnUrl = "/modelprofiles/shared-reasoning?scopeRef=%2Finstance&context=%2Finstance#usages";
            Assert.AreEqual(
                $"/agents/workspace-assistant?scopeRef={Uri.EscapeDataString(WorkspaceScope.Value)}&context={Uri.EscapeDataString(WorkspaceScope.Value)}&returnUrl={Uri.EscapeDataString(returnUrl)}",
                workspaceLink.GetAttribute("href"));
        });
    }

    [TestMethod]
    public void ExistingModelProfileResolvesProviderDependenciesFromItsOwnerScope()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(out var providers);
        context.Services.AddSingleton<IModelProfilesClient>(new ExistingModelProfilesClient());
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/modelprofiles/shared-reasoning?scopeRef=%2Finstance&context={Uri.EscapeDataString(WorkspaceScope.Value)}#definition/identity");

        var rendered = context.Render<ModelProfileEditor>(parameters => parameters
            .Add(value => value.Name, "shared-reasoning"));

        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual(ResourceScopeRef.Instance, providers.RequestedContextScope);
            Assert.AreEqual(ResourceScopeRef.Instance, providers.RequestedModelContextScope);
            var profiles = context.Services.GetRequiredService<IModelProfilesClient>() as ExistingModelProfilesClient;
            Assert.IsNotNull(profiles);
            Assert.AreEqual(WorkspaceScope, profiles.RequestedProfileContextScope);
            Assert.AreEqual(WorkspaceScope, profiles.RequestedUsageContextScope);
            Assert.AreEqual(WorkspaceScope, profiles.RequestedResolutionContextScope);
            Assert.IsEmpty(rendered.FindAll(".form-alert-warning"));
            Assert.IsEmpty(rendered.FindAll("[data-testid='model-profile-delete']"));
            Assert.IsEmpty(rendered.FindAll("[data-testid='model-profile-save']"));
            Assert.IsEmpty(rendered.FindAll("[data-resource-section='access']"));
            Assert.IsEmpty(rendered.FindAll("[data-testid='model-profile-impact-banner']"));
            Assert.IsTrue(rendered.Find("[data-testid='model-profile-definition-fields']")
                .HasAttribute("disabled"));
            Assert.HasCount(1, rendered.FindAll("[data-resource-section='usages']"));
        });
    }

    [TestMethod]
    public async Task UsageSearchIgnoresLateResultsAndRetriesWithoutResettingTheQuery()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(out _);
        var client = new ExistingModelProfilesClient();
        var page = FoundationProfile(context, client);
        await ProfileSection(context, page, "usages");
        const string search = "[data-testid=model-profile-usage-search]";
        var pending = new TaskCompletionSource<ModelProfileUsagesResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.PendingUsages = pending.Task;
        const string panel = "[data-testid=model-profile-usages-panel]";
        const string usage = "[data-testid=model-profile-usage]";
        const string error = panel + " [role=alert]";
        page.WaitForElement(search).Input("no-match");
        page.WaitForElement(panel + " .spinner");
        client.PendingUsages = null;
        await page.Find(search).InputAsync(new ChangeEventArgs { Value = "Workspace assistant" });
        page.WaitForAssertion(() =>
        {
            Assert.HasCount(1, page.FindAll(usage));
            StringAssert.Contains(page.Find(usage).TextContent, "Workspace assistant");
            Assert.IsEmpty(page.FindAll(panel + " .spinner"));
        });

        // InputBase dispatches ValueChanged independently of the input event.
        var renders = page.RenderCount;
        pending.SetResult(new([], 0));
        page.WaitForState(() => page.RenderCount > renders);
        StringAssert.Contains(page.Find(usage).TextContent, "Workspace assistant");

        client.PendingUsages = Task.FromException<ModelProfileUsagesResponse>(
            new AgentstrationApiException("failure", "fixture", System.Net.HttpStatusCode.ServiceUnavailable));
        await page.Find(search).InputAsync(new ChangeEventArgs { Value = "Instance assistant" });
        page.WaitForAssertion(() => StringAssert.Contains(page.Find(error).TextContent, "Usages could not be loaded"));
        client.PendingUsages = null;
        await page.Find(error + " button").ClickAsync(new());
        page.WaitForAssertion(() =>
        {
            Assert.IsEmpty(page.FindAll(error));
            Assert.AreEqual("Instance assistant", page.Find(search).GetAttribute("value"));
            Assert.HasCount(1, page.FindAll(usage));
            StringAssert.Contains(page.Find(usage).TextContent, "Instance assistant");
        });
        await page.Find(search).InputAsync(new ChangeEventArgs { Value = "no-match" });
        page.WaitForAssertion(() => StringAssert.Contains(page.Find(panel).TextContent, "No matching results"));
    }

    [TestMethod]
    public async Task ExistingModelProfileShowsLocalizedEmptyUsages()
    {
        using var culture = new TestCultureScope("fr-FR");
        using var context = CreateContext(out _);
        context.Services.AddSingleton<IModelProfilesClient>(new ExistingModelProfilesClient(hasUsages: false));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            "/modelprofiles/shared-reasoning?scopeRef=%2Finstance");

        var rendered = context.Render<ModelProfileEditor>(parameters => parameters
            .Add(value => value.Name, "shared-reasoning"));
        await rendered.InvokeAsync(() => context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            context.Services.GetRequiredService<NavigationManager>().Uri.Split('#')[0] + "#usages"));

        rendered.WaitForAssertion(() =>
        {
            Assert.HasCount(0, rendered.FindAll("[data-testid='model-profile-usage']"));
            Assert.IsTrue(rendered.Markup.Contains("Agents utilisant ce profil", StringComparison.Ordinal));
            Assert.IsTrue(rendered.Markup.Contains("Aucune utilisation", StringComparison.Ordinal));
            Assert.IsTrue(rendered.Markup.Contains("Aucun agent ne référence ce profil.", StringComparison.Ordinal));
        });
    }

    private static Task ProviderSectionAsync(BunitContext context, IRenderedComponent<ModelProviderDetails> cut, string path) =>
        cut.InvokeAsync(() => { var navigation = context.Services.GetRequiredService<NavigationManager>(); navigation.NavigateTo(navigation.Uri.Split('#')[0] + "#" + path); });

    private static BunitContext CreateContext(out StubModelProvidersClient providers,
        IReadOnlyList<ExtensionResponse>? extensions = null)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var navigationModule = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        navigationModule.Mode = JSRuntimeMode.Loose;
        navigationModule.Setup<string>("navigate", _ => true).SetResult("http://localhost/modelproviders/provider");
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/dialog.js").Mode = JSRuntimeMode.Loose;
        providers = new StubModelProvidersClient();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton<IModelProvidersClient>(providers);
        context.Services.AddSingleton<IExtensionsClient>(new StubExtensionsClient(extensions ?? []));
        context.Services.AddSingleton<IParametersClient>(new StubParametersClient());
        context.Services.AddSingleton<ISecretsClient>(new StubSecretsClient());
        context.Services.AddSingleton<IResourceScopeInventoryClient>(new StubResourceScopeInventoryClient());
        context.Services.AddSingleton<IResourceAccessPolicyClient>(new StubResourceAccessPolicyClient());
        context.Services.AddSingleton<IConsoleNavigationContext>(new StubConsoleNavigationContext());
        context.Services.AddSingleton(new NotificationState());
        return context;
    }

    private sealed class StubConsoleNavigationContext(string? scopeRef = null) : IConsoleNavigationContext
    {
        public string? ScopeRef => scopeRef ?? ResourceScopeRef.Instance.Value;
        public string AddToUri(string uri) => uri;
    }

    private sealed class StubResourceScopeInventoryClient : IResourceScopeInventoryClient
    {
        public Task<ResourceScopeInventoryResponse> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ResourceScopeInventoryResponse([
                new(ResourceScopeRef.Instance, ResourceScopeKind.Instance, "Instance", null, false,
                    [new(ProviderUid, ProviderNamespace, ModelResourceKinds.ModelProvider, "ollama/local", DateTimeOffset.UnixEpoch)]),
                new(WorkspaceScope, ResourceScopeKind.Workspace, "Default workspace", ResourceScopeRef.Instance, true, [])
            ]));
        public Task<IReadOnlyList<ResourceScopeTargetResponse>> GetTargetsAsync(string kind, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ResourceScopeTargetResponse>>(kind == ModelResourceKinds.ModelProvider
                ? [new(ResourceScopeRef.Instance, ResourceScopeKind.Instance, "Instance", true)]
                : [new(ResourceScopeRef.Instance, ResourceScopeKind.Instance, "Instance", true), new(WorkspaceScope, ResourceScopeKind.Workspace, "Default workspace", true)]);
    }

    private sealed class StubResourceAccessPolicyClient : IResourceAccessPolicyClient
    {
        public Task<ResourceAccessDecision> EvaluateAsync(EvaluateResourceAccessRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ResourceAccessDecision(false, ResourceAccessDecisionReasons.GrantMissing));
        public Task<ResourceAccessPolicySnapshot?> GetAsync(Guid resourceUid, CancellationToken cancellationToken) =>
            Task.FromResult<ResourceAccessPolicySnapshot?>(null);

        public Task<ResourceAccessPolicySnapshot> PutAsync(
            ResourceAccessPolicy policy,
            string? etag,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ResourceAccessPolicySnapshot(policy, "\"provider-policy\""));
    }

    private sealed class StubModelProvidersClient : IModelProvidersClient
    {
        public ResourceNamespace? RequestedModelNamespace { get; private set; }
        public string? RequestedModelProvider { get; private set; }
        public ResourceScopeRef? RequestedContextScope { get; private set; }
        public ResourceScopeRef? RequestedModelContextScope { get; private set; }
        public int RefreshCalls { get; private set; }
        public string? RefreshedProvider { get; private set; }
        public bool FailRefresh { get; set; }
        public AgentstrationApiException? ReadError { get; set; }
        public ModelProviderResource? Replacement { get; set; }
        public string ReadEtag { get; set; } = "\"provider-etag\"";
        public string? UpdateEtag { get; private set; }
        public PutModelProviderRequest? UpdatedRequest { get; private set; }
        public Task<ResourceSnapshot<ModelProviderResource>>? PendingRead { get; set; }
        public CreateModelProviderRequest? CreatedRequest { get; private set; }
        public IReadOnlyList<ModelProviderValueBinding> InitialBindings { get; set; } = [];
        private TaskCompletionSource<ModelProviderUsagesResponse>? usagesCompletion;

        public void DelayUsages() =>
            usagesCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void CompleteUsages() =>
            usagesCompletion!.SetResult(new ModelProviderUsagesResponse([], 0));

        public Task<IReadOnlyList<ModelProviderResponse>> GetModelProvidersAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelProviderResponse>>([
                new("shared.models/modelproviders/ollama/local", "ollama/local", new(
                    "Local Ollama", "ollama", "ollama", "ollama-extension", ProviderNamespace.Value,
                    "configuration", "available", "Local Ollama", 1), ProviderNamespace.Value)
            ]);

        public Task<IReadOnlyList<ModelProviderResponse>> GetModelProvidersAsync(
            ResourceScopeRef contextScope,
            CancellationToken cancellationToken)
        {
            RequestedContextScope = contextScope;
            return GetModelProvidersAsync(cancellationToken);
        }

        public Task<ResourceSnapshot<ModelProviderResource>> GetModelProviderAsync(ResourceNamespace ns, string name, ResourceScopeRef owner, CancellationToken token) => GetModelProviderAsync(name, token);

        public Task<ResourceSnapshot<ModelProviderResource>> GetModelProviderAsync(string providerName, CancellationToken cancellationToken) =>
            ReadError is not null ? Task.FromException<ResourceSnapshot<ModelProviderResource>>(ReadError) : PendingRead ?? Task.FromResult(new ResourceSnapshot<ModelProviderResource>(Replacement ?? ProviderResource(providerName), ReadEtag));

        public Task<ModelProviderUsagesResponse> GetModelProviderUsagesAsync(string providerName, CancellationToken cancellationToken) =>
            usagesCompletion?.Task ?? Task.FromResult(new ModelProviderUsagesResponse([], 0));

        public Task<IReadOnlyList<AvailableModelResponse>> GetProviderModelsAsync(string providerName, CancellationToken cancellationToken) =>
            GetProviderModelsAsync(ResourceNamespace.Default, providerName, cancellationToken);

        public Task<IReadOnlyList<AvailableModelResponse>> GetProviderModelsAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken)
        {
            RequestedModelNamespace = @namespace;
            RequestedModelProvider = providerName;
            return Task.FromResult<IReadOnlyList<AvailableModelResponse>>([
                new("qwen3", "Qwen 3", "available", new ModelSpecification(), ResourceName: "ollama-local.qwen3-deadbeef")
            ]);
        }

        public Task<IReadOnlyList<AvailableModelResponse>> GetProviderModelsAsync(
            ResourceNamespace @namespace,
            string providerName,
            ResourceScopeRef contextScope,
            CancellationToken cancellationToken)
        {
            RequestedModelContextScope = contextScope;
            return GetProviderModelsAsync(@namespace, providerName, cancellationToken);
        }

        public Task<ModelProviderStatusResponse> GetProviderStatusAsync(string providerName, CancellationToken cancellationToken) =>
            Task.FromResult(new ModelProviderStatusResponse(providerName, "available", DateTimeOffset.UnixEpoch, null,
                RefreshCalls > 0 ? new() { State = "queued" } : new() { State = "succeeded", LastSuccessAt = DateTimeOffset.UnixEpoch }));

        public Task<ResourceSnapshot<ModelProviderResource>> CreateModelProviderAsync(CreateModelProviderRequest request, CancellationToken cancellationToken)
        {
            CreatedRequest = request;
            return Task.FromResult(new ResourceSnapshot<ModelProviderResource>(new ModelProviderResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ModelResourceKinds.ModelProvider,
                Metadata = new ResourceMetadata { Name = request.Name, Namespace = ResourceNamespace.Parse(request.Namespace) },
                ScopeRef = request.ScopeRef,
                Definition = request.Properties
            }, "\"provider-created\""));
        }
        public Task<ModelProviderStatusResponse> RefreshProviderModelsAsync(ResourceNamespace @namespace, string providerName, CancellationToken cancellationToken)
        {
            RefreshCalls++;
            RefreshedProvider = providerName;
            if (FailRefresh)
            {
                throw new AgentstrationApiException("Ollama is unavailable.", "ollama-unavailable");
            }

            return Task.FromResult(new ModelProviderStatusResponse(providerName, "unknown", DateTimeOffset.MinValue, null, new() { State = "queued" }));
        }
        public Task<ResourceSnapshot<ModelProviderResource>> UpdateModelProviderAsync(string providerName, PutModelProviderRequest request, string etag, CancellationToken cancellationToken)
        {
            UpdateEtag = etag; UpdatedRequest = request;
            return Task.FromResult(new ResourceSnapshot<ModelProviderResource>((Replacement ?? ProviderResource(providerName)) with { Definition = request.Properties }, "\"provider-updated\""));
        }
        public Task DeleteModelProviderAsync(string providerName, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ModelProviderStatusResponse> TestProviderAsync(string providerName, CancellationToken cancellationToken) => throw new NotSupportedException();

        private ModelProviderResource ProviderResource(string name) => new()
        {
            Uid = ProviderUid,
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ModelResourceKinds.ModelProvider,
            Metadata = new ResourceMetadata { Name = name, Namespace = ProviderNamespace },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new ModelProviderProperties
            {
                DisplayName = "Local Ollama",
                Extension = new ResourceReference("ollama-extension", @namespace: ProviderNamespace),
                ContributionId = "ollama",
                ValueBindings = InitialBindings
            }
        };
    }

    private sealed class StubExtensionsClient(IReadOnlyList<ExtensionResponse> extensions) : IExtensionsClient
    {
        public TaskCompletionSource<IReadOnlyList<ExtensionResponse>>? Pending { get; set; }
        public Task<IReadOnlyList<ExtensionResponse>> GetExtensionsAsync(CancellationToken cancellationToken) =>
            Pending?.Task.WaitAsync(cancellationToken) ?? Task.FromResult(extensions);
        public Task<IReadOnlyList<ExtensionRegistrationResource>> GetRegistrationsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ExtensionRegistrationResource>> GetRegistrationAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ExtensionRegistrationResource>> CreateRegistrationAsync(CreateExtensionRegistrationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ExtensionRegistrationResource>> UpdateRegistrationAsync(ResourceNamespace @namespace, string name, PutExtensionRegistrationRequest request, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteRegistrationAsync(ResourceNamespace @namespace, string name, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StubParametersClient : IParametersClient
    {
        private readonly List<ParameterResource> resources = [];
        public Task<IReadOnlyList<ParameterResource>> GetParametersAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ParameterResource>>(resources.ToArray());
        public Task<IReadOnlyList<ResourceScopeTargetResponse>> GetScopeTargetsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ParameterResource>> GetParameterAsync(string name, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => throw new NotSupportedException();
        public async Task<ResourceSnapshot<ParameterResource>> CreateParameterAsync(CreateParameterRequest request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            var resource = new ParameterResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ParameterResourceKinds.Parameter,
                Metadata = new() { Name = request.Name },
                ScopeRef = request.ScopeRef,
                Definition = request.Properties
            };
            resources.Add(resource);
            return new ResourceSnapshot<ParameterResource>(resource, "\"parameter-etag\"");
        }
        public Task<ResourceSnapshot<ParameterResource>> UpdateParameterAsync(string name, ResourceScopeRef scopeRef, PutParameterRequest request, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteParameterAsync(string name, ResourceScopeRef scopeRef, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ParameterUsagesResponse> GetParameterUsagesAsync(string name, ResourceScopeRef scopeRef, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StubSecretsClient : ISecretsClient
    {
        private readonly List<SecretResponse> resources = [];
        public bool FailReads { get; set; }
        public int ReadCount { get; private set; }
        public Task<IReadOnlyList<SecretResponse>> GetSecretsAsync(CancellationToken cancellationToken)
        {
            ReadCount++;
            if (FailReads) throw new AgentstrationApiException("The owner secret catalogue is unavailable in this context.", "secret-catalogue", System.Net.HttpStatusCode.InternalServerError);
            return Task.FromResult<IReadOnlyList<SecretResponse>>(resources.ToArray());
        }
        public Task<IReadOnlyList<VaultResponse>> GetVaultsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<VaultResponse>>([new(new VaultResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Vault,
            Metadata = new() { Name = "local-vault" },
            ScopeRef = WorkspaceScope,
            Definition = new VaultProperties { DisplayName = "Local vault", ProviderType = "local" }
        }, "available"), new(new VaultResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Vault,
            Metadata = new() { Name = "instance-vault" },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new VaultProperties { DisplayName = "Instance vault", ProviderType = "local" }
        }, "available")]);
        public Task<ResourceSnapshot<VaultResponse>> GetVaultAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<VaultResource>> CreateVaultAsync(CreateVaultRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<VaultResource>> UpdateVaultAsync(string name, PutVaultRequest request, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteVaultAsync(string name, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<VaultInitializationResponse> InitializeVaultAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<SecretResponse>> GetSecretAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<SecretResource>> CreateSecretAsync(CreateSecretRequest request, CancellationToken cancellationToken)
        {
            var resource = new SecretResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SecretResourceKinds.Secret,
                Metadata = new() { Name = request.Name },
                ScopeRef = request.ScopeRef,
                Definition = request.Properties
            };
            resources.Add(new(resource, "Missing", false));
            return Task.FromResult(new ResourceSnapshot<SecretResource>(resource, "\"secret-etag\""));
        }
        public Task<ResourceSnapshot<SecretResource>> UpdateSecretAsync(string name, PutSecretRequest request, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetSecretValueAsync(string name, string value, CancellationToken cancellationToken)
        {
            var index = resources.FindIndex(value => value.Resource.Name == name);
            resources[index] = resources[index] with { ValueStatus = "Configured", ValueConfigured = true };
            return Task.CompletedTask;
        }
        public Task DeleteSecretValueAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteSecretAsync(string name, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SecretUsagesResponse> GetSecretUsagesAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StubModelProfilesClient : IModelProfilesClient
    {
        public Task<IReadOnlyList<ModelProfileSummaryResponse>> GetModelProfilesAsync(string? search, string? provider, string? status, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(string profileName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ModelProfileResource>> CreateModelProfileAsync(CreateModelProfileRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ModelProfileResource>> UpdateModelProfileAsync(string profileName, PutModelProfileRequest request, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteModelProfileAsync(string profileName, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(string profileName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(string profileName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ModelProfileOptionMigrationPreviewResponse>> PreviewOptionMigrationAsync(ResourceNamespace @namespace, string profileName, string targetVersion, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ModelProfileResource>> ApplyOptionMigrationAsync(ResourceNamespace @namespace, string profileName, string targetVersion, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class ExistingModelProfilesClient(bool hasUsages = true) : IModelProfilesClient
    {
        public string ReadEtag { get; set; } = "\"profile-etag\"";
        public AgentstrationApiException? ReadFailure { get; set; }
        public PutModelProfileRequest? UpdatedRequest { get; private set; }
        public string? UpdateEtag { get; private set; }
        public ModelProfileUsagesResponse? UsagesOverride { get; set; }
        public Task<ModelProfileUsagesResponse>? PendingUsages { get; set; }
        public ResourceScopeRef? RequestedProfileContextScope { get; private set; }
        public ResourceScopeRef? RequestedUsageContextScope { get; private set; }
        public ResourceScopeRef? RequestedResolutionContextScope { get; private set; }

        public ModelProfileResource Profile { get; set; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ModelResourceKinds.ModelProfile,
            Uid = Guid.Parse("eab7e957-a397-4bc0-ab45-8db6cc283005"),
            Metadata = new ResourceMetadata { Name = "shared-reasoning" },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new ModelProfileProperties
            {
                DisplayName = "Shared reasoning",
                Provider = new ResourceReference("ollama/local", ResourceScopeRef.Instance, ProviderNamespace),
                Model = new ModelSelection { Name = "qwen3" }
            }
        };

        private static readonly ModelProfileUsagesResponse Usages = new([
            new(AgentResourceKinds.Agent, "instance-assistant", "instance-assistant", "Instance assistant",
                ResourceNamespace.DefaultValue, ResourceScopeRef.Instance, "Instance"),
            new(AgentResourceKinds.Agent, "workspace-assistant", "workspace-assistant", "Workspace assistant",
                ResourceNamespace.DefaultValue, WorkspaceScope, "Default workspace")
        ], 2);

        public Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(
            string profileName,
            CancellationToken cancellationToken) =>
            ReadFailure is { } exception ? Task.FromException<ResourceSnapshot<ModelProfileResource>>(exception) : Task.FromResult(new ResourceSnapshot<ModelProfileResource>(Profile, ReadEtag));

        public Task<ResourceSnapshot<ModelProfileResource>> GetModelProfileAsync(
            ResourceNamespace @namespace,
            string profileName,
            ResourceScopeRef scopeRef,
            ResourceScopeRef contextScope,
            CancellationToken cancellationToken)
        {
            RequestedProfileContextScope = contextScope;
            return GetModelProfileAsync(profileName, cancellationToken);
        }

        public Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(
            string profileName,
            CancellationToken cancellationToken) => PendingUsages ?? Task.FromResult(UsagesOverride ?? (hasUsages
                ? Usages
                : new ModelProfileUsagesResponse([], 0)));

        public Task<ModelProfileUsagesResponse> GetModelProfileUsagesAsync(
            ResourceNamespace @namespace,
            string profileName,
            ResourceScopeRef scopeRef,
            ResourceScopeRef contextScope,
            CancellationToken cancellationToken)
        {
            RequestedUsageContextScope = contextScope;
            return GetModelProfileUsagesAsync(profileName, cancellationToken);
        }

        public Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(
            string profileName,
            CancellationToken cancellationToken) => Task.FromResult(new ModelProfileResolutionResponse(
                new(Profile.Name, Profile.Name, Profile.Definition.DisplayName,
                    Profile.Namespace.Value, Profile.ScopeRef),
                new("ollama/local", "ollama/local", "Local Ollama", "ollama", "available",
                    ProviderNamespace.Value),
                new("qwen3", "available"),
                new(Profile.Definition.Generation, Profile.Definition.Reasoning, Profile.Definition.Output),
                "available",
                []));

        public Task<ModelProfileResolutionResponse> GetModelProfileResolutionAsync(
            ResourceNamespace @namespace,
            string profileName,
            ResourceScopeRef scopeRef,
            ResourceScopeRef contextScope,
            CancellationToken cancellationToken)
        {
            RequestedResolutionContextScope = contextScope;
            return GetModelProfileResolutionAsync(profileName, cancellationToken);
        }

        public Task<IReadOnlyList<ModelProfileSummaryResponse>> GetModelProfilesAsync(string? search, string? provider, string? status, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ModelProfileResource>> CreateModelProfileAsync(CreateModelProfileRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ModelProfileResource>> UpdateModelProfileAsync(string profileName, PutModelProfileRequest request, string etag, CancellationToken cancellationToken)
        {
            UpdatedRequest = request; UpdateEtag = etag;
            Profile = Profile with { Definition = request.Properties, Generation = Profile.Generation + 1 };
            ReadEtag = "\"profile-saved\"";
            return Task.FromResult(new ResourceSnapshot<ModelProfileResource>(Profile, ReadEtag));
        }
        public Task DeleteModelProfileAsync(string profileName, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ModelProfileOptionMigrationPreviewResponse>> PreviewOptionMigrationAsync(ResourceNamespace @namespace, string profileName, string targetVersion, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<ModelProfileResource>> ApplyOptionMigrationAsync(ResourceNamespace @namespace, string profileName, string targetVersion, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
