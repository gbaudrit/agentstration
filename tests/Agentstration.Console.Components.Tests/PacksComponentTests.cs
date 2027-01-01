using System.Globalization;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Models;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Agentstration.Work;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using PacksPage = Agentstration.Web.Components.Pages.Packs;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed class PacksComponentTests
{
    private CultureInfo? originalCulture;
    private CultureInfo? originalUiCulture;

    [TestInitialize]
    public void SetEnglishCulture()
    {
        originalCulture = CultureInfo.CurrentCulture;
        originalUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
    }

    [TestCleanup]
    public void RestoreCulture()
    {
        CultureInfo.CurrentCulture = originalCulture!;
        CultureInfo.CurrentUICulture = originalUiCulture!;
    }

    [TestMethod]
    public async Task PageSummarizesAndInspectsInstalledPacks()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<IPacksClient>(new FakePacksClient());

        var rendered = context.Render<PacksPage>();
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Markup.Contains("Starter Pack", StringComparison.Ordinal)));

        CollectionAssert.AreEqual(new[] { "1", "2", "0", "0" }, rendered.FindAll(".metric-card strong").Select(element => element.TextContent).ToArray());
        await rendered.Find("[data-testid=pack-manage]").ClickAsync(new());
        Assert.IsTrue(rendered.Markup.Contains("Managed resources", StringComparison.Ordinal));
        Assert.IsTrue(rendered.Markup.Contains("reasoning-default", StringComparison.Ordinal));
        Assert.IsTrue(rendered.Markup.Contains("default/openai-production", StringComparison.Ordinal));
        Assert.AreEqual("/namespaces/agentstration.starter/agents/assistant?scopeRef=%2Finstance&context=%2Finstance#definition/configuration", rendered.FindAll("a").Single(link => link.TextContent.Trim() == "Form").GetAttribute("href"));
    }

    [TestMethod]
    public void PageSelectsThePackRequestedByResourceNavigation()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<IPacksClient>(new FakePacksClient());
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("/packs?publisher=agentstration&name=starter");

        var rendered = context.Render<PacksPage>();

        rendered.WaitForAssertion(() =>
        {
            Assert.HasCount(1, rendered.FindAll("tr.selected-pack"));
            Assert.IsTrue(rendered.Markup.Contains("default/openai-production", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public async Task InstallActionOpensSideEffectFreeArchivePreviewStep()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<IPacksClient>(new FakePacksClient());
        var rendered = context.Render<PacksPage>();
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Markup.Contains("Starter Pack", StringComparison.Ordinal)));

        await rendered.FindAll("button").First(button => button.TextContent.Contains("Install local Pack", StringComparison.Ordinal)).ClickAsync(new());

        Assert.IsTrue(rendered.Markup.Contains("The archive is validated and previewed before any resource is created.", StringComparison.Ordinal));
        Assert.AreEqual("dialog", rendered.Find(".pack-dialog").GetAttribute("role"));
    }

    [TestMethod]
    public async Task ArchiveInstallOffersExplicitReplacementForAnInstalledPackIdentity()
    {
        using var context = CreateContext();
        var client = new FakePacksClient
        {
            PreviewResult = new PackInstallationPreview(
                new PackMetadata
                {
                    Publisher = "agentstration",
                    Name = "starter",
                    Version = "1.1.0",
                    DisplayName = "Starter Pack"
                },
                [new("agents/assistant.yaml", AgentResourceKinds.Agent, "assistant", true)],
                true)
        };
        context.Services.AddSingleton<IPacksClient>(client);
        var rendered = context.Render<PacksPage>();
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Markup.Contains("Starter Pack", StringComparison.Ordinal)));

        await rendered.FindAll("button").First(button => button.TextContent.Contains("Install local Pack", StringComparison.Ordinal)).ClickAsync(new());
        rendered.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary([1, 2, 3], "starter-1.1.0.pack.zip", contentType: "application/zip"));

        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Markup.Contains("Replace the installed Pack", StringComparison.Ordinal)));
        var install = rendered.FindAll("button").Single(button => button.TextContent.Contains("Install Pack", StringComparison.Ordinal));
        Assert.IsTrue(install.HasAttribute("disabled"));

        await rendered.Find(".pack-reinstall-option input").ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = true });
        install = rendered.FindAll("button").Single(button => button.TextContent.Contains("Install Pack", StringComparison.Ordinal));
        Assert.IsFalse(install.HasAttribute("disabled"));
        await install.ClickAsync(new());

        Assert.AreEqual(true, client.LastReplaceExisting);
    }

    [TestMethod]
    public async Task PackInstallRejectsAQueuedClickAndRemainsAvailableAfterFailure()
    {
        using var context = CreateContext();
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakePacksClient
        {
            PreviewResult = new(new() { Publisher = "agentstration", Name = "starter", Version = "1.1.0" }, [], true),
            WaitForInstall = () => response.Task
        };
        context.Services.AddSingleton<IPacksClient>(client);
        var page = context.Render<PacksPage>();
        await page.FindAll("button").First(button => button.TextContent.Contains("Install local Pack", StringComparison.Ordinal)).ClickAsync(new());
        page.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary([1, 2, 3], "starter-1.1.0.pack.zip", contentType: "application/zip"));
        await page.WaitForElement(".pack-reinstall-option input").ChangeAsync(new() { Value = true });

        const string submit = ".pack-dialog .dialog-actions .button-primary";
        var install = page.Find(submit);
        Assert.IsFalse(install.HasAttribute("disabled"));
        var firstClick = Task.CompletedTask;
        var queuedClick = Task.CompletedTask;
        await page.InvokeAsync(() =>
        {
            firstClick = install.ClickAsync(new());
            queuedClick = install.ClickAsync(new());
        });
        try
        {
            Assert.AreEqual(1, client.InstallRequests);
            Assert.IsTrue(page.Find(submit).HasAttribute("disabled"));
        }
        finally
        {
            response.SetException(new AgentstrationApiException("The installation could not be completed.", "test-install-failed"));
            await Task.WhenAll(firstClick, queuedClick);
        }

        StringAssert.Contains(page.Find(".pack-dialog [role=alert]").TextContent, "The installation could not be completed.");
        Assert.AreEqual(1, client.InstallRequests);
        Assert.IsFalse(page.Find(submit).HasAttribute("disabled"));
        Assert.IsTrue(page.Find(".pack-reinstall-option input").HasAttribute("checked"));

        client.WaitForInstall = null;
        await page.Find(submit).ClickAsync(new());
        Assert.AreEqual(2, client.InstallRequests);
        Assert.AreEqual(true, client.LastReplaceExisting);
        Assert.IsEmpty(page.FindAll(".pack-dialog"));
    }

    [TestMethod]
    public async Task NewArchiveInstallationRequiresAnExplicitScopedStorage()
    {
        using var context = CreateContext();
        var client = new FakePacksClient
        {
            PreviewResult = new(new() { Publisher = "agentstration", Name = "docs", Version = "1.0.0" }, [], false)
            { Bindings = [PackCatalogHandler.StorageBinding], TargetScope = ResourceScopeKind.Instance }
        };
        context.Services.AddSingleton<IPacksClient>(client);
        var page = context.Render<PacksPage>();
        await page.FindAll("button").First(button => button.TextContent.Contains("Install local Pack", StringComparison.Ordinal)).ClickAsync(new());
        page.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary([1, 2, 3], "docs.pack.zip", contentType: "application/zip"));

        var select = page.WaitForElement(".pack-binding-editor select");
        StringAssert.Contains(select.TextContent, "Shared documentation");
        Assert.IsTrue(page.FindAll("button").Single(button => button.TextContent.Trim() == "Install Pack").HasAttribute("disabled"));
        await select.ChangeAsync(new() { Value = PackCatalogHandler.BackupSelection });
        var descriptionId = select.GetAttribute("aria-describedby");
        Assert.IsFalse(string.IsNullOrWhiteSpace(descriptionId));
        StringAssert.Contains(page.Find($"#{descriptionId}").TextContent, "Shared documentation — /instance · catalog/docs-backup");
        await select.ChangeAsync(new() { Value = string.Empty });
        Assert.IsFalse(page.Find($"#{descriptionId}").TextContent.Contains("Shared documentation", StringComparison.Ordinal));
        Assert.IsTrue(page.FindAll("button").Single(button => button.TextContent.Trim() == "Install Pack").HasAttribute("disabled"));
        await select.ChangeAsync(new() { Value = PackCatalogHandler.Selection });
        StringAssert.Contains(page.Find($"#{descriptionId}").TextContent, "Shared documentation — /instance · catalog/docs");
        Assert.IsFalse(page.Find($"#{descriptionId}").TextContent.Contains("docs-backup", StringComparison.Ordinal));
        await page.FindAll("button").Single(button => button.TextContent.Trim() == "Install Pack").ClickAsync(new());
        Assert.AreEqual(false, client.LastReplaceExisting);
        Assert.AreEqual(new ResourceReference("docs", ResourceScopeRef.Instance, new("catalog")), client.LastBindings.Single().Target);
    }

    [TestMethod]
    public async Task LegacyPackForkPromptsForItsOriginalSourceArchive()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<IPacksClient>(new FakePacksClient());
        var rendered = context.Render<PacksPage>();
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Markup.Contains("Starter Pack", StringComparison.Ordinal)));

        await rendered.Find("[data-testid=pack-manage]").ClickAsync(new());
        await rendered.FindAll("button").Single(button => button.TextContent.Trim().Equals("Fork", StringComparison.Ordinal)).ClickAsync(new());

        Assert.IsTrue(rendered.Markup.Contains("Source archive required", StringComparison.Ordinal));
        Assert.IsTrue(rendered.Markup.Contains("Select original Pack ZIP", StringComparison.Ordinal));
        Assert.IsFalse(rendered.FindAll("button").Any(button => button.TextContent.Contains("Create Pack Project", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ComposerMovesResourcesAndReviewsDependenciesAutomatically()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<IPacksClient>(new FakePacksClient());
        var rendered = context.Render<PackComposer>();
        rendered.WaitForElement("[data-wizard-step=resources]").Click();
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Markup.Contains("Daily Assistant", StringComparison.Ordinal)));

        Assert.IsFalse(rendered.FindAll("button").Any(button => button.TextContent.Contains("Review selection", StringComparison.Ordinal)));
        await rendered.Find(".composer-add").ClickAsync(new());

        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Markup.Contains("Required dependency", StringComparison.Ordinal)));
        Assert.AreEqual("1", rendered.FindAll(".composer-summary strong")[0].TextContent);
        Assert.IsTrue(rendered.FindAll(".composer-selected-resource").Any(resource => resource.TextContent.Contains("Daily Assistant", StringComparison.Ordinal)));
        Assert.IsTrue(rendered.Markup.Contains("model-reasoning", StringComparison.Ordinal));
        Assert.IsTrue(rendered.FindAll("button").Any(button => button.GetAttribute("aria-label") == "Add Reasoning to Pack"));

        await rendered.Find(".composer-remove").ClickAsync(new());
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Markup.Contains("Add resources from the workspace inventory", StringComparison.Ordinal)));
        Assert.IsTrue(rendered.FindAll(".composer-resource").Any(resource => resource.TextContent.Contains("Daily Assistant", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ComposerExplainsWhenRemovingASelectionLeavesARequiredDependency()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<IPacksClient>(new FakePacksClient());
        var rendered = context.Render<PackComposer>();
        rendered.WaitForElement("[data-wizard-step=resources]").Click();
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Markup.Contains("Daily Assistant", StringComparison.Ordinal)));

        await rendered.FindAll("button").Single(button => button.GetAttribute("aria-label") == "Add Concierge to Pack").ClickAsync(new());
        await rendered.FindAll("button").Single(button => button.GetAttribute("aria-label") == "Add Daily Assistant to Pack").ClickAsync(new());

        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Markup.Contains("Required by Entry Daily Assistant → Flow Main", StringComparison.Ordinal)));
        var demote = rendered.FindAll("button").Single(button => button.TextContent.Contains("Leave as dependency", StringComparison.Ordinal));
        await demote.ClickAsync(new());

        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Find(".composer-content-group.automatic").TextContent.Contains("Concierge", StringComparison.Ordinal)));
        Assert.IsFalse(rendered.FindAll(".composer-resource").Any(resource => resource.TextContent.Contains("Concierge", StringComparison.Ordinal)));
        Assert.IsTrue(rendered.FindAll("button").Any(button => button.GetAttribute("aria-label") == "Keep Concierge explicitly in Pack"));

        await rendered.FindAll("button").Single(button => button.GetAttribute("aria-label") == "Keep Concierge explicitly in Pack").ClickAsync(new());
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Find(".composer-content-group:not(.automatic)").TextContent.Contains("Concierge", StringComparison.Ordinal)));
    }

    private static BunitContext CreateContext()
    {
        var context = new BunitContext().WithCollectionPresentation();
        PackCatalogHandler.Register(context);
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/dialog.js").Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetVoidResult();
        context.Services.AddSingleton<IConsoleContextProvider>(new ResourceListContextProvider());
        context.Services.AddSingleton<ConsoleContextState>();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        return context;
    }

    [TestMethod]
    public async Task ClearingRequiredPackClassificationPreservesAnInvalidDraftUntilAChoiceIsMade()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<IPacksClient>(new FakePacksClient());
        var rendered = context.Render<PackComposer>();
        rendered.WaitForElement("[data-wizard-step=resources]").Click();
        rendered.WaitForElement(".composer-add");
        await rendered.Find("[data-testid=pack-project-publisher]").ChangeAsync(new() { Value = "example" });
        await rendered.Find("[data-testid=pack-project-display-name]").InputAsync(new() { Value = "Example pack" });
        await rendered.Find(".composer-add").ClickAsync(new());
        rendered.Find("[data-wizard-step=review]").Click();
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid=pack-project-create]").HasAttribute("disabled")));
        rendered.Find("[data-wizard-step=identity]").Click();
        var audience = rendered.FindComponent<ClearableSelect<PackAudience>>();
        await audience.Find("button").ClickAsync(new());
        Assert.AreEqual(string.Empty, audience.Find("select").GetAttribute("value"));
        rendered.Find("[data-wizard-step=review]").Click();
        Assert.IsTrue(rendered.Find("[data-testid=pack-project-create]").HasAttribute("disabled"));
        Assert.IsTrue(rendered.FindAll(".validation-message").Any(message => !string.IsNullOrWhiteSpace(message.TextContent)));
        await audience.Find("select").ChangeAsync(new() { Value = "Professional" });
        rendered.Find("[data-wizard-step=review]").Click();
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid=pack-project-create]").HasAttribute("disabled")));
    }

    [TestMethod]
    [DataRow("en-US", "Select the required definition main before creating the project.")]
    [DataRow("fr-FR", "Sélectionnez la définition requise main avant de créer le projet.")]
    public async Task PortableComposerShowsRequiredSelectionInTheExistingSteps(string culture, string issue)
    {
        using var locale = new TestCultureScope(culture);
        using var context = CreateContext();
        var client = new FakePacksClient { RequireExplicitFlow = true };
        context.Services.AddSingleton<IPacksClient>(client);
        var page = context.Render<PackComposer>();
        page.WaitForElement("[data-wizard-step=resources]").Click();
        page.WaitForElement(".composer-add").Click();
        page.WaitForAssertion(() => Assert.AreEqual(issue, page.Find(".composer-issues p").TextContent));
        Assert.IsTrue(client.LastCompositionPreview?.PortableProfile == true);
        Assert.IsTrue(page.Find("[data-wizard-step=review]").HasAttribute("disabled")
            || page.FindAll("[data-testid=pack-project-create]").All(button => button.HasAttribute("disabled")));
        Assert.IsTrue(new PackComposerModel().Command([]).PortableProfile);
    }

    private sealed class FakePacksClient : IPacksClient
    {
        public PackInstallationPreview? PreviewResult { get; init; }
        public bool RequireExplicitFlow { get; init; }
        public PreviewPackCompositionCommand? LastCompositionPreview { get; private set; }
        public bool? LastReplaceExisting { get; private set; }
        public IReadOnlyList<PackBindingSelection> LastBindings { get; private set; } = [];
        public Func<Task>? WaitForInstall { get; set; }
        public int InstallRequests { get; private set; }

        private readonly InstalledPackResource pack = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackKinds.InstalledPack,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new ResourceMetadata { Name = "13-agentstration-starter" },
            Definition = new InstalledPackProperties
            {
                Publisher = "agentstration",
                PackName = "starter",
                Version = "1.0.0",
                DisplayName = "Starter Pack",
                Source = "starter.pack.zip",
                InstalledAt = new DateTimeOffset(2026, 8, 13, 8, 0, 0, TimeSpan.Zero),
                State = InstalledPackState.Installed,
                Bindings =
                [
                    new PackBindingResolution("credential", PackBindingTargetKind.Secret, new("openai-production", @namespace: Agentstration.Resources.ResourceNamespace.Default))
                ],
                ManagedResources =
                [
                    new ManagedPackResource { Namespace = new ResourceNamespace("agentstration.starter"), Kind = ModelResourceKinds.ModelProfile, Name = "reasoning-default", Path = "profiles/reasoning.yaml", VersionToken = "v1" },
                    new ManagedPackResource { Namespace = new ResourceNamespace("agentstration.starter"), Kind = AgentResourceKinds.Agent, Name = "assistant", Path = "agents/assistant.yaml", VersionToken = "v1" }
                ]
            }
        };

        public Task<IReadOnlyList<InstalledPackResource>> GetPacksAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<InstalledPackResource>>([pack]);
        public Task<ResourceSnapshot<InstalledPackResource>> GetPackAsync(string publisher, string name, CancellationToken cancellationToken) => Task.FromResult(new ResourceSnapshot<InstalledPackResource>(pack, "\"etag-1\""));
        public Task<ResourceSnapshot<InstalledPackResource>> GetPackAtScopeAsync(ResourceScopeRef owner, string publisher, string name, CancellationToken token) => GetPackAsync(publisher, name, token);
        public Task<PackInstallationPreview> PreviewAsync(byte[] archive, string fileName, CancellationToken cancellationToken) =>
            Task.FromResult(PreviewResult ?? throw new NotSupportedException());
        public async Task<ResourceSnapshot<InstalledPackResource>> InstallAsync(byte[] archive, string fileName, bool replaceExisting, bool removeDashboardReferences, IReadOnlyList<PackBindingSelection> bindings, CancellationToken cancellationToken)
        {
            LastReplaceExisting = replaceExisting;
            LastBindings = bindings;
            InstallRequests++;
            if (WaitForInstall is not null) await WaitForInstall();
            return new ResourceSnapshot<InstalledPackResource>(pack, "\"etag-2\"");
        }
        public Task UninstallAsync(string publisher, string name, string etag, bool removeDashboardReferences, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<InstalledPackResource>> AttachSourceAsync(string publisher, string name, byte[] archive, string fileName, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<PackProjectResource>> ForkAsync(string publisher, string name, ForkPackCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<PackCompositionCatalogItem>> GetCompositionResourcesAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<PackCompositionCatalogItem>>
        ([
            new() { Resource = new(EntryResourceKinds.Entry, "daily-assistant"), DisplayName = "Daily Assistant", Status = "Published" },
            new() { Resource = new(AgentResourceKinds.Agent, "concierge"), DisplayName = "Concierge", Status = "Accepted" },
            new() { Resource = new(ModelResourceKinds.ModelProfile, "reasoning"), DisplayName = "Reasoning" }
        ]);
        public Task<PackCompositionPreview> PreviewCompositionAsync(PreviewPackCompositionCommand command, CancellationToken cancellationToken)
        {
            LastCompositionPreview = command;
            if (RequireExplicitFlow)
                return Task.FromResult(new PackCompositionPreview([], [],
                    [new("pack_portable_dependency_not_selected", "missing flow", PackCompositionIssueSeverity.Error, new(FlowResourceKinds.Flow, "main"))]));
            var entrySelected = command.Resources.Any(resource => resource.Kind == EntryResourceKinds.Entry && resource.Name == "daily-assistant");
            var agentSelected = command.Resources.Any(resource => resource.Kind == AgentResourceKinds.Agent && resource.Name == "concierge");
            var included = new List<PackCompositionPreviewResource>();
            if (entrySelected)
            {
                included.Add(new(
                    new(EntryResourceKinds.Entry, "daily-assistant"),
                    "Daily Assistant",
                    "entries/daily-assistant.json",
                    true,
                    [new() { Target = new(FlowResourceKinds.Flow, "main"), Relationship = "flow" }]));
                included.Add(new(
                    new(FlowResourceKinds.Flow, "main"),
                    "Main",
                    "flows/main.json",
                    false,
                    [new() { Target = new(AgentResourceKinds.Agent, "concierge"), Relationship = "graphAgent" }]));
            }
            if (entrySelected || agentSelected)
            {
                included.Add(new(
                    new(AgentResourceKinds.Agent, "concierge"),
                    "Concierge",
                    "agents/concierge.json",
                    agentSelected,
                    [new()
                    {
                        Target = new(ModelResourceKinds.ModelProfile, "reasoning"),
                        Relationship = "modelProfile",
                        Mode = PackCompositionDependencyMode.Binding,
                        BindingTargetKind = PackBindingTargetKind.ModelProfile
                    }]));
            }
            IReadOnlyList<PackCompositionPreviewBinding> bindings = included.Any(resource => resource.Resource.Kind == AgentResourceKinds.Agent)
                ? [new("model-reasoning", PackBindingTargetKind.ModelProfile, "Reasoning", new(ModelResourceKinds.ModelProfile, "reasoning"), [new(AgentResourceKinds.Agent, "concierge")])]
                : [];
            return Task.FromResult(new PackCompositionPreview(included, bindings, []));
        }
        public Task<ResourceSnapshot<PackProjectResource>> CreateProjectFromWorkspaceAsync(CreatePackProjectFromWorkspaceCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<PackProjectResource>> GetProjectsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<PackProjectResource>>([]);
        public Task<ResourceSnapshot<PackProjectResource>> GetProjectAsync(Guid projectId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<PackProjectResource>> UpdateProjectAsync(Guid projectId, UpdatePackProjectCommand command, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PackProjectBuildResource> BuildAsync(Guid projectId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<PackProjectBuildResource>> GetBuildsAsync(Guid projectId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PackInstallationPreview> PreviewBuildAsync(Guid projectId, Guid buildId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<InstalledPackResource>> InstallBuildAsync(Guid projectId, Guid buildId, bool replaceExisting, IReadOnlyList<PackBindingSelection> bindings, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
