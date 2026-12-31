using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Tools;
using Agentstration.Tools.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class NewToolDefinitionTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Guid.Parse("11111111-1111-1111-1111-111111111111"));

    [TestMethod]
    [DataRow("flow", "Instance")]
    [DataRow("relay", "Instance")]
    [DataRow("flow", "Tenant")]
    [DataRow("relay", "Tenant")]
    [DataRow("flow", "Workspace")]
    [DataRow("relay", "Workspace")]
    public async Task BothKindsUseTheSelectedResourceOwnershipScope(string kind, string scopeKind)
    {
        var owner = scopeKind switch { "Instance" => ResourceScopeRef.Instance, "Tenant" => ResourceScopeRef.Tenant(Guid.Parse("22222222-2222-2222-2222-222222222222")), _ => Scope };
        using var api = new ApiHandler { OwnerScope = owner };
        using var context = Context(api, owner);
        context.Services.AddSingleton<IResourceScopeInventoryClient>(new ResourceScopeInventoryApiClient(new HttpClient(api) { BaseAddress = new("https://example.test/") }));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/tools/definitions/new?context={Uri.EscapeDataString(owner.Value)}&toolKind={kind}&source={(kind == "relay" ? "source.v2.4.0" : "")}");
        var rendered = context.Render<NewToolDefinition>();
        Identity(rendered);
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid='creation-wizard-next']").HasAttribute("disabled")));
        var picker = rendered.Find("[data-testid='resource-scope-picker']");
        Assert.IsTrue(picker.QuerySelectorAll("option").Any(option => option.GetAttribute("value") == owner.Value));
        Assert.IsTrue(picker.QuerySelectorAll("option").Last().HasAttribute("disabled"));
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        if (kind == "flow") rendered.WaitForElement("[data-testid='tool-definition-flow']").Change($"{owner}|default|source-flow");
        else rendered.WaitForElement("[data-testid='relay-source']");
        rendered.WaitForAssertion(() => Assert.AreEqual("true", rendered.Find("[data-wizard-step=configuration]").GetAttribute("data-step-complete")));
        await CreateAsync(rendered);
        rendered.WaitForAssertion(() => Assert.IsNotNull(api.Created));
        Assert.AreEqual(kind, api.Created!.Properties is RelayToolDefinitionProperties ? "relay" : "flow");
        Assert.IsFalse(api.Created.Properties.Publish);
        Assert.AreEqual(owner, api.Created.ScopeRef);
        Assert.IsTrue(api.Requests.Where(request => request.Path is "/api/flows" or "/api/tools" or "/api/parameters" or "/api/secrets" || request.Path.Contains("/versions", StringComparison.Ordinal)).All(request => request.Context == owner.Value));
        StringAssert.Contains(navigation.Uri, "context=" + Uri.EscapeDataString(owner.Value));
    }

    [TestMethod]
    public async Task CreationFollowsAWorkspaceContextRefreshedAfterTheFormIsRendered()
    {
        using var api = new ApiHandler();
        using var context = Context(api, ResourceScopeRef.Instance);
        var provider = new MutableContextProvider { Snapshot = SnapshotFor(ResourceScopeRef.Instance) };
        var state = new ConsoleContextState(provider);
        context.Services.RemoveAll<ConsoleContextState>();
        context.Services.AddSingleton(state);
        var rendered = context.Render<NewToolDefinition>();
        Identity(rendered);
        Assert.IsFalse(rendered.Find("[data-testid='creation-wizard-next']").HasAttribute("disabled"));

        provider.Snapshot = SnapshotFor(Scope);
        await rendered.InvokeAsync(() => state.LoadAsync(default));

        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid='creation-wizard-next']").HasAttribute("disabled")));
        Assert.AreEqual("Search", rendered.Find("[data-testid='tool-definition-display-name']").GetAttribute("value"));
        Assert.HasCount(0, rendered.FindAll("[role='alert']"));
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        rendered.WaitForElement("[data-testid='tool-definition-flow']").Change($"{Scope}|default|source-flow");
        rendered.WaitForAssertion(() => Assert.AreEqual("true", rendered.Find("[data-wizard-step=configuration]").GetAttribute("data-step-complete")));
        provider.Snapshot = SnapshotFor(ResourceScopeRef.Instance);
        await rendered.InvokeAsync(() => state.LoadAsync(default));
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid='creation-wizard-next']").HasAttribute("disabled")));
        Assert.HasCount(0, rendered.FindAll("[data-testid='tool-definition-create-draft']"));

        provider.Snapshot = SnapshotFor(Scope);
        await rendered.InvokeAsync(() => state.LoadAsync(default));
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        Assert.AreEqual("", rendered.WaitForElement("[data-testid='tool-definition-flow']").GetAttribute("value") ?? "");
        Assert.IsFalse(api.Requests.Any(request => request.Method == HttpMethod.Post && request.Path == "/api/tooldefinitions"));
    }

    [TestMethod]
    public async Task CreationFollowsTheWorkspaceQueryWhenTheSamePageIsReused()
    {
        using var api = new ApiHandler();
        using var context = Context(api, ResourceScopeRef.Instance);
        context.Services.RemoveAll<IConsoleNavigationContext>();
        context.Services.AddAgentstrationWebComponents();
        context.Services.AddSingleton(new ConsoleContextState(new MutableContextProvider { Snapshot = SnapshotFor(ResourceScopeRef.Instance) }));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/tools/definitions/new?context=%2Finstance");
        var rendered = context.Render<NewToolDefinition>();
        Identity(rendered);
        Assert.IsFalse(rendered.Find("[data-testid='creation-wizard-next']").HasAttribute("disabled"));

        await rendered.InvokeAsync(() => navigation.NavigateTo($"/tools/definitions/new?context={Uri.EscapeDataString(Scope.Value)}"));
        var dialog = rendered.WaitForElement("[role=alertdialog]");
        Assert.Contains("context=%2Finstance", navigation.Uri);
        await dialog.QuerySelector(".button-danger")!.ClickAsync(new());

        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid='creation-wizard-next']").HasAttribute("disabled")));
        Assert.AreEqual("Search", rendered.Find("[data-testid='tool-definition-display-name']").GetAttribute("value"));
        Assert.HasCount(0, rendered.FindAll("[role='alert']"));
    }

    [TestMethod]
    public void CreationWaitsForTheSelectedWorkspaceWhenTheLayoutLoadsContextAsynchronously()
    {
        using var api = new ApiHandler();
        using var context = Context(api);
        var navigation = new CreationContext(null);
        var provider = new DeferredContextProvider();
        context.Services.RemoveAll<IConsoleNavigationContext>();
        context.Services.RemoveAll<ConsoleContextState>();
        context.Services.AddSingleton<IConsoleNavigationContext>(navigation);
        context.Services.AddSingleton(new ConsoleContextState(provider));
        var rendered = context.Render<NewToolDefinition>();
        Assert.HasCount(0, rendered.FindAll("[data-testid='creation-wizard-next']"));
        provider.Completion.SetResult(SnapshotFor(Scope));
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid='creation-wizard-next']").HasAttribute("disabled")));
        Assert.AreEqual(Scope.Value, navigation.ScopeRef);
        Assert.HasCount(0, api.Requests);
    }

    [TestMethod]
    [DataRow("en-US", "From a Flow", "Tool relay", "Enter a display name", "Choose the ownership scope of this definition")]
    [DataRow("fr-FR", "À partir d’un Flow", "Relais d’un Tool", "Renseignez un nom d’affichage", "Choisissez le périmètre propriétaire de cette définition")]
    public async Task CreationStartsWithIdentityAndKindWithoutWritingOrLoadingSources(string culture, string flowLabel, string relayLabel, string invalidLabel, string scopeHelp)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new ApiHandler();
        using var context = Context(api);
        var rendered = context.Render<NewToolDefinition>();
        StringAssert.Contains(rendered.Markup, flowLabel);
        StringAssert.Contains(rendered.Markup, relayLabel);
        StringAssert.Contains(rendered.Markup, scopeHelp);
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("review"));
        Assert.AreEqual("false", rendered.Find("[data-wizard-step=identity]").GetAttribute("data-step-complete"));
        await CreateAsync(rendered);
        Assert.AreEqual("identity", rendered.FindComponent<CreationWizard>().Instance.CurrentStepId);
        StringAssert.Contains(rendered.Find("[role='alert']").TextContent, invalidLabel);
        Assert.IsTrue(rendered.FindAll("[data-testid='tool-definition-identity']").Count == 1);
        Assert.HasCount(0, api.Requests);
        Identity(rendered);
        Assert.HasCount(0, rendered.FindAll("[role='alert']"));
        rendered.Find("[data-testid='tool-definition-initial-version']").Change("2.01.0");
        await CreateAsync(rendered);
        Assert.AreEqual("identity", rendered.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.HasCount(0, api.Requests);

    }

    [TestMethod]
    public async Task FlowDraftPinsItsOwnVersionAndExactFlowVersionWithoutPublishing()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new ApiHandler();
        using var context = Context(api);
        var rendered = context.Render<NewToolDefinition>();
        Identity(rendered);
        rendered.Find("[data-testid='tool-definition-initial-version']").Change("4.2.0");
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        rendered.WaitForElement("[data-testid='tool-definition-flow']").Change($"{Scope}|default|source-flow");
        rendered.WaitForAssertion(() => Assert.AreEqual("true", rendered.Find("[data-wizard-step=configuration]").GetAttribute("data-step-complete")));
        rendered.Find("[data-testid='tool-definition-version']").Change("2.3.0");
        rendered.WaitForAssertion(() => StringAssert.Contains(rendered.Markup, "published Flow version 2.3.0"));
        await CreateAsync(rendered);
        rendered.WaitForAssertion(() => Assert.IsNotNull(api.Created));
        var flow = (FlowToolDefinitionProperties)api.Created!.Properties;
        Assert.AreEqual("4.2.0", flow.Version);
        Assert.AreEqual("2.3.0", flow.Flow.Version);
        Assert.AreEqual(Scope, flow.Flow.ScopeRef);
        Assert.IsFalse(flow.Flow.UseActiveVersion);
        Assert.IsFalse(flow.Publish);
        Assert.HasCount(1, api.Requests.Where(request => request.Method == HttpMethod.Post && request.Path == "/api/tooldefinitions").ToArray());
        Assert.IsFalse(api.Requests.Any(request => request.Method == HttpMethod.Post && request.Path.Contains("/versions", StringComparison.Ordinal)));
        StringAssert.Contains(context.Services.GetRequiredService<NavigationManager>().Uri, "/tools/definitions/search?namespace=default");
    }

    [TestMethod]
    public async Task RelayConfigurationAndIdentitySurviveBackAndKindChangesAndCreateOnlyADraft()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new ApiHandler();
        using var context = Context(api);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/tools/definitions/new?toolKind=relay&source=source.v2.4.0");
        var rendered = context.Render<NewToolDefinition>();
        Identity(rendered);
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        rendered.WaitForElement("[data-testid='relay-source']");
        Assert.HasCount(0, rendered.FindAll("[data-testid='relay-publish-review']"));
        Assert.HasCount(0, rendered.FindAll(".section-tabs"));
        rendered.Find("[data-testid='relay-binding-kind']").Change("Literal");
        rendered.WaitForElement(".relay-binding [data-testid='schema-raw-mode']").Click();
        rendered.Find(".relay-binding textarea").Input("\"hr\"");
        rendered.WaitForAssertion(() => Assert.AreEqual("true", rendered.Find("[data-wizard-step=configuration]").GetAttribute("data-step-complete")));
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("identity"));
        Assert.AreEqual("Search", rendered.Find("[data-testid='tool-definition-display-name']").GetAttribute("value"));
        rendered.Find("[data-testid='tool-definition-kind-flow'] input").Change("flow");
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        Assert.AreEqual("configuration", rendered.FindComponent<CreationWizard>().Instance.CurrentStepId);
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("identity"));
        rendered.Find("[data-testid='tool-definition-kind-relay'] input").Change("relay");
        rendered.Find("[data-testid='tool-definition-initial-version']").Change("1.1.0");
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        Assert.AreEqual("\"hr\"", rendered.Find(".relay-binding textarea").GetAttribute("value"));
        await CreateAsync(rendered);
        rendered.WaitForAssertion(() => Assert.IsNotNull(api.Created));
        var relay = (RelayToolDefinitionProperties)api.Created!.Properties;
        Assert.AreEqual("1.1.0", relay.Version);
        Assert.AreEqual(api.Source.Uid, relay.Target.Uid);
        Assert.AreEqual(api.Source.Generation, relay.Target.Generation);
        Assert.AreEqual("hr", ((LiteralToolArgumentBinding)relay.Bindings.Single()).Value.GetString());
        Assert.IsFalse(relay.Publish);
        Assert.HasCount(1, api.Requests.Where(request => request.Method == HttpMethod.Post).ToArray());
    }

    [TestMethod]
    public async Task InvalidRelayRetryDelayReturnsToConfigurationWithoutCreating()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new ApiHandler();
        using var context = Context(api);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/tools/definitions/new?toolKind=relay&source=source.v2.4.0");
        var rendered = context.Render<NewToolDefinition>();
        Identity(rendered);
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        rendered.WaitForElement("[data-testid='relay-source']");
        rendered.Find("[data-testid='relay-binding-kind']").Change("Literal");
        rendered.WaitForElement(".relay-binding [data-testid='schema-raw-mode']").Click();
        rendered.Find(".relay-binding textarea").Input("\"hr\"");
        const string policy = "[data-testid='technical-retry-policy']";
        const string delay = policy + " input[id$='-initial']";
        rendered.Find(policy + " select[id$='-source']").Change("custom");
        rendered.WaitForElement(delay).Change("2");

        rendered.Find(delay).Change("-1");
        await CreateAsync(rendered);

        Assert.AreEqual("configuration", rendered.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.AreEqual("-1", rendered.Find(delay).GetAttribute("value"));
        Assert.IsNull(api.Created);
        Assert.HasCount(0, api.Requests.Where(request => request.Method == HttpMethod.Post).ToArray());

        rendered.Find(delay).Change("3");
        await CreateAsync(rendered);

        rendered.WaitForAssertion(() => Assert.IsNotNull(api.Created));
        var relay = (RelayToolDefinitionProperties)api.Created!.Properties;
        Assert.AreEqual(TimeSpan.FromSeconds(3), relay.Execution.TechnicalRetry?.InitialDelay);
        Assert.HasCount(1, api.Requests.Where(request => request.Method == HttpMethod.Post).ToArray());
    }

    [TestMethod]
    public async Task MultipleSourcePublicationsRequireAnExplicitVersionChoice()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new ApiHandler();
        using var context = Context(api);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/tools/definitions/new?toolKind=relay");
        var rendered = context.Render<NewToolDefinition>();
        Identity(rendered);
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        var select = rendered.WaitForElement("[data-testid='relay-source-tool']");
        select.Change(select.QuerySelectorAll("option")[1].GetAttribute("value"));
        Assert.AreEqual("", rendered.Find("[data-testid='relay-source']").GetAttribute("value"));
        Assert.AreEqual("false", rendered.Find("[data-wizard-step=configuration]").GetAttribute("data-step-complete"));
        rendered.Find("[data-testid='relay-source']").Change($"{api.Source.Uid:D}:{api.Source.Generation}");
        Assert.AreEqual("true", rendered.Find("[data-wizard-step=configuration]").GetAttribute("data-step-complete"));
        var sourceGroup = rendered.Find("[data-testid='relay-source-tool']").GetAttribute("value");
        rendered.Find("[data-testid='relay-source']").Change("");
        Assert.AreEqual(sourceGroup, rendered.Find("[data-testid='relay-source-tool']").GetAttribute("value"));
        Assert.HasCount(3, rendered.FindAll("[data-testid='relay-source'] option"));
    }

    [TestMethod]
    public async Task WriteFailureRetainsRelayInputsAndAllowsAnExplicitRetry()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new ApiHandler { RejectNextCreate = true };
        using var context = Context(api);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/tools/definitions/new?source=source.v2.4.0");
        var rendered = context.Render<NewToolDefinition>();
        Identity(rendered);
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        rendered.WaitForElement("[data-testid='relay-source']");
        await CreateAsync(rendered);
        rendered.WaitForAssertion(() => StringAssert.Contains(rendered.Markup, "Already exists"));
        Assert.IsNull(api.Created);
        Assert.AreEqual("true", rendered.Find("[data-wizard-step=configuration]").GetAttribute("data-step-complete"));
        await CreateAsync(rendered);
        rendered.WaitForAssertion(() => Assert.IsNotNull(api.Created));
        Assert.AreEqual(api.Source.Uid, ((RelayToolDefinitionProperties)api.Created!.Properties).Target.Uid);
    }

    [TestMethod]
    public void MissingContextCannotCreateToolDefinitions()
    {
        using var api = new ApiHandler();
        using var context = Context(api, ResourceScopeRef.Instance);
        context.Services.RemoveAll<ConsoleContextState>();
        context.Services.AddSingleton(new ConsoleContextState(new UnavailableContextProvider()));
        var rendered = context.Render<NewToolDefinition>();
        Assert.IsTrue(rendered.Find("[data-testid='creation-wizard-next']").HasAttribute("disabled"));
        Assert.HasCount(0, api.Requests);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SourceHomonymsRequireAnExactOwnerBeforeAutomaticSelection(bool exactOwner)
    {
        using var api = new ApiHandler { IncludeSourceHomonym = true };
        using var context = Context(api);
        var query = "/tools/definitions/new?toolKind=relay&source=source.v2.4.0" + (exactOwner ? "&sourceScopeRef=" + Uri.EscapeDataString(Scope.Value) : "");
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(query);
        var cut = context.Render<NewToolDefinition>();
        Identity(cut);
        await cut.InvokeAsync(() => cut.FindComponent<CreationWizard>().Instance.GoToStepAsync("configuration"));
        var selector = cut.WaitForElement("[data-testid=relay-source]");
        if (exactOwner) Assert.AreEqual($"{api.Source.Uid:D}:{api.Source.Generation}", selector.GetAttribute("value"));
        else Assert.AreEqual("", selector.GetAttribute("value"));
        Assert.IsNull(api.Created);
        Assert.AreEqual(exactOwner.ToString().ToLowerInvariant(), cut.Find("[data-wizard-step=configuration]").GetAttribute("data-step-complete"));
    }

    [TestMethod]
    [DataRow("flow")]
    [DataRow("relay")]
    public async Task NextAndHeaderAllowIncompleteStepsButFinishStillValidatesTheIdentity(string kind)
    {
        using var api = new ApiHandler(); using var context = Context(api);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/tools/definitions/new?toolKind=" + kind);
        var cut = context.Render<NewToolDefinition>();
        var form = cut.FindComponent<Microsoft.AspNetCore.Components.Forms.EditForm>().Instance;
        await cut.InvokeAsync(() => cut.FindComponent<CreationWizard>().Instance.ContinueAsync());
        Assert.AreEqual("configuration", cut.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.AreEqual("false", cut.Find("[data-wizard-step=identity]").GetAttribute("data-step-complete"));
        await CreateAsync(cut);
        Assert.AreEqual("identity", cut.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.AreSame(form, cut.FindComponent<Microsoft.AspNetCore.Components.Forms.EditForm>().Instance);
        Assert.IsNull(api.Created);
        Assert.IsFalse(api.Requests.Any(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task RelayCreatorDialogsRemainOutsideTheWizardFormAndCancelKeepsItsState()
    {
        using var api = new ApiHandler(); using var context = Context(api);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/tools/definitions/new?toolKind=relay&source=source.v2.4.0");
        var cut = context.Render<NewToolDefinition>(); Identity(cut);
        var wizard = cut.FindComponent<CreationWizard>().Instance;
        await cut.InvokeAsync(() => wizard.GoToStepAsync("configuration"));
        cut.Find("[data-requirement-id='/collection'] [data-testid=relay-binding-kind]").Change("Parameter");
        cut.Find("[data-testid=relay-binding-create]").Click();
        var dialog = cut.Find("[role=dialog]");
        Assert.IsNull(dialog.Closest("form"));
        Assert.IsEmpty(cut.FindAll("form form"));
        await dialog.QuerySelector(".dialog-actions .button-secondary")!.ClickAsync(new());
        Assert.IsEmpty(cut.FindAll("[role=dialog]"));
        await cut.InvokeAsync(() => wizard.GoToStepAsync("identity"));
        Assert.AreEqual("Search", cut.Find("[data-testid=tool-definition-display-name]").GetAttribute("value"));
        Assert.IsNull(api.Created);
    }

    [TestMethod]
    public async Task PrerenderKeepsTheWizardAndNativeFormLocked()
    {
        using var api = new ApiHandler(); using var context = Context(api);
        await using var renderer = new HtmlRenderer(context.Services, context.Services.GetRequiredService<ILoggerFactory>());
        var markup = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<NewToolDefinition>()).ToHtmlString());
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(markup);
        Assert.IsTrue(document.QuerySelector("form > fieldset")!.HasAttribute("disabled"));
        Assert.IsTrue(document.QuerySelectorAll(".creation-wizard-progress button, .creation-wizard-actions button").All(button => button.HasAttribute("disabled")));
        Assert.IsNull(api.Created);
    }

    [TestMethod]
    public async Task AReaderCannotCreateWithAValidSelectedScope()
    {
        using var api = new ApiHandler(); using var context = Context(api);
        context.Services.RemoveAll<ConsoleContextState>();
        context.Services.AddSingleton(new ConsoleContextState(new MutableContextProvider
        {
            Snapshot = SnapshotFor(Scope) with { Permissions = new HashSet<string> { "resources/read" } }
        }));
        var cut = context.Render<NewToolDefinition>();
        Assert.IsTrue(cut.WaitForElement("form > fieldset").HasAttribute("disabled"));
        Assert.IsTrue(cut.FindComponent<CreationWizard>().Instance.Disabled);
        Assert.IsNotNull(cut.FindComponent<ResourceReadOnlyNotice>());
        await cut.InvokeAsync(cut.FindComponent<CreationWizard>().Instance.FinishAsync);
        Assert.IsNull(api.Created);
        Assert.HasCount(0, api.Requests);
    }

    private static async Task CreateAsync(IRenderedComponent<NewToolDefinition> rendered)
    {
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("review"));
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.FinishAsync());
    }

    private static void Identity(IRenderedComponent<NewToolDefinition> rendered) => rendered.WaitForElement("[data-testid='tool-definition-display-name']").Change("Search");

    private static BunitContext Context(ApiHandler handler, ResourceScopeRef? owner = null)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var navigation = new CreationContext(owner ?? Scope);
        context.Services.AddSingleton<IConsoleNavigationContext>(navigation);
        context.Services.AddSingleton(new ConsoleContextState(navigation));
        var http = new HttpClient(handler) { BaseAddress = new("https://example.test/") };
        context.Services.AddSingleton<IToolDefinitionsClient>(new ToolDefinitionsApiClient(http));
        context.Services.AddSingleton<IFlowApiClient>(new FlowApiClient(http));
        context.Services.AddSingleton<IToolsClient>(new ToolsApiClient(http));
        context.Services.AddSingleton<IParametersClient>(new ParametersApiClient(http));
        context.Services.AddSingleton<ISecretsClient>(new SecretsApiClient(http));
        context.Services.AddSingleton<ISchemasClient>(new SchemasApiClient(http));
        return context;
    }

    internal static ConsoleContextSnapshot SnapshotFor(ResourceScopeRef scope) => new(
        Guid.Empty, "Fixture administrator", scope.Value, scope.Kind switch { ResourceScopeKind.Workspace => ConsoleContextKind.Workspace, ResourceScopeKind.Tenant => ConsoleContextKind.Tenant, _ => ConsoleContextKind.Instance },
        Guid.Empty, "dev", "Development", scope.TargetId ?? Guid.Empty, "default", "Default workspace", new HashSet<string> { "resources/read", "resources/write" }, [], []);

    private sealed class UnavailableContextProvider : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromException<ConsoleContextSnapshot>(new HttpRequestException("Context unavailable"));
    }

    private sealed class DeferredContextProvider : IConsoleContextProvider
    {
        public TaskCompletionSource<ConsoleContextSnapshot> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Completion.Task;
    }

    private sealed class MutableContextProvider : IConsoleContextProvider
    {
        public required ConsoleContextSnapshot Snapshot { get; set; }
        public async Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            return Snapshot;
        }
    }

    private sealed class CreationContext(ResourceScopeRef? scope) : IConsoleNavigationContext, IConsoleContextProvider
    {
        public string? ScopeRef { get; private set; } = scope?.Value;
        public string AddToUri(string uri) => uri;
        public void SetSelectedScopeRef(string? scopeRef) => ScopeRef = scopeRef;
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(SnapshotFor(scope ?? Scope));
    }

    private sealed class ApiHandler : HttpMessageHandler
    {
        private static readonly Guid DefinitionUid = Guid.Parse("22222222-2222-2222-2222-222222222222");
        public ToolResource Source { get; } = Tool("2.4.0");
        public ResourceScopeRef OwnerScope { get; set; } = Scope;
        public CreateToolDefinitionRequest? Created { get; private set; }
        public bool RejectNextCreate { get; set; }
        public bool IncludeSourceHomonym { get; set; }
        public List<(HttpMethod Method, string Path, string? Context)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path, request.Headers.TryGetValues(ConsoleContextHeaders.Name, out var contexts) ? contexts.Single() : null));
            if (path == "/api/resource-scopes/targets") return Ok(new[]
            {
                new ResourceScopeTargetResponse(ResourceScopeRef.Instance, ResourceScopeKind.Instance, "Instance", true),
                new ResourceScopeTargetResponse(ResourceScopeRef.Tenant(Guid.Parse("22222222-2222-2222-2222-222222222222")), ResourceScopeKind.Tenant, "Development", true),
                new ResourceScopeTargetResponse(Scope, ResourceScopeKind.Workspace, "Default workspace", true),
                new ResourceScopeTargetResponse(ResourceScopeRef.Workspace(Guid.Parse("33333333-3333-3333-3333-333333333333")), ResourceScopeKind.Workspace, "Read only", false)
            });
            if (path == "/api/flows") return Ok(new FlowPageResponse([new("source-flow", "Source Flow", null, FlowKind.Workflow, "2.4.0", true, "2.4.0", DateTimeOffset.UnixEpoch) { ScopeRef = OwnerScope }], null));
            if (path.EndsWith("/versions", StringComparison.Ordinal)) return Ok(new[] { Version("2.4.0"), Version("2.3.0") });
            if (path.Contains("/versions/", StringComparison.Ordinal)) return Ok(Version(path.Split('/')[^1]));
            if (path == "/api/tools")
            {
                var catalog = new List<ToolResource> { Source with { ScopeRef = OwnerScope }, Tool("2.3.0") with { ScopeRef = OwnerScope } };
                if (IncludeSourceHomonym) catalog.Add(Tool("2.4.0") with { ScopeRef = ResourceScopeRef.Instance });
                return Ok(new { value = catalog });
            }
            if (path is "/api/parameters" or "/api/secrets") return Ok(Array.Empty<object>());
            if (path == "/api/schemas") return Ok(new { value = Array.Empty<object>() });
            if (path == "/api/schemas/formats/validate-definition") return Ok(SchemaFormatValidationResult.Valid);
            if (path == "/api/tooldefinitions" && request.Method == HttpMethod.Post)
            {
                if (RejectNextCreate)
                {
                    RejectNextCreate = false;
                    return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { title = "Already exists", detail = "Already exists", status = 409 }) };
                }
                Created = await request.Content!.ReadFromJsonAsync<CreateToolDefinitionRequest>(cancellationToken);
                return Ok(new ToolDefinitionResource { ApiVersion = ResourceApiVersions.CoreV1, Kind = ToolResourceKinds.ToolDefinition, Metadata = new() { Name = Created!.Name, Namespace = ResourceNamespace.Parse(Created.Namespace) }, ScopeRef = Created.ScopeRef ?? OwnerScope, Definition = Created.Properties });
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private static FlowVersionResponse Version(string version) => new("source-flow", version, null, new WorkflowFlowDefinition("input", [], [], []), new Dictionary<string, string>(), DateTimeOffset.UnixEpoch,
            new() { EntryStep = "input", Steps = [new InputFlowStepDefinition { Name = "input", Schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { query = new { type = "string" } } }) }, new OutputFlowStepDefinition { Name = "done", Outcome = FlowOutputOutcome.Success }] });
        private static ToolResource Tool(string version) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.Tool,
            Metadata = new() { Name = $"source.v{version}" },
            ScopeRef = Scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new() { DisplayName = "Source Tool", Version = version, Enabled = true, Discovery = new() { Available = true, FirstSeenAt = DateTimeOffset.UnixEpoch, LastSeenAt = DateTimeOffset.UnixEpoch }, Schema = new() { Input = JsonSerializer.SerializeToElement(new { type = "object", properties = new { collection = new { type = "string" } } }) }, Metadata = new Dictionary<string, JsonElement> { ["agentstration.toolDefinitionUid"] = JsonSerializer.SerializeToElement(DefinitionUid) } }
        };
        private static HttpResponseMessage Ok<T>(T value)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            response.Headers.ETag = new("\"1\"");
            return response;
        }
    }
}
