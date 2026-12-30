using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.Models;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed partial class KnowledgeSourceEditorTests
{
    [TestMethod]
    public void DependencyRebindingRefreshesReadinessBeforeLaunchingAProjectionWithoutReloadingThePage()
    {
        using var culture = new TestCultureScope("en-US");
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source) { DependenciesStale = true };
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(component => component.Name, source.Name));
        DataSourceScreenTestSupport.Select(rendered, "projections");
        Assert.IsTrue(rendered.Find("[data-testid=knowledge-start-projection]").HasAttribute("disabled"));
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.WaitForElement("[data-testid=knowledge-rebind-dependencies]").Click();
        rendered.FindComponent<EditForm>().Find("form").Submit();
        rendered.WaitForElement("[data-testid=knowledge-rebind-confirmation-confirm]").Click();
        rendered.WaitForAssertion(() => Assert.IsTrue(client.UpdatedRequest?.RebindDependencies));
        rendered.WaitForAssertion(() => Assert.IsTrue(client.ReadinessCalls >= 2));
        DataSourceScreenTestSupport.Select(rendered, "projections");
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid=knowledge-start-projection]").HasAttribute("disabled")));
        rendered.Find("[data-testid=knowledge-start-projection]").Click();
        rendered.WaitForAssertion(() => Assert.IsNotNull(client.StartedProjectionRequest));
    }

    [TestMethod]
    public async Task PrerenderDisablesNativeContentSelectionUntilInteractive()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(new KnowledgeClientStub());
        await using var renderer = new HtmlRenderer(context.Services, context.Services.GetRequiredService<ILoggerFactory>());
        var markup = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<KnowledgeContentAccess>(ParameterView.FromDictionary(new Dictionary<string, object?>
            { [nameof(KnowledgeContentAccess.SourceName)] = "agentstration-documentation" }))).ToHtmlString());
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(markup);
        var fields = document.QuerySelector("[data-testid='knowledge-native-access-fields']")!;
        Assert.IsTrue(fields.HasAttribute("disabled"));
        Assert.AreEqual("false", fields.GetAttribute("data-interactive"));
        Assert.IsTrue(document.QuerySelector("[data-testid='knowledge-retrieval-run']")!.HasAttribute("disabled"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PrerenderDisablesKnowledgeSourceFormsUntilInteractive(bool embedded)
    {
        using var culture = new TestCultureScope("en-US");
        var client = new KnowledgeClientStub(ProjectedSource());
        using var context = CreateContext(client);
        await using var renderer = new HtmlRenderer(context.Services, context.Services.GetRequiredService<ILoggerFactory>());
        var markup = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            { [nameof(KnowledgeSourceEditor.Embedded)] = embedded, [nameof(KnowledgeSourceEditor.Name)] = embedded ? "agentstration-documentation" : null });
            var component = await renderer.RenderComponentAsync<KnowledgeSourceEditor>(parameters);
            return component.ToHtmlString();
        });
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(markup);
        Assert.IsTrue(document.QuerySelector("[data-testid='knowledge-source-definition-fields']")!.HasAttribute("disabled"));
        Assert.AreEqual("true", document.QuerySelector("[data-testid='knowledge-source-definition-fields']")!.HasAttribute("disabled").ToString().ToLowerInvariant());
        if (embedded) Assert.IsTrue(document.QuerySelector("[data-testid='knowledge-source-save']")!.HasAttribute("disabled"));
        else Assert.IsTrue(document.QuerySelector("[data-wizard-step=configuration]")!.HasAttribute("disabled"));
        Assert.IsNull(client.CreatedRequest);
        Assert.IsNull(client.UpdatedRequest);
    }

    [TestMethod]
    [DataRow("en-US", "Acquisition targets could not be loaded")]
    [DataRow("fr-FR", "Impossible de charger les cibles d’acquisition")]
    public void TargetLookupFailureKeepsTheFormInteractiveAndAllowsExplicitRetry(string cultureName, string expected)
    {
        using var culture = new TestCultureScope(cultureName);
        var client = new KnowledgeClientStub();
        var sources = new DataSourcesClientStub { FailTargets = true };
        using var context = CreateContext(client, sources);
        var rendered = context.Render<KnowledgeSourceEditor>();
        rendered.Find("[data-wizard-step=configuration]").Click();
        rendered.WaitForElement("[data-testid='knowledge-source-binding-data-source']")
            .Change($"{DataSourceScope.Value}|default|documentation");
        rendered.WaitForAssertion(() => Assert.Contains(expected, rendered.Find("[role='alert']").TextContent));
        Assert.DoesNotContain("private-response-detail", rendered.Markup);
        Assert.IsTrue(rendered.Find("[data-testid='knowledge-source-save']").HasAttribute("disabled"));
        rendered.Find("[data-testid='knowledge-source-display-name']").Change("After error");
        Assert.AreEqual("after-error", rendered.Find("[data-testid='knowledge-source-name']").GetAttribute("value"));
        rendered.Find("form").Submit();
        Assert.IsNull(client.CreatedRequest);
        sources.FailTargets = false;
        rendered.Find("[data-testid='knowledge-source-binding-data-source']").Change(string.Empty);
        rendered.Find("[data-testid='knowledge-source-binding-data-source']").Change($"{DataSourceScope.Value}|default|documentation");
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid='knowledge-source-save']").HasAttribute("disabled")));
        rendered.Find("form").Submit();
        rendered.WaitForAssertion(() => Assert.IsNotNull(client.CreatedRequest));
    }

    [TestMethod]
    [DataRow("en-US", "requires a compatible output Storage")]
    [DataRow("fr-FR", "nécessite un Storage de sortie compatible")]
    public void UnsupportedNativeProjectionKeepsTheFormInteractiveAndCanBeSavedDisabled(string cultureName, string expected)
    {
        using var culture = new TestCultureScope(cultureName);
        var client = new KnowledgeClientStub { RejectNativeDataset = true };
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceEditor>();
        rendered.Find("[data-wizard-step=configuration]").Click();
        rendered.WaitForElement("[data-testid='knowledge-source-binding-data-source']")
            .Change($"{DataSourceScope.Value}|default|documentation");
        rendered.Find("[data-testid='knowledge-source-display-name']").Change("Dataset Knowledge");
        rendered.Find("[data-testid=knowledge-source-editor-enabled-option] input").Change(true);
        rendered.Find("form").Submit();
        rendered.WaitForAssertion(() => Assert.Contains(expected, rendered.Find("[role='alert']").TextContent));
        Assert.DoesNotContain("private-response-detail", rendered.Markup);
        Assert.IsNull(client.CreatedRequest);
        rendered.Find("[data-testid='knowledge-source-display-name']").Change("Still interactive");
        Assert.AreEqual("still-interactive", rendered.Find("[data-testid='knowledge-source-name']").GetAttribute("value"));
        rendered.Find("[data-testid=knowledge-source-editor-enabled-option] input").Change(false);
        rendered.Find("form").Submit();
        rendered.WaitForAssertion(() => Assert.IsNotNull(client.CreatedRequest));
        Assert.IsFalse(client.CreatedRequest!.Definition.Enabled);
        Assert.AreEqual("Still interactive", client.CreatedRequest.Definition.DisplayName);
        Assert.AreEqual("documentation", client.CreatedRequest.Definition.DataSources.Single().DataSource.Name);
        Assert.IsEmpty(rendered.FindAll("[role=alert]"));
    }

    [TestMethod]
    [DataRow("en-US", "Saved as a disabled draft")]
    [DataRow("fr-FR", "Configuration enregistrée désactivée")]
    public void DisabledDraftShowsLocalizedReadinessAndCannotStartProjection(string cultureName, string expected)
    {
        using var culture = new TestCultureScope(cultureName);
        var source = ProjectedSource();
        var client = new KnowledgeClientStub(source with { Definition = source.Definition with { Enabled = false }, Composition = null });
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(component => component.Name, source.Name));
        rendered.WaitForAssertion(() => Assert.Contains(expected, rendered.Markup));
        Assert.DoesNotContain("Non-executable draft", rendered.Markup);
        Assert.DoesNotContain("ResolvedFlowsHelp", rendered.Markup);
        DataSourceScreenTestSupport.Select(rendered, "projections");
        Assert.IsTrue(rendered.Find("[data-testid=knowledge-start-projection]").HasAttribute("disabled"));
        Assert.IsNull(client.StartedProjectionRequest);
    }

    [TestMethod]
    public void CreationDerivesTechnicalNameUntilTheUserOverridesIt()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(new KnowledgeClientStub());

        var rendered = context.Render<KnowledgeSourceEditor>();
        rendered.Find("[data-wizard-step=configuration]").Click();

        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual("knowledge-source-editor", rendered.FindComponent<EditForm>().Instance.FormName);
            Assert.AreEqual("false", rendered.Find("[data-testid='knowledge-source-definition-fields']").HasAttribute("disabled").ToString().ToLowerInvariant());
            Assert.IsFalse(rendered.Find("[data-testid='knowledge-source-definition-fields']").HasAttribute("disabled"));
            var fields = rendered.FindAll(".form-grid > .form-field");
            Assert.AreEqual("knowledge-source-display-name", fields[0].QuerySelector("input")?.GetAttribute("data-testid"));
            Assert.AreEqual("knowledge-source-name", fields[1].QuerySelector("input")?.GetAttribute("data-testid"));
            Assert.IsTrue(rendered.Find("[data-testid='knowledge-source-display-name']").HasAttribute("autofocus"));
            Assert.IsTrue(rendered.Find("[data-testid='knowledge-source-projection-flow']").HasAttribute("required"));
            Assert.IsFalse(rendered.Find("[data-testid='knowledge-source-retrieval-flow']").HasAttribute("required"));
            Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-source-data-source-bindings']"));
            Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-source-editor-enabled-option'].resource-enabled-toggle"));
            Assert.IsTrue(
                rendered.Markup.IndexOf("knowledge-source-editor-enabled-option", StringComparison.Ordinal)
                < rendered.Markup.IndexOf("knowledge-source-projection-flow", StringComparison.Ordinal));
            Assert.IsFalse(rendered.Markup.Contains("Legacy direct Flow bindings", StringComparison.Ordinal));
        });

        rendered.Find("[data-testid='knowledge-source-display-name']").Change("Documentation Générale !");
        rendered.WaitForAssertion(() =>
            Assert.AreEqual("documentation-generale", rendered.Find("[data-testid='knowledge-source-name']").GetAttribute("value")));

        rendered.Find("[data-testid='knowledge-source-name']").Change("docs-custom");
        rendered.Find("[data-testid='knowledge-source-display-name']").Change("Documentation Interne");
        rendered.WaitForAssertion(() =>
            Assert.AreEqual("docs-custom", rendered.Find("[data-testid='knowledge-source-name']").GetAttribute("value")));
    }

    [TestMethod]
    public void CreationSerializesTheDataSourceBinding()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new KnowledgeClientStub();
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceEditor>();
        rendered.Find("[data-wizard-step=configuration]").Click();

        rendered.WaitForAssertion(() => Assert.HasCount(1,
            rendered.FindAll("[data-testid='knowledge-source-data-source-bindings']")));
        rendered.Find("[data-testid='knowledge-source-display-name']").Change("REST documentation");
        rendered.Find("[data-testid='knowledge-source-data-source-bindings'] select").Change(
            $"{DataSourceScope.Value}|default|documentation");
        rendered.Find("[data-testid='knowledge-source-transformation-configuration'] textarea")
            .Input("{\"format\":\"markdown\"}");
        rendered.Find("[data-testid='knowledge-source-binding-maximum-age']").Change("25:30:45");
        rendered.Find("[data-testid='knowledge-binding-refresh']").Change(true);
        rendered.Find("[data-testid=knowledge-source-save]").Click();

        rendered.WaitForAssertion(() =>
        {
            Assert.IsNotNull(client.CreatedRequest);
            Assert.HasCount(1, client.CreatedRequest.Definition.DataSources);
            Assert.IsTrue(client.CreatedRequest.Definition.DataSources[0].RefreshIfNecessary);
            Assert.AreEqual("documentation", client.CreatedRequest.Definition.DataSources[0].DataSource.Name);
            Assert.AreEqual("markdown", client.CreatedRequest.Definition.DataSources[0].Configuration.GetProperty("format").GetString());
            Assert.AreEqual(TimeSpan.FromHours(25) + TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(45),
                client.CreatedRequest.Definition.DataSources[0].MaximumAge);
        });
    }

    [TestMethod]
    public void CreationSelectsAnAcquisitionTargetForTheBinding()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new KnowledgeClientStub();
        using var context = CreateContext(client, new DataSourcesClientStub(withTarget: true));
        var rendered = context.Render<KnowledgeSourceEditor>();
        rendered.Find("[data-wizard-step=configuration]").Click();

        rendered.WaitForElement("[data-testid='knowledge-source-binding-data-source']")
            .Change($"{DataSourceScope.Value}|default|documentation");
        rendered.WaitForElement("[data-testid='knowledge-source-binding-acquisition-target']")
            .Change("documents");
        rendered.Find("[data-testid='knowledge-source-display-name']").Change("Targeted documentation");
        rendered.Find("[data-testid=knowledge-source-save]").Click();

        rendered.WaitForAssertion(() =>
            Assert.AreEqual("documents", client.CreatedRequest?.Definition.DataSources.Single().AcquisitionTarget?.Name));
    }

    [TestMethod]
    public void CreationRejectsATransformationConfigurationThatIsNotAJsonObject()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new KnowledgeClientStub();
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceEditor>();
        rendered.Find("[data-wizard-step=configuration]").Click();

        rendered.WaitForAssertion(() => Assert.HasCount(1,
            rendered.FindAll("[data-testid='knowledge-source-data-source-bindings']")));
        rendered.Find("[data-testid='knowledge-source-display-name']").Change("Invalid source");
        rendered.Find("[data-testid='knowledge-source-data-source-bindings'] select").Change(
            $"{DataSourceScope.Value}|default|documentation");
        rendered.Find("[data-testid='knowledge-source-transformation-configuration'] textarea").Input("[]");

        rendered.WaitForAssertion(() =>
        {
            Assert.IsNull(client.CreatedRequest);
            Assert.IsTrue(rendered.Find("[data-testid=knowledge-source-save]").HasAttribute("disabled"));
            StringAssert.Contains(rendered.Find("[role='alert']").TextContent, "valid JSON object");
        });
    }

    [TestMethod]
    public void CreationUsesTheSelectedTransformationFlowConfigurationSchema()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new KnowledgeClientStub();
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceEditor>();
        rendered.Find("[data-wizard-step=configuration]").Click();

        rendered.WaitForElement("[data-testid='knowledge-source-data-source-bindings']");
        rendered.Find("[data-testid='knowledge-source-display-name']").Change("Transformed documentation");
        rendered.FindAll("[data-testid='knowledge-source-data-source-bindings'] select")[0]
            .Change($"{DataSourceScope.Value}|default|documentation");
        rendered.FindAll("[data-testid='knowledge-source-data-source-bindings'] select")[1]
            .Change($"{FlowClientStub.WorkspaceScope.Value}|default|artifact-transform-builtin|1.0.0");
        rendered.WaitForElement("[data-schema-path='$.format'] input").Input("markdown");
        rendered.Find("[data-testid=knowledge-source-save]").Click();

        rendered.WaitForAssertion(() => Assert.AreEqual("markdown",
            client.CreatedRequest?.Definition.DataSources[0].Configuration.GetProperty("format").GetString()));
    }

    [TestMethod]
    public void ProjectionSubmitsParametersProducedByTheResolvedFlowSchema()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new KnowledgeClientStub(ProjectedSource());
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters
            .Add(component => component.Name, "agentstration-documentation"));


        DataSourceScreenTestSupport.Select(rendered, "projections");
        Assert.AreEqual("true", rendered.Find("[data-testid='knowledge-projections']").GetAttribute("data-interactive"));
        rendered.WaitForElement("[data-schema-path='$.locale'] input").Input("fr-FR");
        rendered.Find("[data-testid='knowledge-start-projection']").Click();

        rendered.WaitForAssertion(() => Assert.AreEqual("fr-FR",
            client.StartedProjectionRequest?.Parameters.GetProperty("locale").GetString()));
    }

    [TestMethod]
    public void EditionKeepsTechnicalNameVisibleAndImmutable()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(new KnowledgeClientStub(ProjectedSource()));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("/data-projections/agentstration-documentation/edit?namespace=default");

        var rendered = context.Render<KnowledgeSourceEditor>(parameters => parameters
            .Add(component => component.Name, "agentstration-documentation"));
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        DataSourceScreenTestSupport.Select(rendered, "definition/identity");


        rendered.WaitForAssertion(() =>
        {
            var technicalName = rendered.Find("[data-testid='knowledge-source-name']");
            Assert.AreEqual("agentstration-documentation", technicalName.GetAttribute("value"));
            Assert.IsTrue(technicalName.HasAttribute("readonly"));
            Assert.IsTrue(technicalName.HasAttribute("disabled"));
            Assert.IsFalse(rendered.Find("[data-testid='knowledge-source-display-name']").HasAttribute("autofocus"));
        });

        rendered.Find("[data-testid='knowledge-source-display-name']").Change("Updated documentation");
        rendered.WaitForAssertion(() =>
            Assert.AreEqual("agentstration-documentation", rendered.Find("[data-testid='knowledge-source-name']").GetAttribute("value")));
    }

    [TestMethod]
    [DataRow("en-US", "Update dependencies", "Save and update", "Cancel")]
    [DataRow("fr-FR", "Mettre à jour les dépendances", "Enregistrer et mettre à jour", "Annuler")]
    public void EditionPreservesThePersistedSourceConfiguration(string cultureName, string buttonLabel, string confirmLabel, string cancelLabel)
    {
        using var culture = new TestCultureScope(cultureName);
        var existing = ProjectedSource() with
        {
            Definition = ProjectedSource().Definition with
            {
                DataSources = [ProjectedSource().Definition.DataSources[0] with
                { Configuration = JsonSerializer.SerializeToElement(new { format = "markdown" }), MaximumAge = TimeSpan.FromHours(49) + TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(3) }]
            }
        };
        var client = new KnowledgeClientStub(existing);
        using var context = CreateContext(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("/data-projections/agentstration-documentation/edit?namespace=default");
        var rendered = context.Render<KnowledgeSourceEditor>(parameters => parameters
            .Add(component => component.Name, "agentstration-documentation"));
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        DataSourceScreenTestSupport.Select(rendered, "definition/identity");


        rendered.WaitForAssertion(() => Assert.HasCount(1,
            rendered.FindAll("[data-testid='knowledge-source-data-source-bindings']")));
        Assert.AreEqual("49:02:03",
            rendered.Find("[data-testid='knowledge-source-binding-maximum-age']").GetAttribute("value"));
        var rebind = rendered.Find("[data-testid=knowledge-rebind-dependencies]");
        Assert.AreEqual("BUTTON", rebind.TagName);
        Assert.AreEqual(buttonLabel, rebind.TextContent);
        rebind.Click();
        var confirmation = rendered.WaitForElement("[data-testid=knowledge-rebind-confirmation]");
        Assert.IsNull(client.UpdatedRequest);
        Assert.AreEqual(cancelLabel, confirmation.QuerySelector(".button-secondary")!.TextContent);
        rendered.Find("[data-testid=knowledge-rebind-confirmation] .button-secondary").Click();
        Assert.IsEmpty(rendered.FindAll("[data-testid=knowledge-rebind-confirmation]"));
        Assert.IsNull(client.UpdatedRequest);
        rendered.Find("[data-testid=knowledge-source-save]").Click();
        rendered.WaitForAssertion(() => Assert.IsNotNull(client.UpdatedRequest));
        Assert.IsFalse(client.UpdatedRequest!.RebindDependencies);
        var ordinarySave = client.UpdatedRequest;
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/data-projections/agentstration-documentation/edit?namespace=default#definition/configuration");
        rendered.Render(p => p.Add(x => x.Name, "agentstration-documentation"));
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.Find("[data-testid=knowledge-rebind-dependencies]").Click();
        rendered.WaitForElement("[data-testid=knowledge-rebind-confirmation]");
        Assert.AreSame(ordinarySave, client.UpdatedRequest);
        Assert.AreEqual(confirmLabel, rendered.Find("[data-testid=knowledge-rebind-confirmation-confirm]").TextContent);
        rendered.Find("[data-testid=knowledge-rebind-confirmation-confirm]").Click();

        rendered.WaitForAssertion(() => Assert.AreEqual("markdown",
            client.UpdatedRequest?.Properties.DataSources[0].Configuration.GetProperty("format").GetString()));
        Assert.IsTrue(client.UpdatedRequest!.RebindDependencies);
        Assert.AreEqual(TimeSpan.FromHours(49) + TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(3),
            client.UpdatedRequest?.Properties.DataSources[0].MaximumAge);
    }

    [TestMethod]
    public void DetailsOrganizesTheLifecycleIntoAccessibleTabs()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(new KnowledgeClientStub(ProjectedSource(), exposure: ExistingExposure()));

        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters
            .Add(component => component.Name, "agentstration-documentation"));


        rendered.WaitForAssertion(() =>
        {
            var tabs = rendered.FindAll(".resource-navigation-rail [data-resource-section]");
            Assert.HasCount(11, tabs);
            CollectionAssert.AreEqual(
                new[] { "Overview", "Identity", "Configuration", "Storage", "Freshness and history", "Projections", "Snapshots", "Retrieval", "Tools", "Access", "YAML" },
                tabs.Select(tab => tab.TextContent).ToArray());
            Assert.AreEqual("page", rendered.Find(".resource-navigation-rail [data-resource-section='overview']").GetAttribute("aria-current"));
            Assert.HasCount(4, rendered.FindAll(".resource-overview-metrics .metric-card"));
            Assert.IsEmpty(rendered.FindAll("[data-testid='knowledge-acquisitions']"));
            Assert.AreEqual("/flows/knowledge-projection-builtin?namespace=default", rendered.Find("[data-testid='knowledge-projection-flow-link']").GetAttribute("href"));
            Assert.AreEqual("/flows/knowledge-retrieval-builtin?namespace=default", rendered.Find("[data-testid='knowledge-retrieval-flow-link']").GetAttribute("href"));
            var panels = rendered.FindAll(".resource-overview [data-testid]").Select(element => element.GetAttribute("data-testid")).ToList();
            Assert.IsTrue(panels.IndexOf("knowledge-composition") < panels.IndexOf("knowledge-source-identity-summary"));
            Assert.IsTrue(panels.IndexOf("knowledge-source-identity-summary") < panels.IndexOf("knowledge-source-configuration-summary"));
            Assert.IsEmpty(rendered.FindAll("[data-testid='knowledge-source-profile-link']"));
            Assert.AreEqual("Delete", rendered.Find("[data-testid='knowledge-source-delete']").TextContent);
            Assert.IsEmpty(rendered.FindAll("a[href$='/edit']"));
        });

        DataSourceScreenTestSupport.Select(rendered, "definition/storage");
        rendered.WaitForElement(".resource-details-section:not([hidden]) [data-testid=knowledge-output-mode]");
        Assert.AreEqual("page", rendered.Find("[data-resource-section='definition/storage']").GetAttribute("aria-current"));

        rendered.Find("[data-testid='knowledge-source-delete']").Click();
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-source-delete-dialog']")));
        rendered.Find("[data-testid='knowledge-source-delete-dialog'] .button-secondary").Click();
        rendered.WaitForAssertion(() => Assert.IsEmpty(rendered.FindAll("[data-testid='knowledge-source-delete-dialog']")));

        DataSourceScreenTestSupport.Select(rendered, "projections");
        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual("page", rendered.Find(".resource-navigation-rail [data-resource-section='projections']").GetAttribute("aria-current"));
            Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-projections']"));
            Assert.IsTrue(rendered.Find(".resource-overview").HasAttribute("hidden"));
            Assert.AreEqual("Projections", rendered.Find(".resource-details-content").GetAttribute("aria-label"));
        });

        rendered.Find("[data-testid='knowledge-start-projection']").Click();
        rendered.WaitForAssertion(() =>
        {
            Assert.IsEmpty(rendered.FindAll(".form-alert-danger"));
            Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-projection-row']"));
        });

        DataSourceScreenTestSupport.Select(rendered, "snapshots");
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-snapshots']")));

        DataSourceScreenTestSupport.Select(rendered, "retrieval");
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-retrieval-verification']")));

        DataSourceScreenTestSupport.Select(rendered, "tools");
        rendered.WaitForElement("[data-testid='knowledge-tools-published-tab']").Click();
        rendered.WaitForAssertion(() =>
        {
            Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-source-tool-exposure']"));
            var toolLink = rendered.Find("[data-testid='knowledge-tool-link']");
            Assert.AreEqual("/tools/agentstration.agentstration-documentation.search?namespace=default", toolLink.GetAttribute("href"));
            Assert.IsTrue(toolLink.ClassList.Contains("resource-name-link"));
        });
    }

    [TestMethod]
    [DataRow("/instance", "en-US", "Flow not started")]
    [DataRow("/tenants/bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", "fr-FR", "Flow non démarré")]
    public async Task KnowledgeHistoryLinksKeepTheExecutionWorkspaceAndDoNotInventAnUnstartedRun(
        string logicalScope, string cultureName, string notStarted)
    {
        using var culture = new TestCultureScope(cultureName);
        var source = ProjectedSource() with { ScopeRef = ResourceScopeRef.Parse(logicalScope) };
        var client = new KnowledgeClientStub(source);
        var completed = (await client.StartProjectionAsync(source.Namespace, source.Name, new())).Value with
        {
            ScopeRef = DataSourceScope,
            WorkspaceId = DataSourceScope.TargetId!.Value,
            LogicalScopeRef = source.ScopeRef
        };
        client.Projections.Clear();
        client.Projections.Add(completed);
        client.Projections.Add(completed with
        {
            Metadata = completed.Metadata with { Name = "projection-unstarted" },
            State = KnowledgeProjectionState.Failed,
            ProjectionFlowRunId = "flowrun-never-created",
            ErrorCode = "data_source_content_version_unavailable"
        });
        var snapshot = ExistingSnapshot() with { Snapshot = ExistingSnapshot().Snapshot with { ScopeRef = DataSourceScope } };
        client.Snapshots = [snapshot];
        using var context = CreateContext(client);
        context.Services.AddSingleton<IConsoleNavigationContext>(new KnowledgeNavigationContext(logicalScope));
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters.Add(component => component.Name, source.Name));
        DataSourceScreenTestSupport.Select(rendered, "projections");
        var expectedQuery = "?scopeRef=" + Uri.EscapeDataString(DataSourceScope.Value) + "&context=" + Uri.EscapeDataString(logicalScope);
        rendered.WaitForAssertion(() =>
        {
            var rows = rendered.FindAll("[data-testid=knowledge-projection-row]");
            Assert.HasCount(2, rows);
            Assert.AreEqual("/flow-runs/" + completed.ProjectionFlowRunId + expectedQuery, rows[0].QuerySelector("a")?.GetAttribute("href"));
            Assert.IsNull(rows[1].QuerySelector("a"));
            Assert.Contains(notStarted, rows[1].TextContent);
        });
        DataSourceScreenTestSupport.Select(rendered, "snapshots");
        rendered.Find(".knowledge-snapshot-link").Click();
        rendered.WaitForAssertion(() =>
        {
            var links = rendered.FindAll("[data-testid=knowledge-snapshot-details] a[href^='/flow-runs/']");
            Assert.IsNotEmpty(links);
            foreach (var link in links) Assert.EndsWith(expectedQuery, link.GetAttribute("href")!);
        });
    }

    private sealed class KnowledgeNavigationContext(string scopeRef) : IConsoleNavigationContext
    {
        public string? ScopeRef => scopeRef;
        public string AddToUri(string uri) => uri;
    }

    [TestMethod]
    [DataRow("en-US", "Active in previous destination")]
    [DataRow("fr-FR", "Actif dans la destination précédente")]
    public void DetailsDistinguishesActiveSnapshotsInAPreviousDestination(string cultureName, string label)
    {
        using var culture = new TestCultureScope(cultureName);
        var snapshot = ExistingSnapshot() with
        {
            LifecycleState = KnowledgeSnapshotLifecycleState.Active,
            IsCurrentDestination = false
        };
        using var context = CreateContext(new KnowledgeClientStub(ProjectedSource(), snapshots: [snapshot]));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("/data-projections/agentstration-documentation#snapshots");
        var page = context.Render<KnowledgeSourceDetails>(parameters => parameters
            .Add(component => component.Name, "agentstration-documentation"));

        page.WaitForAssertion(() =>
            Assert.Contains(label, page.Find("[data-testid='knowledge-snapshot-row']").TextContent));
    }

    [TestMethod]
    [DataRow("en-US", "Not checked")]
    [DataRow("fr-FR", "Non vérifiée")]
    public void DetailsExposesSnapshotArtifactsForConsultation(string cultureName, string availability)
    {
        using var culture = new TestCultureScope(cultureName);
        var snapshot = ExistingSnapshot();
        using var context = CreateContext(new KnowledgeClientStub(ProjectedSource(), snapshots: [snapshot]));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("/data-projections/agentstration-documentation#snapshots");

        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters
            .Add(component => component.Name, "agentstration-documentation"));


        rendered.WaitForAssertion(() =>
        {
            Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-snapshot-row']"));
            Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-snapshot-details']"));
            Assert.AreEqual(availability, rendered.Find("[data-testid='knowledge-content-availability']").TextContent);
            var artifactLink = rendered.Find("[data-testid='knowledge-snapshot-artifact-row'] td a");
            Assert.AreEqual("/artifacts/durable/artifact-0123456789abcdef", artifactLink.GetAttribute("href"));
            Assert.AreEqual("artifact-0123456789abcdef", artifactLink.GetAttribute("title"));
            Assert.AreEqual("artifact-0123456789abcdef", artifactLink.TextContent);
            StringAssert.Contains(rendered.Find("[data-testid='knowledge-snapshot-details']").TextContent,
                "application/json");
        });

        DataSourceScreenTestSupport.Select(rendered, "retrieval");
        rendered.Find("[data-testid='knowledge-retrieval-operation']").Change("read");
        rendered.WaitForAssertion(() =>
            Assert.IsFalse(rendered.Find("[data-testid='knowledge-retrieval-run']").HasAttribute("disabled")));

    }

    [TestMethod]
    public void FrenchRetrievalUsesLocalizedCardsAndGovernedLinks()
    {
        using var culture = new TestCultureScope("fr-FR");
        var snapshot = ExistingSnapshot();
        var client = new KnowledgeClientStub(ProjectedSource(), snapshots: [snapshot],
            retrievalResult: ExistingRetrievalResult(snapshot));
        using var context = CreateContext(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("/data-projections/agentstration-documentation#retrieval");

        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters
            .Add(component => component.Name, "agentstration-documentation"));


        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual("Consultation",
                rendered.Find("[data-resource-section='retrieval']").TextContent);
            Assert.AreEqual("Recherche regex",
                rendered.Find("[data-testid='knowledge-retrieval-operation'] option[value='search_regex']").TextContent);
        });
        rendered.Find("[data-testid='knowledge-retrieval-operation']").Change("search_regex");
        rendered.Find("[data-testid='knowledge-retrieval-text']").Input("documentation");
        rendered.Find("[data-testid='knowledge-retrieval-run']").Click();

        rendered.WaitForAssertion(() =>
        {
            var result = rendered.Find("[data-testid='knowledge-retrieval-result']");
            Assert.AreEqual("agentstration-documentation", client.NativeSourceName);
            StringAssert.Contains(result.TextContent, "Contenu prêt");
            StringAssert.Contains(result.TextContent, "artifact-0123456789abcdef");
            Assert.HasCount(1, result.QuerySelectorAll("pre"));
            Assert.HasCount(1, result.QuerySelectorAll("[data-testid='knowledge-read-match']"));
        });
    }

    [TestMethod]
    public void ProjectedDetailsEmbedTheDefinitionFormAndExposeFullWidthParameters()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new KnowledgeClientStub(ProjectedSource());
        using var context = CreateContext(client);
        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters
            .Add(component => component.Name, "agentstration-documentation"));


        DataSourceScreenTestSupport.Select(rendered, "definition/identity");
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.WaitForAssertion(() =>
        {
            Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-source-data-source-bindings']"));
            Assert.AreEqual("agentstration-documentation",
                rendered.Find("[data-testid='knowledge-source-name']").GetAttribute("value"));
            Assert.IsEmpty(rendered.FindAll(".knowledge-edit-action"));
        });
        rendered.Find("[data-testid=knowledge-source-save]").Click();
        rendered.WaitForAssertion(() => Assert.IsNotNull(client.UpdatedRequest));

        DataSourceScreenTestSupport.Select(rendered, "projections");
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered
            .Find("[data-testid='knowledge-projection-parameters']")
            .ParentElement!.ClassList.Contains("knowledge-projection-parameters")));
    }

    [TestMethod]
    public void DetailsEditsTheDefinitionAndShowsTheSavedYaml()
    {
        using var culture = new TestCultureScope("en-US");
        var client = new KnowledgeClientStub(ProjectedSource());
        using var context = CreateContext(client);

        var rendered = context.Render<KnowledgeSourceDetails>(parameters => parameters
            .Add(component => component.Name, "agentstration-documentation"));


        rendered.WaitForAssertion(() => Assert.HasCount(11, rendered.FindAll(".resource-navigation-rail [data-resource-section]")));
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        DataSourceScreenTestSupport.Select(rendered, "definition/identity");
        rendered.WaitForAssertion(() =>
        {
            var technicalName = rendered.Find("[data-testid='knowledge-source-name']");
            Assert.AreEqual("agentstration-documentation", technicalName.GetAttribute("value"));
            Assert.IsTrue(technicalName.HasAttribute("readonly"));
            Assert.IsTrue(technicalName.HasAttribute("disabled"));
            Assert.HasCount(1, rendered.FindAll("[data-testid='knowledge-source-data-source-bindings']"));
            Assert.HasCount(1, rendered.FindAll("[data-testid=knowledge-source-enabled][role=switch]"));
        });

        rendered.Find("[data-testid='knowledge-source-display-name']").Change("Updated documentation");
        rendered.Find("[data-testid=knowledge-source-save]").Click();
        rendered.WaitForAssertion(() =>
        {
            Assert.IsNotNull(client.UpdatedRequest);
            Assert.AreEqual("Updated documentation", client.UpdatedRequest.Properties.DisplayName);
            Assert.HasCount(1, client.UpdatedRequest.Properties.DataSources);
            Assert.AreEqual("knowledge-projection-builtin", client.UpdatedRequest.Properties.ProjectionFlow?.Name);
            Assert.AreEqual("knowledge-retrieval-builtin", client.UpdatedRequest.Properties.RetrievalFlow?.Name);
            StringAssert.Contains(rendered.Markup, "The Data Projection definition was saved.");
        });

        DataSourceScreenTestSupport.Select(rendered, "tools");
        rendered.WaitForElement("[data-testid='knowledge-publish-tools']").Click();
        rendered.WaitForAssertion(() =>
        {
            var approval = rendered.Find("[data-testid='knowledge-source-approval-option']");
            Assert.AreEqual("checkbox", approval.QuerySelector("input")?.GetAttribute("type"));
            StringAssert.Contains(approval.TextContent, "Require approval for every generated Tool");
        });
        rendered.Find("[data-testid='knowledge-tool-publication-dialog'] .button-secondary").Click();

        DataSourceScreenTestSupport.Select(rendered, "yaml");
        rendered.WaitForAssertion(() =>
        {
            var yaml = rendered.Find("[data-testid='knowledge-source-yaml-source']");
            Assert.IsFalse(yaml.HasAttribute("readonly"));
            var value = yaml.GetAttribute("value") ?? yaml.TextContent;
            StringAssert.Contains(value, "kind: Projection");
            StringAssert.Contains(value, "displayName: Updated documentation");
        });

        var yamlEditor = rendered.Find("[data-testid='knowledge-source-yaml-source']");
        var yamlValue = yamlEditor.GetAttribute("value") ?? yamlEditor.TextContent;
        yamlEditor.Input(yamlValue.Replace("Updated documentation", "Updated from YAML", StringComparison.Ordinal));
        rendered.Find("[data-testid='knowledge-source-yaml-save']").Click();
        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual("Updated from YAML", client.UpdatedRequest?.Properties.DisplayName);
            var savedYaml = rendered.Find("[data-testid='knowledge-source-yaml-source']");
            StringAssert.Contains(savedYaml.GetAttribute("value") ?? savedYaml.TextContent, "displayName: Updated from YAML");
        });
    }

    [TestMethod]
    public void ListMakesTheKnowledgeSourceNameClickable()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(new KnowledgeClientStub(ProjectedSource())).WithResourceListContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        var rendered = context.Render<KnowledgeSources>();

        rendered.WaitForAssertion(() =>
        {
            var link = rendered.Find("[data-testid='knowledge-source-name-link']");
            Assert.AreEqual("Agentstration documentation", link.TextContent);
            Assert.AreEqual($"/data-projections/agentstration-documentation?namespace=default&scopeRef={Uri.EscapeDataString(DataSourceScope.Value)}&context={Uri.EscapeDataString(DataSourceScope.Value)}#overview", link.GetAttribute("href"));
            var headers = rendered.FindAll("th").Select(value => value.TextContent).ToArray();
            CollectionAssert.Contains(headers, "Data Sources");
            CollectionAssert.Contains(headers, "Projection Flow");
            CollectionAssert.DoesNotContain(headers, "Profile");
            CollectionAssert.DoesNotContain(headers, "Ingestion Flow");
            var dataSource = rendered.Find("[data-testid='knowledge-source-data-source-link']");
            Assert.AreEqual("documentation", dataSource.TextContent);
            StringAssert.StartsWith(dataSource.GetAttribute("href"), "/data-sources/documentation?");
            var projection = rendered.Find("[data-testid='knowledge-source-projection-flow-link']");
            Assert.AreEqual("default/knowledge-projection-builtin:1.0.0", projection.TextContent);
            StringAssert.StartsWith(projection.GetAttribute("href"), "/flows/knowledge-projection-builtin?scopeRef=" + Uri.EscapeDataString(DataSourceScope.Value));
        });
    }

    [TestMethod]
    public void ClearingDataSourceSelectionAlsoClearsItsDependentAcquisitionTarget()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = CreateContext(new KnowledgeClientStub(), new DataSourcesClientStub(withTarget: true));
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var editor = context.Render<KnowledgeSourceEditor>();
        editor.WaitForElement("[data-testid='knowledge-source-binding-data-source']")
            .Change($"{DataSourceScope.Value}|default|documentation");
        var target = editor.WaitForElement("[data-testid='knowledge-source-binding-acquisition-target']");
        var option = target.QuerySelectorAll("option").First(value => !string.IsNullOrEmpty(value.GetAttribute("value")));
        target.Change(option.GetAttribute("value"));
        var source = editor.Find("[data-testid='knowledge-source-binding-data-source']");
        Assert.AreEqual(source.Id, source.Closest(".form-field")!.QuerySelector("label")!.GetAttribute("for"));
        source.Closest(".form-field")!.QuerySelector(".field-clear")!.Click();

        Assert.AreEqual(string.Empty, editor.Find("[data-testid='knowledge-source-binding-data-source']").GetAttribute("value"));
        Assert.IsEmpty(editor.FindAll("[data-testid='knowledge-source-binding-acquisition-target']"));
        editor.Find("[data-testid='knowledge-source-binding-data-source']")
            .Change($"{DataSourceScope.Value}|default|documentation");
        Assert.AreEqual(string.Empty, editor.WaitForElement("[data-testid='knowledge-source-binding-acquisition-target']").GetAttribute("value"));
    }

    [TestMethod]
    [DataRow("en-US", false)]
    [DataRow("fr-FR", false)]
    [DataRow("en-US", true)]
    [DataRow("fr-FR", true)]
    public async Task KnowledgeStorageOnlyOffersContentDestinations(string cultureName, bool hasCollection)
    {
        using var culture = new TestCultureScope(cultureName);
        using var documents = new StructuredStorageUiFixture(hasCollection);
        using var http = new HttpClient(documents) { BaseAddress = new("https://agentstration.test/") };
        var client = new KnowledgeClientStub();
        using var context = CreateContext(client);
        context.Services.AddSingleton<IConsoleNavigationContext>(documents);
        context.Services.AddSingleton<IStoragesClient>(new StoragesApiClient(http));
        context.Services.AddSingleton<IStoresClient>(new StoresApiClient(http));
        var page = context.Render<KnowledgeSourceEditor>();
        page.Find("[data-wizard-step=configuration]").Click();
        page.WaitForElement("[data-testid=knowledge-output-mode]");
        await page.Find("[data-testid=knowledge-source-display-name]").ChangeAsync("Alerts");
        await page.Find("[data-testid=knowledge-source-data-source-bindings] select").ChangeAsync($"{DataSourceScope.Value}|default|documentation");
        await page.Find("[data-testid=knowledge-output-mode]").ChangeAsync("content");
        Assert.HasCount(1, page.FindAll("[data-testid=knowledge-output-storage] option"));
        Assert.IsTrue(page.Find("[data-testid=knowledge-source-save]").HasAttribute("disabled"));
        await page.Find("[data-testid=knowledge-output-mode]").ChangeAsync("retain");
        Assert.IsEmpty(page.FindAll("[data-testid=knowledge-output-collection]"));
        Assert.IsFalse(page.Find("[data-testid=knowledge-source-save]").HasAttribute("disabled"));
        await page.Find("form").SubmitAsync();
        page.WaitForAssertion(() =>
        {
            Assert.IsNotNull(client.CreatedRequest);
            Assert.IsNull(client.CreatedRequest.Definition.Output);
        });
    }

    private static BunitContext CreateContext(IKnowledgeSourcesClient knowledge, IDataSourcesClient? dataSourcesClient = null, IFlowApiClient? flows = null)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var resourceNavigation = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        resourceNavigation.Setup<string>("navigate", _ => true).SetResult("http://localhost/#overview");
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/dialog.js").Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton(knowledge);
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton(dataSourcesClient ?? new DataSourcesClientStub());
        context.Services.AddSingleton<IFlowApiClient>(flows ?? new FlowClientStub());
        return context;
    }

    private static readonly ResourceScopeRef DataSourceScope = ResourceScopeRef.Workspace(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
    private static JsonElement ProjectionInputSchema => JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            parameters = new
            {
                type = "object",
                properties = new { locale = new { type = "string", title = "Locale" } },
                additionalProperties = false
            }
        }
    });
    private static JsonElement TransformationInputSchema => JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            configuration = new
            {
                type = "object",
                properties = new { format = new { type = "string", title = "Format" } },
                additionalProperties = false
            }
        }
    });
    private static ProjectionResource ProjectedSource() => new()
    {
        Uid = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = KnowledgeResourceKinds.Projection,
        Metadata = new() { Name = "agentstration-documentation" },
        ScopeRef = DataSourceScope,
        Definition = new()
        {
            DisplayName = "Agentstration documentation",
            ProjectionFlow = new() { Name = "knowledge-projection-builtin", Version = "1.0.0", UseActiveVersion = false },
            RetrievalFlow = new() { Name = "knowledge-retrieval-builtin", Version = "1.0.0", UseActiveVersion = false },
            DataSources = [new() { Name = "documentation", DataSource = new("documentation", DataSourceScope) }]
        }
    };

    private static KnowledgeSourceToolExposureResource ExistingExposure() => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = KnowledgeResourceKinds.KnowledgeSourceToolExposure,
        Metadata = new() { Name = "agentstration-documentation" },
        KnowledgeSourceUid = Guid.NewGuid(),
        KnowledgeSourceName = "agentstration-documentation",
        KnowledgeSourceGeneration = 1,
        RetrievalFlow = new ResolvedKnowledgeFlowBinding("knowledge-retrieval-builtin", ResourceNamespace.Default, "1.0.0", true, null, null, KnowledgeFlowContracts.Retrieval),
        ToolSet = new ResourceReference("agentstration-documentation", @namespace: ResourceNamespace.Default),
        ToolSetVersion = "1.0.0",
        Operations =
        [
            new KnowledgeSourceToolOperationExposure
            {
                Operation = KnowledgeSourceOperation.Search,
                Tool = new ResourceReference("agentstration.agentstration-documentation.search", @namespace: ResourceNamespace.Default),
                Capability = KnowledgeFlowContracts.Search,
                Route = "search"
            }
        ]
    };

    private static KnowledgeSnapshotView ExistingSnapshot() => new(new KnowledgeSnapshotResource
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = KnowledgeResourceKinds.KnowledgeSnapshot,
        Metadata = new() { Name = "snapshot-0123456789abcdef" },
        ScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()),
        KnowledgeSourceUid = Guid.NewGuid(),
        KnowledgeSourceName = "agentstration-documentation",
        KnowledgeSourceNamespace = ResourceNamespace.Default,
        KnowledgeSourceGeneration = 1,
        ProjectionId = "projection-0123456789abcdef",
        ProjectionUid = Guid.NewGuid(),
        ProjectionFlow = new ResolvedKnowledgeFlowBinding("knowledge-projection-builtin", ResourceNamespace.Default,
            "1.0.0", true, null, null, KnowledgeFlowContracts.Projection),
        ProjectionFlowRunId = "flowrun-projection-0123456789abcdef",
        RetrievalFlow = new ResolvedKnowledgeFlowBinding("knowledge-retrieval-builtin", ResourceNamespace.Default,
            "1.0.0", true, null, null, KnowledgeFlowContracts.Retrieval),
        RequestHash = "request-hash",
        PublishedAt = DateTimeOffset.UtcNow,
        PublishedBy = Guid.NewGuid(),
        Artifacts =
        [
            new KnowledgeSnapshotArtifact
            {
                ArtifactId = "artifact-0123456789abcdef",
                ProducerFlowRunId = "flowrun-producer-0123456789abcdef",
                ProducerFlowStepId = "fetch",
                StorageFlowRunId = "flowrun-storage-0123456789abcdef",
                MediaType = "application/json",
                Length = 1536,
                Sha256 = new string('a', 64)
            }
        ]
    }, KnowledgeSnapshotLifecycleState.Active);

    private static KnowledgeRetrievalResult ExistingRetrievalResult(KnowledgeSnapshotView snapshot) => new()
    {
        Operation = KnowledgeSourceOperation.Search,
        ProjectionId = "default/agentstration-documentation",
        KnowledgeSourceUid = snapshot.Snapshot.KnowledgeSourceUid,
        KnowledgeSourceGeneration = snapshot.Snapshot.KnowledgeSourceGeneration,
        SnapshotName = snapshot.Snapshot.Name,
        SnapshotUid = snapshot.Snapshot.Uid,
        RetrievalFlow = new ResolvedKnowledgeFlowBinding("knowledge-retrieval-builtin", ResourceNamespace.Default,
            "1.0.0", true, null, null, KnowledgeFlowContracts.Retrieval),
        FlowRunId = "flowrun-retrieval-0123456789abcdef",
        CorrelationId = "retrieval-correlation",
        Items =
        [
            new KnowledgeRetrievalItem
            {
                Id = "artifact-0123456789abcdef:0",
                ArtifactId = "artifact-0123456789abcdef",
                Content = "Agentstration documentation",
                MediaType = "application/json"
            }
        ]
    };

    private sealed class KnowledgeClientStub(ProjectionResource? source = null, KnowledgeSourceToolExposureResource? exposure = null, IReadOnlyList<KnowledgeSnapshotView>? snapshots = null, KnowledgeRetrievalResult? retrievalResult = null) : IKnowledgeSourcesClient
    {
        public List<KnowledgeProjectionResource> Projections { get; } = [];
        public Func<StartKnowledgeProjectionRequest, CancellationToken, Task<ResourceSnapshot<KnowledgeProjectionResource>>>? ProjectionStarter { get; set; }
        public int ProjectionStarts { get; private set; }
        public int ProjectionReads { get; private set; }
        public bool RejectProjectionRefresh { get; set; }
        public IReadOnlyList<KnowledgeSnapshotView> Snapshots { get; set; } = snapshots ?? [];
        public bool RejectNativeDataset { get; set; }
        public bool DependenciesStale { get; set; }
        public int ReadinessCalls { get; private set; }
        public KnowledgeSourceReadiness? ReadinessOverride { get; init; }
        public CreateProjectionRequest? CreatedRequest { get; private set; }
        public PutKnowledgeSourceRequest? UpdatedRequest { get; private set; }
        public ResourceSnapshot<ProjectionResource>? ReadOverride { get; set; }
        public Exception? ReadFailure { get; set; }
        public Func<string, Task<ResourceSnapshot<ProjectionResource>>>? ReadSource { get; set; }
        public Exception? WriteFailure { get; set; }
        public string CurrentEtag { get; set; } = "\"etag-1\"";
        public string? UpdatedEtag { get; private set; }
        public StartKnowledgeProjectionRequest? StartedProjectionRequest { get; private set; }
        public PublishKnowledgeSourceToolExposureRequest? PublishedExposureRequest { get; private set; }
        public bool RejectExposurePublication { get; set; }
        public KnowledgeSourceToolProposal? ToolProposal { get; set; }
        public int ProposalCalls { get; private set; }
        public Task<KnowledgeSourceToolProposal?> GetToolProposalAsync(ResourceNamespace ns, string name, CancellationToken ct = default)
        {
            ProposalCalls++;
            return Task.FromResult<KnowledgeSourceToolProposal?>(ToolProposal ?? new()
            {
                SourceUid = source?.Uid ?? Guid.Empty,
                SourceGeneration = source?.Generation ?? 1,
                Digest = "reviewed-proposal",
                ToolSetName = name + ".access",
                Ready = !DependenciesStale
            });
        }

        public Task<IReadOnlyList<ProjectionResource>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectionResource>>(source is null ? [] : [source]);
        public Task<ResourceSnapshot<ProjectionResource>> GetAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
            ReadSource is not null ? ReadSource(name) : ReadFailure is not null ? Task.FromException<ResourceSnapshot<ProjectionResource>>(ReadFailure) : ReadOverride is not null ? Task.FromResult(ReadOverride) : source is not null ? Task.FromResult(new ResourceSnapshot<ProjectionResource>(source, CurrentEtag)) : throw new NotSupportedException();
        public Task<ResourceSnapshot<ProjectionResource>> GetAsync(ResourceScopeRef owner, ResourceNamespace ns, string name, CancellationToken ct = default)
        {
            Assert.AreEqual(source?.ScopeRef, owner);
            return GetAsync(ns, name, ct);
        }
        public Task<ResourceSnapshot<ProjectionResource>> CreateAsync(CreateProjectionRequest request, CancellationToken cancellationToken = default)
        {
            if (RejectNativeDataset && request.Definition.Enabled) throw new AgentstrationApiException("private-response-detail", "test-error", System.Net.HttpStatusCode.UnprocessableEntity)
            { ProblemType = "https://agentstration.dev/problems/knowledge_projection_dataset_input_unsupported" };
            CreatedRequest = request;
            var created = new ProjectionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeResourceKinds.Projection,
                Metadata = new() { Name = request.Name, Namespace = request.Namespace ?? ResourceNamespace.Default },
                ScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()),
                Definition = request.Definition
            };
            return Task.FromResult(new ResourceSnapshot<ProjectionResource>(created, "\"etag-created\""));
        }
        public Task<ResourceSnapshot<ProjectionResource>> UpdateAsync(ResourceNamespace @namespace, string name, PutKnowledgeSourceRequest request, string etag, CancellationToken cancellationToken = default)
        {
            if (WriteFailure is not null) return Task.FromException<ResourceSnapshot<ProjectionResource>>(WriteFailure);
            UpdatedRequest = request; UpdatedEtag = etag; CurrentEtag = "\"etag-2\""; ReadOverride = null;
            if (source is not null) source = source with { Definition = request.Properties };
            if (request.RebindDependencies) DependenciesStale = false;
            return source is not null
                ? Task.FromResult(new ResourceSnapshot<ProjectionResource>(source, "\"etag-2\""))
                : throw new NotSupportedException();
        }
        public Task<ResourceSnapshot<ProjectionResource>> SetEnabledAsync(ResourceNamespace @namespace, string name, bool enabled, string etag, CancellationToken cancellationToken = default)
        {
            if (source is null) throw new NotSupportedException();
            source = source with { Definition = source.Definition with { Enabled = enabled } };
            return Task.FromResult(new ResourceSnapshot<ProjectionResource>(source, CurrentEtag));
        }
        public Task DeleteAsync(ResourceNamespace @namespace, string name, string etag, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<KnowledgeSourceReadiness> GetReadinessAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default)
        {
            ReadinessCalls++;
            if (ReadinessOverride is { } readiness) return Task.FromResult(readiness);
            if (DependenciesStale) return Task.FromResult(new KnowledgeSourceReadiness(false, false, null, ["Pinned Data Source dependency for binding 'documentation' is stale."]));
            if (source is { Definition.Enabled: false, Composition: not null })
                return Task.FromResult(new KnowledgeSourceReadiness(false, false, null, ["KnowledgeSource is disabled."], source.Composition.ProjectionFlow));
            return source is { Definition.Enabled: false, Composition: null }
                ? Task.FromResult(new KnowledgeSourceReadiness(false, false, null, ["Non-executable draft"]))
                : Task.FromResult(new KnowledgeSourceReadiness(true, true,
                new ResolvedKnowledgeFlowBinding("knowledge-retrieval-builtin", ResourceNamespace.Default, "1.0.0", true, null, null, KnowledgeFlowContracts.Retrieval),
                [],
                new ResolvedKnowledgeFlowBinding("knowledge-projection-builtin", ResourceNamespace.Default, "1.0.0", true, ProjectionInputSchema, null, KnowledgeFlowContracts.Projection),
                [new("documentation", DataSourceScope, Guid.NewGuid(), true, null, null)]));
        }
        public Task<KnowledgeSourceToolExposureResource?> GetExposureAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) => Task.FromResult(exposure);
        public Task<ResourceSnapshot<KnowledgeSourceToolExposureResource>> PublishExposureAsync(ResourceNamespace @namespace, string name, PublishKnowledgeSourceToolExposureRequest request, CancellationToken cancellationToken = default)
        {
            PublishedExposureRequest = request;
            if (RejectExposurePublication) throw new HttpRequestException("Publication rejected.");
            exposure = (exposure ?? ExistingExposure()) with { ToolSetVersion = request.Version };
            return Task.FromResult(new ResourceSnapshot<KnowledgeSourceToolExposureResource>(exposure, "\"published\""));
        }
        public Task<IReadOnlyList<KnowledgeProjectionResource>> GetProjectionsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default)
        {
            ProjectionReads++;
            if (RejectProjectionRefresh) throw new HttpRequestException("Refresh unavailable");
            return Task.FromResult<IReadOnlyList<KnowledgeProjectionResource>>(Projections.ToArray());
        }
        public Task<ResourceSnapshot<KnowledgeProjectionResource>> StartProjectionAsync(ResourceNamespace @namespace, string name, StartKnowledgeProjectionRequest request, CancellationToken cancellationToken = default)
        {
            StartedProjectionRequest = request;
            ProjectionStarts++;
            if (ProjectionStarter is not null) return ProjectionStarter(request, cancellationToken);
            var projection = new KnowledgeProjectionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeResourceKinds.KnowledgeProjection,
                Metadata = new() { Name = "projection-0123456789abcdef", Namespace = @namespace },
                ScopeRef = source?.ScopeRef,
                KnowledgeSourceUid = source?.Uid ?? Guid.NewGuid(),
                KnowledgeSourceName = name,
                KnowledgeSourceNamespace = @namespace,
                KnowledgeSourceGeneration = source?.Generation ?? 1,
                ProjectionFlow = new("knowledge-projection-builtin", ResourceNamespace.Default, "1.0.0", true, null, null, KnowledgeFlowContracts.Projection),
                RetrievalFlow = new("knowledge-retrieval-builtin", ResourceNamespace.Default, "1.0.0", true, null, null, KnowledgeFlowContracts.Retrieval),
                ProjectionFlowRunId = "flowrun-knowledge-0123456789abcdef",
                State = KnowledgeProjectionState.Succeeded,
                IdempotencyKey = request.IdempotencyKey,
                CorrelationId = "projection-0123456789abcdef",
                CreatedBy = Guid.NewGuid(),
                TenantId = Guid.NewGuid(),
                WorkspaceId = source?.ScopeRef?.TargetId ?? Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                SnapshotName = "snapshot-0123456789abcdef"
            };
            Projections.Add(projection);
            return Task.FromResult(new ResourceSnapshot<KnowledgeProjectionResource>(projection, "\"projection-etag\""));
        }
        public Task<IReadOnlyList<KnowledgeSnapshotView>> GetSnapshotsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) => Task.FromResult(Snapshots);
        public Task<KnowledgeSnapshotView> SelectActiveSnapshotAsync(ResourceNamespace @namespace, string name, string snapshotName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public string? NativeSourceName { get; private set; }
        public Func<KnowledgeDocumentQueryRequest, Task<KnowledgeAccessResult>>? DocumentQuery { get; init; }
        public Task<KnowledgeAccessResult> QueryDocumentsAsync(ResourceNamespace ns, string name, KnowledgeDocumentQueryRequest request, CancellationToken ct = default) =>
            DocumentQuery?.Invoke(request) ?? throw new NotSupportedException();
        public KnowledgeAccessStatus? ContentStatus { get; init; }
        public Task<KnowledgeAccessStatus> GetContentStatusAsync(ResourceNamespace @namespace, string name, KnowledgeStatusRequest request, CancellationToken cancellationToken = default) =>
            ContentStatus is null ? throw new NotSupportedException() : Task.FromResult(ContentStatus);
        public Task<KnowledgeAccessResult> SearchRegexAsync(ResourceNamespace @namespace, string name, KnowledgeRegexRequest request, CancellationToken cancellationToken = default)
        {
            NativeSourceName = name;
            return retrievalResult is null ? throw new NotSupportedException() : Task.FromResult(new KnowledgeAccessResult
            {
                State = "ready",
                SourceUid = retrievalResult.KnowledgeSourceUid,
                SnapshotId = retrievalResult.SnapshotName,
                Matches = retrievalResult.Items.Select(item => new KnowledgeRegexMatch(item.ArtifactId,
                    new(0, 10), new(0, 10), item.Content ?? string.Empty)).ToArray(),
                EndOfSelection = true
            });
        }
        public Task<KnowledgeRetrievalResult> SearchAsync(ResourceNamespace @namespace, string name, SearchKnowledgeRequest request, CancellationToken cancellationToken = default) =>
            retrievalResult is null ? throw new NotSupportedException() : Task.FromResult(retrievalResult);
        public Task<KnowledgeRetrievalResult> QueryAsync(ResourceNamespace @namespace, string name, QueryKnowledgeRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<KnowledgeRetrievalResult> ReadAsync(ResourceNamespace @namespace, string name, ReadKnowledgeRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FlowClientStub : IFlowApiClient
    {
        public Dictionary<string, FlowRun> Runs { get; } = [];
        public List<(string Id, ResourceScopeRef Scope)> RunReads { get; } = [];
        public Task<FlowRun> GetFlowRunAsync(string id, ResourceScopeRef scope, CancellationToken token)
        { RunReads.Add((id, scope)); return Task.FromResult(Runs.TryGetValue(id, out var run) ? run : throw new NotSupportedException()); }
        public bool SystemManagedTransformation { get; init; }
        public FlowGraphDefinition? SequenceGraph { get; init; }
        public IReadOnlyList<string> TransformationVersions { get; init; } = ["1.0.0"];
        public CreateFlowDraftRequest? CreatedTransformation { get; private set; }
        public bool FailCreation { get; init; }
        internal static readonly ResourceScopeRef WorkspaceScope = ResourceScopeRef.Workspace(
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));

        public TaskCompletionSource<IReadOnlyList<FlowSummary>>? PendingListing { get; set; }
        public Task<IReadOnlyList<FlowSummary>> GetFlowsAsync(CancellationToken cancellationToken) => PendingListing?.Task ?? Task.FromResult<IReadOnlyList<FlowSummary>>(
        [
            new("knowledge-projection-builtin", "Knowledge projection", "flow", "1.0.0", "Published", 1, 0, DateTimeOffset.UtcNow) { ActiveVersion = "1.0.0", ScopeRef = WorkspaceScope },
            new("knowledge-retrieval-builtin", "Knowledge retrieval", "flow", "1.0.0", "Published", 1, 0, DateTimeOffset.UtcNow) { ActiveVersion = "1.0.0", ScopeRef = WorkspaceScope },
            new("artifact-transform-builtin", "Artifact transform", "flow", "1.0.0", "Published", 1, 0, DateTimeOffset.UtcNow) { ActiveVersion = "1.0.0", ScopeRef = WorkspaceScope }
        ]);
        public Task<FlowResponse> GetFlowAsync(string flowId, CancellationToken cancellationToken)
        {
            var contract = Contract(flowId);
            return Task.FromResult(new FlowResponse(flowId, flowId, null, "1.0.0", true, "1.0.0",
                new WorkflowFlowDefinition("input", [], [], []),
                new Dictionary<string, string> { [FlowMetadataKeys.Contract] = contract, ["systemManaged"] = (SystemManagedTransformation && flowId == "artifact-transform-builtin").ToString() },
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
            { ScopeRef = WorkspaceScope });
        }
        public Task<FlowResourceSnapshot> GetFlowSnapshotAsync(string flowId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowResourceSnapshot> CreateFlowAsync(CreateFlowRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowResourceSnapshot> UpdateFlowAsync(string flowId, UpdateFlowRequest request, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowVersionResponse> CreateFlowVersionAsync(string flowId, CreateFlowVersionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<FlowVersionResponse>> GetFlowVersionsAsync(string flowId, CancellationToken cancellationToken)
        {
            var contract = Contract(flowId);
            var inputSchema = flowId switch
            {
                "knowledge-projection-builtin" => ProjectionInputSchema,
                "artifact-transform-builtin" => TransformationInputSchema,
                _ => (JsonElement?)null
            };
            return Task.FromResult<IReadOnlyList<FlowVersionResponse>>((flowId == "artifact-transform-builtin" ? TransformationVersions : ["1.0.0"])
                .Select(version => new FlowVersionResponse(flowId, version, null,
                    new WorkflowFlowDefinition("input", [], [], []),
                    new Dictionary<string, string> { [FlowMetadataKeys.Contract] = contract }, DateTimeOffset.UtcNow,
                    (flowId == "artifact-transform-builtin" ? SequenceGraph : null) ?? new FlowGraphDefinition { EntryStep = "input", InputSchema = inputSchema })).ToArray());
        }
        private static string Contract(string flowId) => flowId switch
        {
            "knowledge-projection-builtin" => KnowledgeFlowContracts.Projection,
            "artifact-transform-builtin" => KnowledgeFlowContracts.ArtifactTransformation,
            _ => KnowledgeFlowContracts.Retrieval
        };
        public Task<IReadOnlyList<FlowRun>> GetFlowRunsAsync(string? flowId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowRun> GetFlowRunAsync(string runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<FlowRunEvent>> GetFlowRunEventsAsync(string runId, long afterSequence, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InputRequest>> GetFlowRunInputsAsync(string runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InputRequest> RespondToFlowRunInputAsync(string runId, string inputId, JsonElement value, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowRun> CreateFlowRunAsync(string flowId, CreateFlowRunRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowRun> CancelFlowRunAsync(string runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public async IAsyncEnumerable<FlowRun> ObserveFlowRunAsync(string runId, [EnumeratorCancellation] CancellationToken cancellationToken) { await Task.CompletedTask; yield break; }
        public Task<FlowDraftResponse> CreateDraftAsync(CreateFlowDraftRequest request, CancellationToken cancellationToken)
        {
            if (FailCreation) throw new HttpRequestException("Synthetic rejection.");
            CreatedTransformation = request;
            return Task.FromResult(new FlowDraftResponse(new()
            {
                WorkspaceId = new(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")),
                ScopeRef = request.ScopeRef,
                Id = request.Name + "-draft",
                FlowId = new(request.Name),
                DisplayName = request.DisplayName,
                Definition = new() { EntryStep = "input" },
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            }, "created"));
        }
        public Task<FlowDraftResponse> GetDraftAsync(string flowId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowDraftResponse> SaveDraftAsync(string flowId, UpdateFlowDraftRequest request, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowValidationResponse> ValidateDraftAsync(string flowId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowSourceResponse> GetDraftSourceAsync(string flowId, string format, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowDraftResponse> ReplaceDraftSourceAsync(string flowId, ReplaceFlowSourceRequest request, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowVersionResponse> PublishDraftAsync(string flowId, PublishFlowDraftRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowRun> CreateDraftRunAsync(string flowId, CreateFlowRunRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowDraftResponse> CreateDraftFromVersionAsync(string flowId, string version, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class DataSourcesClientStub(bool withTarget = false) : IDataSourcesClient
    {
        public bool FailTargets { get; set; }
        private static readonly DataSourceResource Source = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            Metadata = new() { Name = "documentation" },
            ScopeRef = DataSourceScope,
            Definition = new()
            {
                DisplayName = "Documentation",
                Profile = new("web-builtin", DataSourceScope)
            }
        };
        public Task<IReadOnlyList<DataSourceResource>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DataSourceResource>>([Source]);
        public Task<ResourceSnapshot<DataSourceResource>> GetAsync(ResourceNamespace ns, string name, ResourceScopeRef scope, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ResourceSnapshot<DataSourceResource>> CreateAsync(CreateDataSourceRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ResourceSnapshot<DataSourceResource>> UpdateAsync(ResourceNamespace ns, string name, ResourceScopeRef scope, PutDataSourceRequest request, string etag, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(ResourceNamespace ns, string name, ResourceScopeRef scope, string etag, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DataSourceReadiness> GetReadinessAsync(ResourceNamespace ns, string name, ResourceScopeRef scope, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DataSourceAcquisitionResource>> GetAcquisitionsAsync(ResourceNamespace ns, string name, ResourceScopeRef sourceScope, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ResourceSnapshot<DataSourceAcquisitionResource>> StartAcquisitionAsync(ResourceNamespace ns, string name, ResourceScopeRef sourceScope, StartDataSourceAcquisitionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DataSourceAcquisitionTargetView>> GetAcquisitionTargetsAsync(ResourceNamespace ns,
            string name, ResourceScopeRef sourceScope, CancellationToken cancellationToken = default) =>
            FailTargets ? Task.FromException<IReadOnlyList<DataSourceAcquisitionTargetView>>(new AgentstrationApiException("private-response-detail", "test-error"))
            : Task.FromResult<IReadOnlyList<DataSourceAcquisitionTargetView>>(withTarget
                ? [new(new DataSourceAcquisitionTargetResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1, Kind = DataSourceResourceKinds.DataSourceAcquisitionTarget,
                    Metadata = new() { Name = "documents" }, ScopeRef = DataSourceScope, DisplayName = "Documents",
                    DataSourceScopeRef = DataSourceScope, DataSourceUid = Source.Uid, DataSourceName = Source.Name,
                    DataSourceNamespace = Source.Namespace, DataSourceGeneration = Source.Generation,
                    DiscoveryId = "discovery-1", DiscoveryUid = Guid.NewGuid(), ChoiceId = "documents",
                    ChoiceDisplayName = "Documents", Profile = new ResolvedDataSourceProfile
                    {
                        Name = "web-builtin", Namespace = ResourceNamespace.Default, ScopeRef = DataSourceScope,
                        Uid = Guid.NewGuid(), Generation = 1, Version = "1.0.0", DefinitionHash = "hash",
                        DependencyHash = "dependencies",
                        Definition = new DataSourceProfileProperties { DisplayName = "Web", AcquisitionFlow = new() { Name = "acquire" } },
                        AcquisitionFlow = new("acquire", ResourceNamespace.Default, "1.0.0", false,
                            null, null, DataSourceFlowContracts.Acquisition, "sha256:acquire") { ScopeRef = DataSourceScope }
                    }, PromotedAt = DateTimeOffset.UtcNow, PromotedBy = Guid.Empty
                }, false, [])] : []);
    }

}
