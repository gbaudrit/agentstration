using System.Globalization;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Agentstration.Work;
using Agentstration.Work.Contracts;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed partial class EntryAdministrationComponentTests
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
    public void WorkplaceCatalogAndDashboardUseTheSelectedFrenchCulture()
    {
        using var culture = new CultureScope("fr-FR");
        using var context = CreateContext();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(new FakeEntryAdministrationApiClient());

        var strings = context.Services.GetRequiredService<IStringLocalizer<WorkplaceStrings>>();
        var rendered = context.Render<Workspaces>();

        Assert.AreEqual("Créer une entrée", strings["CreateEntry"].Value);
        Assert.AreEqual("Liaison et cible résolue", strings["BindingAndResolvedTarget"].Value);
        StringAssert.Contains(rendered.Markup, "Composition du tableau de bord");
        StringAssert.Contains(rendered.Markup, "Publier le tableau de bord");
    }

    [TestMethod]
    public void EntriesCatalogPresentsPublishedResourcesAsConfigurableCards()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient
        {
            EntryDrafts = [FakeEntryAdministrationApiClient.EntryDraftResponse("prepare-report")]
        };
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);

        var rendered = context.Render<Entries>();

        Assert.HasCount(1, rendered.FindAll(".entry-card"));
        Assert.AreEqual("1 total", rendered.FindAll(".entry-catalog-summary span")[0].TextContent.Trim());
        Assert.AreEqual("1 published", rendered.FindAll(".entry-catalog-summary span")[1].TextContent.Trim());
        Assert.IsTrue(rendered.Markup.Contains("Prompt Entry", StringComparison.Ordinal));
        Assert.AreEqual("1", rendered.Find(".collection-version code").TextContent);
        Assert.AreEqual("Published", rendered.Find(".status-icon-only button").GetAttribute("aria-label"));
        Assert.AreEqual($"/workspaces/{client.EntryDrafts[0].Value.WorkspaceId.Value:D}", rendered.Find(".resource-owner-icon").GetAttribute("data-scope-ref"));
        Assert.IsFalse(rendered.Markup.Contains("Draft r", StringComparison.Ordinal));
        Assert.IsTrue(rendered.Markup.Contains("Edit definition", StringComparison.Ordinal));
        Assert.AreEqual($"/entries/prepare-report?scopeRef={Uri.EscapeDataString($"/workspaces/{client.EntryDrafts[0].Value.WorkspaceId.Value:D}")}&context={Uri.EscapeDataString($"/workspaces/{client.EntryDrafts[0].Value.WorkspaceId.Value:D}")}#overview", rendered.Find(".entry-card-link").GetAttribute("href"));
    }

    [TestMethod]
    public async Task EntryEditorSwitchesResourceKindEditsFieldsAndPublishesPinnedFlow()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = await RenderEntry(context, _ => { });

        Assert.HasCount(6, rendered.FindAll(".creation-wizard-progress li"));
        Assert.AreEqual("identity", rendered.FindComponent<CreationWizard>().Instance.CurrentStepId);
        rendered.Find("[data-testid=entry-name]").Input("prepare-report");
        rendered.Find("[data-testid=entry-display-name]").Input("Prepare a report");
        await SelectEntry(rendered, "definition/configuration");
        Assert.IsTrue(rendered.Markup.Contains("Direct Agent Flow", StringComparison.Ordinal));
        Assert.IsTrue(rendered.Find("[data-testid='exposure-workplace']").HasAttribute("checked"));
        Assert.IsTrue(rendered.Find("[data-testid='placement-owning-space']").HasAttribute("checked"));
        await rendered.Find("[data-testid='exposure-console']").ChangeAsync(new ChangeEventArgs { Value = true });
        Assert.IsNotNull(rendered.Find("[data-testid='exposure-console-card']").QuerySelector("[data-testid='console-fallback']"));
        await rendered.Find("[data-testid='console-fallback']").ChangeAsync(new ChangeEventArgs { Value = true });
        await rendered.Find("[data-testid='placement-tenant-home']").ChangeAsync(new ChangeEventArgs { Value = true });
        await rendered.Find("[data-testid='icon-picker'] input[type='search']").InputAsync(new ChangeEventArgs { Value = "sparkles" });
        await rendered.Find("[data-testid='icon-picker'] [role='option'][title='sparkles']").ClickAsync(new());
        Assert.IsTrue(rendered.Markup.Contains("keeps handoff participants private", StringComparison.Ordinal));
        Assert.AreEqual(EntryBindingKind.Agent, client.RequestedKinds.Single());
        await rendered.Find("[data-testid='target-kind']").ChangeAsync(new ChangeEventArgs { Value = "Flow" });
        Assert.AreEqual(EntryBindingKind.Flow, client.RequestedKinds.Last());
        await rendered.Find("[data-testid='target-resource']").ChangeAsync(new ChangeEventArgs { Value = FakeEntryAdministrationApiClient.FlowResourceId });
        await rendered.Find("[data-testid='presentation-kind']").ChangeAsync(new ChangeEventArgs { Value = "Form" });
        await rendered.Find("[data-testid='participants-visibility']").ChangeAsync(new ChangeEventArgs { Value = "Visible" });
        await rendered.Find("[data-testid='progress-visibility']").ChangeAsync(new ChangeEventArgs { Value = "Detailed" });
        await rendered.Find("[data-testid='task-display']").ChangeAsync(new ChangeEventArgs { Value = "Visible" });
        await rendered.Find("[data-testid='add-field']").ClickAsync(new());
        var primaryRadios = rendered.FindAll("input[name='primary-input']");
        Assert.IsTrue(rendered.FindAll("input[type='checkbox'], input[type='radio']").All(value => value.ParentElement?.ClassList.Contains("entry-toggle") == true));
        Assert.IsTrue(rendered.FindAll(".entry-row-actions").All(value => !value.ClassList.Contains("form-actions")));
        await primaryRadios[1].ClickAsync(new());
        await rendered.InvokeAsync(() => rendered.FindComponent<CreationWizard>().Instance.GoToStepAsync("review"));
        await rendered.Find("[data-testid=entry-publish]").ClickAsync(new());

        Assert.IsNotNull(client.SavedEntry);
        Assert.AreEqual(EntryBindingKind.Flow, client.SavedEntry.Binding.Kind);
        Assert.AreEqual(FakeEntryAdministrationApiClient.FlowResourceId, client.SavedEntry.Binding.ResourceId);
        Assert.AreEqual(EntryPresentationKind.Form, client.SavedEntry.Presentation.Kind);
        Assert.AreEqual(EntryParticipantVisibility.Visible, client.SavedEntry.Presentation.Participants.Visibility);
        Assert.AreEqual(EntryProgressVisibility.Detailed, client.SavedEntry.Presentation.Progress.Visibility);
        Assert.AreEqual(EntryTaskDisplay.Visible, client.SavedEntry.Presentation.Task.Display);
        CollectionAssert.AreEquivalent(
            new[] { EntryExposureSurface.Workplace, EntryExposureSurface.Console },
            client.SavedEntry.Exposure.Surfaces.ToArray());
        CollectionAssert.AreEquivalent(
            new[] { EntryWorkplacePlacement.OwningSpace, EntryWorkplacePlacement.TenantHome },
            client.SavedEntry.Exposure.WorkplacePlacements.ToArray());
        Assert.AreEqual(EntryConsoleRole.Fallback, client.SavedEntry.Exposure.Console.Role);
        Assert.AreEqual("sparkles", client.SavedEntry.Presentation.Icon);
        Assert.HasCount(2, client.SavedEntry.Presentation.Fields);
        Assert.AreEqual("field2", client.SavedEntry.Presentation.Fields.Single(value => value.Role == EntryFieldRole.PrimaryInput).Name);
        Assert.IsTrue(rendered.Markup.Contains("Published Entry v1 with pinned Flow 1.0.0", StringComparison.Ordinal));
        Assert.IsFalse(rendered.Markup.Contains("Validate and publish", StringComparison.Ordinal));
        rendered.Dispose();
        using var previewContext = CreateContext();
        previewContext.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var preview = await RenderEntry(previewContext, p => p.Add(c => c.Name, "prepare-report"));
        await SelectEntry(preview, "preview");
        Assert.IsTrue(preview.Markup.Contains("Current draft presentation", StringComparison.Ordinal));
        Assert.IsTrue(preview.FindAll(".entry-renderer input").All(value => value.HasAttribute("disabled")));
    }

    [TestMethod]
    public async Task EntryEditorRawYamlUsesTheSameEditableDraftAndSavePath()
    {
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = await RenderEntry(context, parameters => parameters.Add(value => value.Name, "primary"));

        await SelectEntry(rendered, "yaml");

        var editor = rendered.Find("[data-testid='entry-yaml-editor'] textarea");
        Assert.IsTrue(editor.Closest(".resource-yaml-editor") is not null);
        var yaml = editor.GetAttribute("value") ?? editor.TextContent;
        Assert.IsTrue(yaml.Contains("kind: Entry", StringComparison.Ordinal));
        Assert.IsTrue(yaml.Contains("suggestions:", StringComparison.Ordinal));
        Assert.IsTrue(yaml.Contains("fields:", StringComparison.Ordinal));
        Assert.IsTrue(yaml.Contains("exposure:", StringComparison.Ordinal));
        await editor.InputAsync(new ChangeEventArgs { Value = yaml.Replace("displayName: Prepare a report", "displayName: YAML entry", StringComparison.Ordinal) });
        await rendered.FindAll("button").Single(value => value.TextContent.Contains("Save YAML draft", StringComparison.Ordinal)).ClickAsync(new());

        Assert.IsNotNull(client.SavedEntry);
        Assert.AreEqual("YAML entry", client.SavedEntry.DisplayName);
        Assert.HasCount(1, client.SavedEntry.Presentation.Suggestions);
        Assert.HasCount(1, client.SavedEntry.Presentation.Fields);
    }

    [TestMethod]
    public async Task EntryEditorDisplaysSuggestionRemovalAsACompactButton()
    {
        using var context = CreateContext();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(new FakeEntryAdministrationApiClient());
        var rendered = await RenderEntry(context, parameters => parameters.Add(value => value.Name, "primary"));

        await SelectEntry(rendered, "definition/configuration");

        var suggestion = rendered.Find(".entry-suggestion-form");
        Assert.IsTrue(suggestion.ClassList.Contains("form-grid"));
        Assert.HasCount(2, suggestion.QuerySelectorAll("label"));
        Assert.IsNotNull(suggestion.QuerySelector(".entry-suggestion-label input"));
        var value = suggestion.QuerySelector(".entry-suggestion-value textarea")!;
        Assert.AreEqual("3", value.GetAttribute("rows"));
        Assert.IsNotNull(suggestion.QuerySelector(".entry-suggestion-actions"));
        var remove = suggestion.QuerySelector("[data-testid='remove-suggestion']")!;
        Assert.IsTrue(remove.ClassList.Contains("button-danger"));
        Assert.IsFalse(remove.ClassList.Contains("text-button"));
        Assert.IsNotNull(remove.QuerySelector(".ui-icon"));

        await remove.ClickAsync(new());

        Assert.IsEmpty(rendered.FindAll(".entry-suggestion-card"));
        Assert.IsTrue(rendered.Markup.Contains("No prompt starters configured", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ExistingEntryExposesRealOverviewUsageAndPublishedVersionAcrossTabs()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = await RenderEntry(context, parameters => parameters.Add(value => value.Name, "primary"));

        Assert.AreEqual("Published", rendered.Find(".entry-summary-bar .status-badge").TextContent.Trim());
        Assert.IsTrue(rendered.FindComponents<MetricCard>().Any(card => card.Instance.Label == "Published version" && card.Instance.Value == "1"));
        Assert.HasCount(1, rendered.FindAll(".entry-summary-bar .status-badge"));
        var summary = rendered.Find(".entry-summary-bar").TextContent;
        Assert.IsTrue(summary.Contains("Published", StringComparison.Ordinal));
        Assert.IsTrue(summary.Contains("Version 1", StringComparison.Ordinal));
        Assert.IsFalse(summary.Contains("Draft", StringComparison.Ordinal));
        Assert.IsFalse(summary.Contains("Revision", StringComparison.Ordinal));
        Assert.IsTrue(rendered.Markup.Contains("Personal", StringComparison.Ordinal));
        await SelectEntry(rendered, "usage");
        Assert.IsTrue(rendered.Markup.Contains("Depends on", StringComparison.Ordinal));
        Assert.IsTrue(rendered.Markup.Contains("Used by", StringComparison.Ordinal));
        Assert.IsTrue(rendered.Markup.Contains("Primary · position 1", StringComparison.Ordinal));
        Assert.HasCount(2, rendered.FindAll(".entry-usage-grid details"));

        await SelectEntry(rendered, "versions");
        Assert.IsTrue(rendered.Markup.Contains("Version 1", StringComparison.Ordinal));
        Assert.IsFalse(rendered.Markup.Contains("fabricated version history", StringComparison.Ordinal));
        Assert.HasCount(1, rendered.FindAll(".entry-version-card"));
    }

    [TestMethod]
    public async Task NamespacedPackEntryUsesItsNamespaceAndIsReadOnly()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient { EntryManagedByPack = true };
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var @namespace = new Agentstration.Resources.ResourceNamespace("agentstration.daily-life-assistant");
        var rendered = await RenderEntry(context, parameters => parameters
            .Add(value => value.Name, "main")
            .Add(value => value.EntryNamespace, @namespace.Value));

        Assert.AreEqual(@namespace, client.RequestedNamespace);
        Assert.IsEmpty(rendered.FindAll("[role='tab']"));
        Assert.IsTrue(rendered.FindComponent<ResourceNavigation>().Instance.Items.Any(item => item.Path == "definition/identity"));
        Assert.IsTrue(rendered.Markup.Contains("managed by its namespaced Pack source", StringComparison.Ordinal));
        await SelectEntry(rendered, "definition/configuration");
        Assert.IsTrue(rendered.Find("[data-testid='entry-definition-fields']").HasAttribute("disabled"));
        Assert.IsFalse(rendered.FindAll("button").Any(value => value.TextContent.Contains("Save draft", StringComparison.Ordinal)));
        Assert.IsTrue(rendered.Markup.Contains("Prompt starters", StringComparison.Ordinal));
        Assert.IsTrue(rendered.Markup.Contains("Input schema", StringComparison.Ordinal));
        await SelectEntry(rendered, "yaml");
        var yamlEditor = rendered.Find("[data-testid='entry-yaml-editor'] textarea");
        Assert.IsTrue(yamlEditor.HasAttribute("readonly"));
        Assert.IsTrue(yamlEditor.Closest(".resource-yaml-editor") is not null);
        Assert.IsFalse(rendered.FindAll("button").Any(value => value.TextContent.Contains("Save YAML", StringComparison.Ordinal)));
        var workplaceLink = rendered.FindAll("a").Single(value => value.TextContent.Contains("Use in Workplace", StringComparison.Ordinal));
        Assert.AreEqual("workspaces?entry=main&entryNamespace=agentstration.daily-life-assistant", workplaceLink.GetAttribute("href")?.TrimStart('/'));
        await SelectEntry(rendered, "usage");
        Assert.AreEqual(@namespace, client.RequestedDependencyNamespace);
    }

    [TestMethod]
    public async Task NamespacedBootstrapEntryCanEnableConsoleFallback()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = await RenderEntry(context, parameters => parameters
            .Add(value => value.Name, "ask-agentstration")
            .Add(value => value.EntryNamespace, "agentstration.assistant"));
        Assert.Contains("agentstration.assistant/router", rendered.Find(".resource-configuration-summary").TextContent);
        Assert.DoesNotContain("default/router", rendered.Find(".resource-configuration-summary").TextContent);

        await SelectEntry(rendered, "definition/configuration");

        Assert.IsFalse(rendered.Find("[data-testid='entry-definition-fields']").HasAttribute("disabled"));
        Assert.IsTrue(rendered.Markup.Contains("can be edited and published independently", StringComparison.Ordinal));
        Assert.IsFalse(rendered.Markup.Contains("managed by its namespaced Pack source", StringComparison.Ordinal));
        await rendered.Find("[data-testid='exposure-console']").ChangeAsync(new ChangeEventArgs { Value = true });
        await rendered.Find("[data-testid='console-fallback']").ChangeAsync(new ChangeEventArgs { Value = true });
        await rendered.Find("#entry-resource-form").SubmitAsync();

        Assert.IsNotNull(client.SavedEntry);
        Assert.AreEqual(new Agentstration.Resources.ResourceNamespace("agentstration.assistant"), client.SavedNamespace);
        Assert.AreEqual(EntryConsoleRole.Fallback, client.SavedEntry.Exposure.Console.Role);
    }

    [TestMethod]
    public async Task DashboardEditorPublishesRequestedPackEntryWithItsNamespace()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var @namespace = new Agentstration.Resources.ResourceNamespace("agentstration.daily-life-assistant");
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/workspaces?entry=main&entryNamespace=agentstration.daily-life-assistant");
        var rendered = context.Render<Workspaces>();

        await rendered.FindAll("button").Single(value => value.TextContent.Contains("Publish Dashboard", StringComparison.Ordinal)).ClickAsync(new());

        Assert.IsNotNull(client.SavedDashboard);
        Assert.IsTrue(client.SavedDashboard.Entries.Any(value => value.EntryResourceId == new EntryId("main", @namespace)));
    }

    [TestMethod]
    public async Task DashboardEditorKeepsExactlyOnePrimaryEntryWhenPublishing()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = context.Render<Workspaces>();

        var roles = rendered.FindAll("[data-testid='dashboard-entry-role']");
        Assert.HasCount(2, roles);
        await roles[1].ChangeAsync(new ChangeEventArgs { Value = "Primary" });
        await rendered.FindAll("button").Single(value => value.TextContent.Contains("Publish Dashboard", StringComparison.Ordinal)).ClickAsync(new());

        Assert.IsNotNull(client.SavedDashboard);
        Assert.HasCount(1, client.SavedDashboard.Entries.Where(value => value.Role == DashboardItemRole.Primary));
        Assert.AreEqual("secondary", ResourceName(client.SavedDashboard.Entries.Single(value => value.Role == DashboardItemRole.Primary).EntryResourceId.Value));
    }

    [TestMethod]
    public async Task ClearingADashboardRoleRequiresReselectionAndRetainsOtherFields()
    {
        using var context = CreateContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = context.Render<Workspaces>();
        rendered.Find(".workspace-settings textarea").Change("Unrelated draft");
        const string primaryRole = "[data-testid=dashboard-entry-group-primary] [data-testid=dashboard-entry-role]";
        Assert.HasCount(1, rendered.FindAll($"{primaryRole} option[value='']:not([disabled])"));
        rendered.Find(primaryRole).Change(string.Empty);
        Assert.IsTrue(rendered.Find("[data-testid=dashboard-publish]").HasAttribute("disabled"));
        Assert.HasCount(1, rendered.FindAll($"{primaryRole} option[value='']"));
        rendered.Find(primaryRole).Change(nameof(DashboardItemRole.Primary));
        Assert.IsFalse(rendered.Find("[data-testid=dashboard-publish]").HasAttribute("disabled"));
        await rendered.Find(primaryRole).ParentElement!.QuerySelector(".field-clear")!.ClickAsync(new());

        rendered.WaitForAssertion(() =>
        {
            Assert.IsTrue(rendered.Find("[data-testid=dashboard-publish]").HasAttribute("disabled"));
            Assert.AreEqual("true", rendered.Find(primaryRole).GetAttribute("aria-invalid"));
            StringAssert.Contains(rendered.Find(".workspace-entry-config .validation-message").TextContent, "Role");
        });
        rendered.Find(primaryRole).Change(nameof(DashboardItemRole.Featured));
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid=dashboard-publish]").HasAttribute("disabled")));
        await rendered.Find("[data-testid=dashboard-publish]").ClickAsync(new());

        Assert.IsNotNull(client.SavedDashboard);
        Assert.AreEqual("Unrelated draft", client.SavedDashboard.Description);
        Assert.HasCount(1, client.SavedDashboard.Entries.Where(entry => entry.Role == DashboardItemRole.Featured));
    }

    [TestMethod]
    public async Task DashboardEditorUsesSearchableIconPickerWhenPublishing()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = context.Render<Workspaces>();

        var picker = rendered.Find("[data-testid='icon-picker']");
        await picker.QuerySelector("input[type='search']")!.InputAsync(new ChangeEventArgs { Value = "plane" });
        await picker.QuerySelector("button[title='plane']")!.ClickAsync(new());
        await rendered.FindAll("button").Single(value => value.TextContent.Contains("Publish Dashboard", StringComparison.Ordinal)).ClickAsync(new());

        Assert.IsNotNull(client.SavedDashboard);
        Assert.AreEqual("plane", client.SavedDashboard.Icon);
    }

    [TestMethod]
    public async Task DashboardEditorIsolatesPrimaryAndReordersEntriesWithinTheirRole()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = context.Render<Workspaces>();

        var primaryGroup = rendered.Find("[data-testid='dashboard-entry-group-primary']");
        Assert.HasCount(0, primaryGroup.QuerySelectorAll("[data-testid='dashboard-entry-move-up']"));
        Assert.HasCount(0, primaryGroup.QuerySelectorAll(".workspace-entry-group-header > span"));
        Assert.HasCount(0, rendered.FindAll(".workspace-entry-config input[type='number']"));

        await primaryGroup.QuerySelector("[data-testid='dashboard-entry-role']")!.ChangeAsync(new ChangeEventArgs { Value = "Standard" });
        var standardGroup = rendered.Find("[data-testid='dashboard-entry-group-standard']");
        var moveUpButtons = standardGroup.QuerySelectorAll("[data-testid='dashboard-entry-move-up']");
        Assert.HasCount(2, moveUpButtons);
        Assert.IsTrue(moveUpButtons[0].HasAttribute("disabled"));
        await moveUpButtons[1].ClickAsync(new());
        await rendered.FindAll("button").Single(value => value.TextContent.Contains("Publish Dashboard", StringComparison.Ordinal)).ClickAsync(new());

        Assert.IsNotNull(client.SavedDashboard);
        Assert.AreEqual("secondary", ResourceName(client.SavedDashboard.Entries[0].EntryResourceId.Value));
        Assert.AreEqual(0, client.SavedDashboard.Entries[0].Order);
        Assert.AreEqual("primary", ResourceName(client.SavedDashboard.Entries[1].EntryResourceId.Value));
        Assert.AreEqual(10, client.SavedDashboard.Entries[1].Order);
    }

    [TestMethod]
    public async Task DashboardEditorLeavesUnconfiguredEntriesUncheckedUntilSelected()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = context.Render<Workspaces>();

        var excludedCheckbox = rendered.Find("[data-testid='dashboard-entry-group-excluded'] input[type='checkbox']");
        Assert.IsFalse(excludedCheckbox.HasAttribute("checked"));

        await excludedCheckbox.ChangeAsync(new ChangeEventArgs { Value = true });

        Assert.HasCount(0, rendered.FindAll("[data-testid='dashboard-entry-group-excluded']"));
        Assert.HasCount(2, rendered.Find("[data-testid='dashboard-entry-group-standard']").QuerySelectorAll("[data-testid='dashboard-entry-role']"));
    }

    [TestMethod]
    public async Task DashboardEditorKeepsRemainingEntrySelectedWhenTheFirstEntryIsRemoved()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = context.Render<Workspaces>();

        await rendered.Find("[data-testid='dashboard-entry-group-primary'] [data-testid='dashboard-entry-role']").ChangeAsync(new ChangeEventArgs { Value = "Standard" });
        var standardCheckboxes = rendered.FindAll("[data-testid='dashboard-entry-group-standard'] input[type='checkbox']");
        Assert.HasCount(2, standardCheckboxes);

        await standardCheckboxes[0].ChangeAsync(new ChangeEventArgs { Value = false });

        var remainingCheckbox = rendered.Find("[data-testid='dashboard-entry-group-standard'] input[type='checkbox']");
        Assert.IsTrue(remainingCheckbox.HasAttribute("checked"));
        await rendered.FindAll("button").Single(value => value.TextContent.Contains("Publish Dashboard", StringComparison.Ordinal)).ClickAsync(new());
        Assert.AreEqual("secondary", ResourceName(client.SavedDashboard!.Entries.Single().EntryResourceId.Value));
    }

    [TestMethod]
    public void DashboardEditorCreatesAnEmptyDraftWhenWorkspaceHasNoDashboard()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient { HasDashboard = false };
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);

        var rendered = context.Render<Workspaces>();

        Assert.IsTrue(rendered.Markup.Contains("New Dashboard", StringComparison.Ordinal));
        Assert.IsTrue(rendered.Find("input[type='checkbox']").HasAttribute("checked"));
    }

    [TestMethod]
    public async Task DashboardEditorKeepsWorkspaceIdentifierAndApiNameSeparate()
    {
        using var context = CreateContext();
        var teamWorkspaceId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var client = new FakeEntryAdministrationApiClient
        {
            Workspaces =
            [
                new(FakeEntryAdministrationApiClient.WorkspaceResourceId, "personal", "Personal"),
                new(teamWorkspaceId, "team", "Team")
            ]
        };
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = context.Render<Workspaces>();

        var picker = rendered.Find("[data-testid='workspace-picker']");
        await picker.ChangeAsync(new ChangeEventArgs { Value = teamWorkspaceId.ToString("D") });

        Assert.AreEqual(teamWorkspaceId.ToString("D"), picker.GetAttribute("value"));
        Assert.AreEqual("team", client.RequestedDashboardWorkspaceNames.Last());
    }

    [TestMethod]
    public void DashboardEditorDirectsWorkspaceCreationToOrganizationSettings()
    {
        using var context = CreateContext();
        var client = new FakeEntryAdministrationApiClient { HasWorkspace = false };
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var rendered = context.Render<Workspaces>();

        Assert.AreEqual("/settings/organization/structure", rendered.Find("a.button-primary").GetAttribute("href"));
    }

    [TestMethod]
    public async Task ClearingDescriptionKeepsTheSelectedBindingAndDoesNotPublishOrSaveImplicitly()
    {
        using var context = CreateContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var client = new FakeEntryAdministrationApiClient();
        context.Services.AddSingleton<IEntryAdministrationApiClient>(client);
        var editor = await RenderEntry(context, parameters => parameters.Add(value => value.Name, "prepare-report"));
        await SelectEntry(editor, "definition/identity");
        editor.Find("[data-testid='entry-description']").Input("Unsaved description");
        var selected = editor.Find("[data-testid='target-resource']").GetAttribute("value");
        var description = editor.Find("[data-testid='entry-description']");
        var field = description.Closest(".form-field")!;
        Assert.AreEqual(description.Id, field.QuerySelector("label")!.GetAttribute("for"));
        field.QuerySelector(".field-clear")!.Click();

        Assert.AreEqual(string.Empty, editor.Find("[data-testid='entry-description']").GetAttribute("value"));
        Assert.AreEqual(selected, editor.Find("[data-testid='target-resource']").GetAttribute("value"));
        Assert.IsNull(client.SavedEntry);
        await editor.Find("#entry-resource-form").SubmitAsync();
        editor.WaitForAssertion(() => Assert.IsNotNull(client.SavedEntry));
        var saved = client.SavedEntry;
        Assert.IsNotNull(saved);
        Assert.IsNull(saved.Description);
    }

    private static string ResourceName(string resourceId) => resourceId[(resourceId.LastIndexOf('/') + 1)..];

    private static async Task<IRenderedComponent<EntryEditor>> RenderEntry(BunitContext context, Action<ComponentParameterCollectionBuilder<EntryEditor>> parameters)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var navigation = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        navigation.Setup<string>("currentLocation", _ => true).SetResult("http://localhost/#overview");
        foreach (var path in new[] { "overview", "definition/identity", "definition/configuration", "definition/presentation", "definition/fields", "definition/suggestions", "preview", "usage", "versions", "yaml" })
            navigation.Setup<string>("navigate", call => call.Arguments[0] is string target && target.EndsWith("#" + path, StringComparison.Ordinal)).SetResult("http://localhost/#" + path);
        var page = context.Render<EntryEditor>(parameters);
        if (page.Instance.Name != "new")
        {
            foreach (var path in new[] { "definition/identity", "definition/configuration", "definition/presentation", "definition/fields", "definition/suggestions" })
                await SelectEntry(page, path);
            await SelectEntry(page, "overview");
        }
        return page;
    }
    private static Task SelectEntry(IRenderedComponent<EntryEditor> page, string path) => page.Instance.Name == "new"
        ? page.InvokeAsync(() => page.FindComponent<CreationWizard>().Instance.GoToStepAsync(path.Replace("definition/", "", StringComparison.Ordinal)))
        : page.InvokeAsync(() => page.FindComponent<ResourceNavigation>().Instance.NavigateSection(path));

    private static BunitContext CreateContext()
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        return context;
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo originalCulture = CultureInfo.CurrentCulture;
        private readonly CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;
        public CultureScope(string name) { CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name); CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name); }
        public void Dispose() { CultureInfo.CurrentCulture = originalCulture; CultureInfo.CurrentUICulture = originalUiCulture; }
    }

    private sealed class FakeEntryAdministrationApiClient : IEntryAdministrationApiClient
    {
        internal const string AgentResourceId = "deterministic";
        internal const string FlowResourceId = "router";
        internal static readonly Guid WorkspaceResourceId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        private static readonly DateTimeOffset Now = new(2026, 8, 6, 12, 0, 0, TimeSpan.Zero);

        public List<EntryBindingKind> RequestedKinds { get; } = [];
        public Agentstration.Resources.ResourceNamespace RequestedNamespace { get; private set; }
        public Agentstration.Resources.ResourceNamespace RequestedDependencyNamespace { get; private set; }
        public Agentstration.Resources.ResourceNamespace SavedNamespace { get; private set; }
        public EntryDraft? SavedEntry { get; private set; }
        public EntryDraftResponse? EntryOverride { get; set; }
        public Exception? ReadError { get; set; }
        public Exception? SaveError { get; set; }
        public WorkplaceDashboardDraft? SavedDashboard { get; private set; }
        public IReadOnlyList<EntryDraftResponse> EntryDrafts { get; init; } = [];
        public IReadOnlyList<WorkplaceWorkspaceResponse>? Workspaces { get; init; }
        public List<string> RequestedDashboardWorkspaceNames { get; } = [];
        public bool HasDashboard { get; init; } = true;
        public bool HasWorkspace { get; set; } = true;
        public bool EntryManagedByPack { get; init; }

        public int CatalogReads { get; private set; }
        public Task<IReadOnlyList<EntryDraftResponse>> GetEntriesAsync(CancellationToken cancellationToken) { CatalogReads++; return Task.FromResult(EntryDrafts); }
        public Task<EntryDraftResponse> GetEntryAsync(string name, CancellationToken cancellationToken)
            => GetEntryAsync(Agentstration.Resources.ResourceNamespace.Default, name, cancellationToken);
        public Task<EntryDraftResponse> GetEntryAsync(Agentstration.Resources.ResourceNamespace @namespace, string name, CancellationToken cancellationToken)
        {
            RequestedNamespace = @namespace;
            if (ReadError is not null) throw ReadError;
            if (EntryOverride is not null) return Task.FromResult(EntryOverride);
            var published = PublishedEntry(name, @namespace);
            var draft = new EntryDraft
            {
                WorkspaceId = new(WorkspaceResourceId),
                Id = EntryId(name, @namespace),
                Name = name,
                DisplayName = "Prepare a report",
                Description = "Prepare a useful report.",
                Revision = 4,
                UpdatedAt = Now,
                Presentation = published.Presentation with
                {
                    Suggestions = [new EntrySuggestion("Monthly report", "Prepare a monthly report")]
                },
                Binding = new EntryBinding(EntryBindingKind.Flow, FlowResourceId),
                PublishedBinding = new EntryBinding(EntryBindingKind.Flow, FlowResourceId)
            };
            return Task.FromResult(new EntryDraftResponse(draft, published, EntryManagedByPack));
        }
        public Task<EntryDraft> SaveEntryAsync(EntryDraft draft, CancellationToken cancellationToken) { SavedEntry = draft with { Revision = 2, UpdatedAt = Now }; if (SaveError is not null) throw SaveError; return Task.FromResult(SavedEntry); }
        public Task<EntryDraft> SaveEntryAsync(Agentstration.Resources.ResourceNamespace @namespace, EntryDraft draft, CancellationToken cancellationToken) { SavedNamespace = @namespace; return SaveEntryAsync(draft, cancellationToken); }
        public Task<EntryValidationResponse> ValidateEntryAsync(string name, CancellationToken cancellationToken) => Task.FromResult(new EntryValidationResponse(true, []));
        public Task<EntryValidationResponse> ValidateEntryAsync(Agentstration.Resources.ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => ValidateEntryAsync(name, cancellationToken);
        public Task<EntryResource> PublishEntryAsync(string name, CancellationToken cancellationToken) => Task.FromResult(PublishedEntry(name));
        public Task<EntryResource> PublishEntryAsync(Agentstration.Resources.ResourceNamespace @namespace, string name, CancellationToken cancellationToken) => Task.FromResult(PublishedEntry(name, @namespace));
        public Task<IReadOnlyList<EntryDependencyResponse>> GetDependenciesAsync(string name, CancellationToken cancellationToken) =>
            GetDependenciesAsync(Agentstration.Resources.ResourceNamespace.Default, name, cancellationToken);
        public Task<IReadOnlyList<EntryDependencyResponse>> GetDependenciesAsync(Agentstration.Resources.ResourceNamespace @namespace, string name, CancellationToken cancellationToken)
        {
            RequestedDependencyNamespace = @namespace;
            return Task.FromResult<IReadOnlyList<EntryDependencyResponse>>([new(FlowResourceId, "Flow", "ResolvedTarget")]);
        }

        public Task<IReadOnlyList<ResourcePickerItem>> GetResourcesAsync(EntryBindingKind kind, CancellationToken cancellationToken)
        {
            RequestedKinds.Add(kind);
            var item = kind == EntryBindingKind.Agent
                ? new ResourcePickerItem(AgentResourceId, "Deterministic agent", "Local agent", "1", "Succeeded", AgentResourceKinds.Agent, new Dictionary<string, string> { ["modelProfile"] = "deterministic" })
                : new ResourcePickerItem(FlowResourceId, "Router", "Published router", "1.0.0", "Active", FlowResourceKinds.Flow);
            return Task.FromResult<IReadOnlyList<ResourcePickerItem>>([item]);
        }

        public Task<IReadOnlyList<EntryResponse>> GetPublishedEntriesAsync(CancellationToken cancellationToken)
        {
            var packNamespace = new Agentstration.Resources.ResourceNamespace("agentstration.daily-life-assistant");
            return Task.FromResult<IReadOnlyList<EntryResponse>>([ToResponse(PublishedEntry("primary")), ToResponse(PublishedEntry("secondary")), ToResponse(PublishedEntry("main", packNamespace))]);
        }
        public Task<IReadOnlyList<EntryResponse>> GetExposedEntriesAsync(EntryExposureSurface surface, EntryWorkplacePlacement? placement, CancellationToken cancellationToken) =>
            GetPublishedEntriesAsync(cancellationToken);

        public Task<IReadOnlyList<WorkplaceWorkspaceResponse>> GetWorkspacesAsync(CancellationToken cancellationToken)
        {
            if (!HasWorkspace) return Task.FromResult<IReadOnlyList<WorkplaceWorkspaceResponse>>([]);
            return Task.FromResult(Workspaces ?? [new(WorkspaceResourceId, "personal", "Personal")]);
        }
        public Task<IReadOnlyList<WorkplaceDashboardDraftResponse>> GetDashboardsAsync(string workspaceName, CancellationToken cancellationToken)
        {
            RequestedDashboardWorkspaceNames.Add(workspaceName);
            if (!HasDashboard) return Task.FromResult<IReadOnlyList<WorkplaceDashboardDraftResponse>>([]);
            var entries = new DashboardEntryReference[] { new() { EntryResourceId = EntryId("primary"), Role = DashboardItemRole.Primary, Order = 0 }, new() { EntryResourceId = EntryId("secondary"), Role = DashboardItemRole.Standard, Order = 10 } };
            var draft = new WorkplaceDashboardDraft { Id = new("home"), WorkspaceId = new(WorkspaceResourceId), Name = "home", DisplayName = "Personal", Icon = "list-check", IsDefault = true, Entries = entries, UpdatedAt = Now };
            var published = new WorkplaceDashboard { Id = new("home"), WorkspaceId = new(WorkspaceResourceId), Name = "home", DisplayName = "Personal", Icon = "list-check", IsDefault = true, Entries = entries, PublishedAt = Now };
            return Task.FromResult<IReadOnlyList<WorkplaceDashboardDraftResponse>>([new(draft, published)]);
        }
        public async Task<WorkplaceDashboardDraftResponse> GetDashboardAsync(string workspaceName, string dashboardName, CancellationToken cancellationToken) => (await GetDashboardsAsync(workspaceName, cancellationToken)).Single();
        public Task<WorkplaceDashboardDraft> SaveDashboardAsync(WorkplaceDashboardDraft draft, CancellationToken cancellationToken) { SavedDashboard = draft with { Revision = 2, UpdatedAt = Now }; return Task.FromResult(SavedDashboard); }
        public Task<WorkplaceDashboard> PublishDashboardAsync(string workspaceName, string dashboardName, CancellationToken cancellationToken) => Task.FromResult(new WorkplaceDashboard { Id = SavedDashboard!.Id, WorkspaceId = SavedDashboard.WorkspaceId, Name = SavedDashboard.Name, DisplayName = SavedDashboard.DisplayName, Icon = SavedDashboard.Icon, IsDefault = SavedDashboard.IsDefault, Entries = SavedDashboard.Entries, PublishedAt = Now });
        public Task DeleteDashboardAsync(string workspaceName, string dashboardName, CancellationToken cancellationToken) => Task.CompletedTask;

        private static EntryId EntryId(string name, Agentstration.Resources.ResourceNamespace @namespace = default) => new(name, @namespace);
        internal static EntryDraftResponse EntryDraftResponse(string name)
        {
            var published = PublishedEntry(name);
            var draft = new EntryDraft
            {
                WorkspaceId = published.WorkspaceId,
                Id = published.Id,
                Name = name,
                DisplayName = "Prepare a report",
                Description = "Prepare a useful report.",
                Revision = 4,
                UpdatedAt = Now,
                Presentation = published.Presentation,
                Binding = new EntryBinding(EntryBindingKind.Flow, FlowResourceId),
                PublishedBinding = new EntryBinding(EntryBindingKind.Flow, FlowResourceId)
            };
            return new(draft, published);
        }

        private static EntryResource PublishedEntry(string name, Agentstration.Resources.ResourceNamespace @namespace = default) => new()
        {
            WorkspaceId = new(WorkspaceResourceId),
            Id = EntryId(name, @namespace),
            Name = name,
            DisplayName = name,
            PublishedAt = Now,
            Presentation = new EntryPresentation
            {
                Fields = [new EntryFieldDefinition { Name = "request", Label = "Request", Type = EntryFieldType.Prompt, Required = true, Role = EntryFieldRole.PrimaryInput }]
            },
            ResolvedTarget = new EntryResolvedTarget(FlowResourceId, "1.0.0")
        };
        private static EntryResponse ToResponse(EntryResource value) => new(value.WorkspaceId.Value, value.Id.Value, value.Name, value.Type, value.ApiVersion, value.DisplayName, value.Description, value.Presentation, value.Exposure, value.ResolvedTarget, value.Behavior, value.Version, value.PublishedAt) { Namespace = value.Id.Namespace };
    }
}
