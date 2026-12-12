using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed partial class DataSourceDatasetEditorTests
{
    [TestMethod]
    public async Task HttpQueryParametersUseSingleLineSharedValueInputsWithTheirSchemaConstraints()
    {
        using var handler = new DatasetHandler(withParameters: true);
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(rendered, handler);

        var binding = rendered.Find("[data-testid='dataset-parameter-query-value-requirement']");
        Assert.IsTrue(binding.ClassList.Contains("binding-requirement-compact"));
        Assert.IsFalse(binding.ClassList.Contains("panel"));
        Assert.IsEmpty(binding.QuerySelectorAll(".panel-header"));
        var input = rendered.Find("[data-testid='dataset-parameter-query-binding-literal'] input");
        Assert.AreEqual("2048", input.GetAttribute("maxlength"));
        Assert.HasCount(0, rendered.FindAll("[data-testid='dataset-parameter-query-binding-literal'] textarea"));
        await input.InputAsync("RSS search");
        rendered.WaitForAssertion(() => Assert.IsTrue(ConfigurationComplete(rendered)));
        await CompleteCreationAsync(rendered);
        rendered.WaitForAssertion(() => Assert.AreEqual("RSS search", handler.Created!.Properties.Dataset!.Acquisition.Parameters.GetProperty("query").GetString()));
    }

    [TestMethod]
    public async Task InvalidNamespaceKeepsTheValueEditorMountedAndDisablesContextualCreation()
    {
        using var handler = new DatasetHandler(withParameters: true);
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(rendered, handler);
        await rendered.Find("[data-testid='dataset-parameter-query-binding-kind']").ChangeAsync("Parameter");
        await rendered.Find("[data-testid='dataset-namespace']").ChangeAsync("invalid namespace");
        Assert.IsTrue(rendered.Find("[data-testid='dataset-parameter-query-binding-create']").HasAttribute("disabled"));
        Assert.IsNotNull(rendered.FindComponent<DataSourceOperationParametersEditor>());
        await rendered.Find("[data-testid='dataset-namespace']").ChangeAsync("valid");
        Assert.IsFalse(rendered.Find("[data-testid='dataset-parameter-query-binding-create']").HasAttribute("disabled"));
        Assert.IsNull(handler.Created);
    }

    [TestMethod]
    [DataRow("Parameter")]
    [DataRow("Secret")]
    public async Task SharedValueEditorSavesAnExactReferenceWithoutCopyingItsValue(string kind)
    {
        using var handler = new DatasetHandler(withParameters: true);
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(rendered, handler);
        await rendered.Find("[data-testid='dataset-parameter-query-binding-kind']").ChangeAsync(kind);
        rendered.WaitForAssertion(() => Assert.IsFalse(ConfigurationComplete(rendered)));
        var resource = rendered.WaitForElement("[data-testid='dataset-parameter-query-binding-target'] option:not([value=''])");
        await rendered.Find("[data-testid='dataset-parameter-query-binding-target']").ChangeAsync(resource.GetAttribute("value"));
        rendered.WaitForAssertion(() => Assert.IsTrue(ConfigurationComplete(rendered)));
        await CompleteCreationAsync(rendered);
        rendered.WaitForAssertion(() => Assert.IsNotNull(handler.Created));
        var saved = handler.Created!.Properties.Dataset!.Acquisition;
        Assert.IsFalse(saved.Parameters.TryGetProperty("query", out _));
        var binding = saved.ParameterBindings.Single();
        Assert.AreEqual("query", binding.Name);
        Assert.AreEqual(ResourceScopeRef.Instance, binding.Parameter?.ScopeRef ?? binding.Secret?.ScopeRef);
        Assert.AreEqual("query-value", binding.Parameter?.Address.Name ?? binding.Secret?.Address.Name);
        Assert.DoesNotContain("synthetic-parameter-value", JsonSerializer.Serialize(saved));
    }

    [TestMethod]
    public async Task AuthorizedOperationContractCanBeSavedWithoutTypeCatalogueAccess()
    {
        using var handler = new DatasetHandler { HideTypeCatalogue = true };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(rendered, handler);
        Assert.IsEmpty(rendered.FindAll("[data-testid='dataset-operation-ineligible']"));
        Assert.IsTrue(ConfigurationComplete(rendered));
        await CompleteCreationAsync(rendered);
        rendered.WaitForAssertion(() => Assert.IsNotNull(handler.Created));
        Assert.AreEqual(handler.Operation.Uid, handler.Created!.Properties.Dataset!.Acquisition.Operation.OperationUid);
    }

    [TestMethod]
    [DataRow("en-US", "Freshness duration (hh:mm:ss)")]
    [DataRow("fr-FR", "Durée de fraîcheur (hh:mm:ss)")]
    public async Task DirectModeRequiresExplicitPermissionAndRejectsRetentionWithoutStorage(string cultureName, string expected)
    {
        using var culture = new TestCultureScope(cultureName);
        using var handler = new DatasetHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        var serviceSelection = rendered.WaitForElement("[data-testid='dataset-service']");
        Assert.IsNotNull(rendered.Find($"label[for='{serviceSelection.Id}']"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(serviceSelection.GetAttribute("aria-describedby")));
        await rendered.Find("[data-testid='dataset-service']").ChangeAsync(handler.Service.Uid.ToString());
        await rendered.Find("[data-testid='dataset-operation']").ChangeAsync($"{handler.Operation.Uid}:{handler.Operation.Generation}:{handler.Operation.Definition.DefinitionDigest}");
        await rendered.Find("[data-testid='data-source-display-name']").ChangeAsync("Direct inventory");
        await rendered.Find("[data-testid='data-source-name']").ChangeAsync("direct-inventory");
        Assert.IsFalse(ConfigurationComplete(rendered));
        await rendered.Find("[data-testid='dataset-allow-direct']").ChangeAsync(true);
        rendered.WaitForAssertion(() => Assert.Contains(expected, rendered.Markup));
        await rendered.Find("[data-testid='lifecycle-ttl']").ChangeAsync("01:00:00");
        Assert.IsFalse(ConfigurationComplete(rendered));
        Assert.IsNull(handler.Created);
        await rendered.Find("[data-testid='lifecycle-ttl']").ChangeAsync("");
        Assert.IsTrue(ConfigurationComplete(rendered));
        await CompleteCreationAsync(rendered);
        rendered.WaitForAssertion(() => Assert.IsNotNull(handler.Created));
        Assert.IsNull(handler.Created!.Properties.Dataset!.Storage);
        Assert.IsTrue(handler.Created.Properties.Dataset.Lifecycle!.AllowDirect);
        Assert.IsNull(handler.Created.Properties.Dataset.Lifecycle.TimeToLive);
    }

    [TestMethod]
    [DataRow("en-US", "No configuration")]
    [DataRow("fr-FR", "Sans configuration")]
    public async Task EmptyInputShowsNoArtificialFormAndCreationPinsReviewedOperationAndStorage(string cultureName, string expected)
    {
        using var culture = new TestCultureScope(cultureName);
        using var context = new BunitContext();
        context.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetVoidResult();
        using var handler = new DatasetHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://agentstration.test/") };
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var state = new ConsoleContextState(new ContextProvider());
        await state.EnsureLoadedAsync(default);
        context.Services.AddSingleton(state);
        context.Services.AddSingleton<ISchemasClient>(new SchemasApiClient(http));
        context.Services.AddSingleton<IDataSpacesClient>(new DataSpacesApiClient(http));
        context.Services.AddSingleton<IStructuredModelsClient>(new StructuredModelsApiClient(http));
        context.Services.AddSingleton<IDataMaterializationsClient>(new DataMaterializationsApiClient(http));
        context.Services.AddSingleton<IDataSourcesClient>(new DataSourcesApiClient(http));
        context.Services.AddSingleton<IStoragesClient>(new StoragesApiClient(http));
        context.Services.AddSingleton<IConnectedServicesClient>(new ConnectedServicesApiClient(http));
        context.Services.AddSingleton<IConnectedServiceOperationsClient>(new ConnectedServiceOperationsApiClient(http));
        context.Services.AddSingleton<IResourceAccessPolicyClient>(new ResourceAccessPolicyApiClient(http));
        context.Services.AddSingleton<IResourceScopeInventoryClient>(new ResourceScopeInventoryApiClient(http));
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(parameters => parameters.Add(component => component.ScopeRef, "/instance"));
        rendered.WaitForElement("[data-testid='dataset-operation']");
        var storage = handler.Storage;
        var operation = handler.Operation;
        await rendered.Find("[data-testid='dataset-storage']").ChangeAsync($"{storage.Uid}:{storage.Generation}:{storage.ObservedState!.BindingDigest}");
        await rendered.Find("[data-testid='dataset-service']").ChangeAsync(handler.Service.Uid.ToString());
        await rendered.Find("[data-testid='dataset-operation']").ChangeAsync($"{operation.Uid}:{operation.Generation}:{operation.Definition.DefinitionDigest}");
        rendered.WaitForAssertion(() => Assert.Contains(expected, rendered.Find("[data-testid='dataset-parameters']").TextContent));
        Assert.HasCount(0, rendered.FindAll("[data-testid='dataset-parameters'] input, [data-testid='dataset-parameters'] textarea"));
        Assert.IsNull(handler.Created);
        await rendered.Find("[data-testid='data-source-display-name']").ChangeAsync("Inventory");
        await rendered.Find("[data-testid='data-source-name']").ChangeAsync("inventory");
        await CompleteCreationAsync(rendered);
        rendered.WaitForAssertion(() => Assert.IsNotNull(handler.Created));
        Assert.IsNull(handler.Created!.Properties.Profile);
        Assert.AreEqual(storage.Uid, handler.Created.Properties.Dataset!.Storage!.StorageUid);
        Assert.AreEqual(operation.Uid, handler.Created.Properties.Dataset.Acquisition.Operation.OperationUid);
        Assert.AreEqual(operation.Generation, handler.Created.Properties.Dataset.Acquisition.Operation.Generation);
        Assert.AreEqual("{}", handler.Created.Properties.Dataset.Acquisition.Parameters.GetRawText());
        Assert.AreEqual("{}", handler.Created.Properties.Configuration.GetRawText());
        Assert.AreEqual(0, handler.Activations);
        Assert.AreEqual(0, handler.Discoveries);
        Assert.IsEmpty(rendered.FindAll("[data-testid='connected-service-start-discovery'], [data-testid='dataset-operation-enabled']"));
        handler.Existing = true;
        rendered.Render(p => p.Add(c => c.Name, "inventory"));
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid='data-source-start-acquisition']").HasAttribute("disabled")));
    }

    [TestMethod]
    public async Task ServiceSelectionFiltersOperationsAndChangingParentClearsTheSavedCall()
    {
        using var handler = new DatasetHandler(withParameters: true);
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        rendered.WaitForElement("[data-testid='dataset-service']");
        Assert.IsTrue(rendered.Find("[data-testid='dataset-operation']").HasAttribute("disabled"));
        Assert.IsEmpty(rendered.FindAll("[data-testid='dataset-parameters']"));
        Assert.IsEmpty(rendered.FindAll("[data-testid='dataset-parameters'] textarea"));
        await rendered.Find("[data-testid='dataset-service']").ChangeAsync(handler.Service.Uid.ToString());
        Assert.IsEmpty(rendered.FindAll("[data-testid='dataset-parameters']"));
        var operationKey = $"{handler.Operation.Uid}:{handler.Operation.Generation}:{handler.Operation.Definition.DefinitionDigest}";
        var otherKey = $"{handler.OtherOperation.Uid}:{handler.OtherOperation.Generation}:{handler.OtherOperation.Definition.DefinitionDigest}";
        rendered.WaitForAssertion(() =>
        {
            Assert.HasCount(1, rendered.FindAll($"[data-testid='dataset-operation'] option[value='{operationKey}']"));
            Assert.IsEmpty(rendered.FindAll($"[data-testid='dataset-operation'] option[value='{otherKey}']"));
        });
        await rendered.Find("[data-testid='dataset-operation']").ChangeAsync(operationKey);
        Assert.HasCount(1, rendered.FindComponents<Agentstration.Web.Components.Values.ValueBindingRequirementEditor>());
        Assert.HasCount(3, rendered.FindAll("[data-testid='dataset-parameter-query-binding-kind'] option"));
        await rendered.Find("[data-testid='dataset-parameters'] [data-schema-path='$.query'] input").InputAsync("first-service-query");
        await rendered.Find("[data-testid='dataset-service']").ChangeAsync(handler.OtherService.Uid.ToString());
        Assert.IsEmpty(rendered.FindAll("[data-testid='dataset-parameters']"));
        Assert.AreEqual("", rendered.Find("[data-testid='dataset-operation']").GetAttribute("value"));
        Assert.IsFalse(ConfigurationComplete(rendered));
        Assert.IsEmpty(rendered.FindAll($"[data-testid='dataset-operation'] option[value='{operationKey}']"));
        Assert.HasCount(1, rendered.FindAll($"[data-testid='dataset-operation'] option[value='{otherKey}']"));
        await rendered.Find("[data-testid='dataset-operation']").ChangeAsync(otherKey);
        Assert.AreEqual("", rendered.Find("[data-testid='dataset-parameters'] [data-schema-path='$.query'] input").GetAttribute("value"));
        Assert.IsNull(handler.Created);
        Assert.AreEqual(0, handler.Discoveries);
    }

    [TestMethod]
    public async Task EditingAnOlderOperationPinSelectsItsParentWithoutAdoptingTheNewRevision()
    {
        using var handler = new DatasetHandler { Existing = true, NewerOperation = true };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.Name, "inventory").Add(c => c.ScopeRef, "/instance"));
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual(handler.Service.Uid.ToString(), rendered.Find("[data-testid='dataset-service']").GetAttribute("value"));
            Assert.AreEqual($"{handler.Operation.Uid}:{handler.Operation.Generation}:{handler.Operation.Definition.DefinitionDigest}", rendered.Find("[data-testid='dataset-operation']").GetAttribute("value"));
            Assert.IsFalse(ConfigurationComplete(rendered));
            Assert.IsNull(handler.Created);
        });
    }

    [TestMethod]
    [DataRow("en-US", "does not provide an acquisition Flow")]
    [DataRow("fr-FR", "ne fournit pas de Flow d’acquisition")]
    public async Task MissingAdapterExplainsIneligibilityAndPreventsEnabledSave(string cultureName, string expected)
    {
        using var culture = new TestCultureScope(cultureName);
        using var handler = new DatasetHandler { MissingAdapter = true };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(rendered, handler);
        rendered.WaitForAssertion(() => Assert.Contains(expected, rendered.Find("[data-testid='dataset-operation-ineligible']").TextContent));
        Assert.IsFalse(ConfigurationComplete(rendered));
        await rendered.Find("form").SubmitAsync();
        Assert.IsNull(handler.Created);
    }

    [TestMethod]
    public async Task ChangedTypeDigestCannotSilentlySupplyAnAcquisitionAdapter()
    {
        using var handler = new DatasetHandler { StaleType = true };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(rendered, handler);
        Assert.IsFalse(ConfigurationComplete(rendered));
        Assert.IsNotNull(rendered.Find("[data-testid='dataset-operation-ineligible']"));
        Assert.IsNull(handler.Created);
    }

    [TestMethod]
    [DataRow("en-US", "data_source_rule_invalid", "relative directory prefix")]
    [DataRow("fr-FR", "data_source_rule_invalid", "préfixe de répertoire relatif")]
    [DataRow("en-US", "data_source_composition_invalid", "JSON selection or projection")]
    [DataRow("fr-FR", "data_source_composition_invalid", "sélection ou une projection JSON")]
    public async Task SaveFailureShowsLocalizedReasonAndCorrelationWithoutRawValues(string cultureName, string code, string expected)
    {
        using var culture = new TestCultureScope(cultureName);
        using var handler = new DatasetHandler { FailSave = true, SaveFailureCode = code };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(rendered, handler);
        await CompleteCreationAsync(rendered);
        rendered.WaitForAssertion(() => Assert.AreEqual(code, rendered.Find("[data-testid='dataset-error-code']").TextContent));
        Assert.Contains(expected, rendered.Find("[role='alert']").TextContent);
        Assert.Contains("fixture-error-reference", rendered.Find("[role='alert']").TextContent);
        if (code == "data_source_composition_invalid") Assert.AreEqual("flow_composition_function_input_incompatible", rendered.Find("[data-testid='dataset-composition-error-code']").TextContent);
        Assert.DoesNotContain("private-saved-value", rendered.Markup);
    }

    [TestMethod]
    [DataRow("en-US", "Overview", "Definition", "Content")]
    [DataRow("fr-FR", "Vue d’ensemble", "Définition", "Contenu")]
    public async Task TabsKeepDraftInputsWhileOverviewAndYamlShowSavedDefinitionAndCancelRestoresIt(string cultureName, string overview, string definition, string content)
    {
        using var culture = new TestCultureScope(cultureName);
        using var handler = new DatasetHandler(withParameters: true) { Existing = true };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.Name, "inventory").Add(c => c.ScopeRef, "/instance"));
        rendered.WaitForElement("[data-resource-section=overview]");
        Assert.HasCount(10, rendered.FindAll("[data-resource-section]"));
        Assert.AreEqual(overview, rendered.Find("[data-resource-section='overview']").TextContent);
        Assert.AreEqual(definition, rendered.Find(".resource-navigation-entry[aria-expanded]").TextContent.Trim());
        Assert.AreEqual(content, rendered.Find("[data-resource-section='content']").TextContent);
        Assert.IsEmpty(rendered.FindAll("#data-source-dataset-definition"));
        DataSourceScreenTestSupport.Select(rendered, "definition/identity");
        Assert.IsNotNull(rendered.Find("#data-source-dataset-definition"));
        await rendered.Find("[data-testid=data-source-display-name]").ChangeAsync("Unsaved draft");
        DataSourceScreenTestSupport.Select(rendered, "definition/storage");
        await rendered.Find("[data-testid=dataset-prefix]").ChangeAsync("draft/");
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        await rendered.Find("[data-testid=dataset-parameters] [data-schema-path='$.query'] input").InputAsync("saved-call-draft");
        DataSourceScreenTestSupport.Select(rendered, "overview");
        Assert.DoesNotContain("Unsaved draft", rendered.Find("[data-testid=dataset-overview]").TextContent);
        Assert.DoesNotContain("draft/", rendered.Find("[data-testid=dataset-configuration-summary]").TextContent);
        DataSourceScreenTestSupport.Select(rendered, "yaml");
        Assert.Contains("Inventory", rendered.Find("[data-testid=dataset-yaml]").GetAttribute("value")!);
        Assert.DoesNotContain("Unsaved draft", rendered.Find("[data-testid=dataset-yaml]").GetAttribute("value")!);
        DataSourceScreenTestSupport.Select(rendered, "definition/identity");
        Assert.AreEqual("Unsaved draft", rendered.Find("[data-testid=data-source-display-name]").GetAttribute("value"));
        Assert.AreEqual("draft/", rendered.Find("[data-testid=dataset-prefix]").GetAttribute("value"));
        Assert.AreEqual("saved-call-draft", rendered.Find("[data-testid=dataset-parameters] [data-schema-path='$.query'] input").GetAttribute("value"));
        await rendered.Find(".unsaved-changes-bar button[type=button]").ClickAsync();
        rendered.WaitForAssertion(() => Assert.AreEqual("page", rendered.Find("[data-resource-section='definition/identity']").GetAttribute("aria-current")));
        DataSourceScreenTestSupport.Select(rendered, "definition/identity");
        Assert.AreEqual("Inventory", rendered.Find("[data-testid=data-source-display-name]").GetAttribute("value"));
        DataSourceScreenTestSupport.Select(rendered, "definition/storage");
        Assert.AreEqual("", rendered.Find("[data-testid=dataset-prefix]").GetAttribute("value"));
        Assert.IsNull(handler.Created);
        Assert.AreEqual(0, handler.Discoveries);
    }

    [TestMethod]
    public async Task ExpandedAcquisitionShowsABoundedArtifactCountAndOpensDetailsOnDemand()
    {
        using var handler = new DatasetHandler { Existing = true, WithHistory = true, ArtifactCount = 100 };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        context.Services.AddSingleton<IConsoleNavigationContext>(new ArtifactNavigationContext());
        DataSourceScreenTestSupport.Configure(context);
        context.ComponentFactories.AddStub<DataSourceAcquisitionArtifacts>("<div data-testid='artifact-inspection'></div>");
        var rendered = context.Render<DataSourceDatasetEditor>(parameters => parameters.Add(value => value.Name, "inventory").Add(value => value.ScopeRef, "/instance"));
        rendered.WaitForAssertion(() => Assert.HasCount(3, rendered.FindAll(".resource-overview [data-testid=dataset-artifact-count]")));
        DataSourceScreenTestSupport.Select(rendered, "acquisitions");
        var pane = rendered.Find(".resource-details-section:not([hidden])");
        Assert.HasCount(4, pane.QuerySelectorAll("[data-testid=dataset-artifact-count]"));
        Assert.IsEmpty(pane.QuerySelectorAll("[data-testid=dataset-artifact-link]"));
        Assert.DoesNotContain(handler.Acquisitions[0].Manifest!.Artifacts[0].ArtifactId, pane.TextContent);
        Assert.IsEmpty(rendered.FindAll("[data-testid=artifact-inspection]"));
        rendered.Find(".resource-details-section:not([hidden]) [data-testid=dataset-view-artifacts]").Click();
        Assert.HasCount(1, rendered.FindAll(".resource-details-section:not([hidden]) [data-testid=artifact-inspection]"));
        Assert.AreEqual("true", rendered.Find(".resource-details-section:not([hidden]) [data-testid=dataset-view-artifacts]").GetAttribute("aria-expanded"));
    }

    [TestMethod]
    [DataRow("en-US", "structured_ingestion_input_limit", "The acquired content exceeds the structured ingestion size limit.")]
    [DataRow("fr-FR", "structured_ingestion_logical_limit", "Le contenu acquis dépasse la taille maximale autorisée pour l’ingestion structurée.")]
    [DataRow("fr-FR", "structured_ingestion_records_limit", "Le nombre d’enregistrements dépasse la limite configurée par publication.")]
    public async Task AcquisitionHistoryReportsConfiguredIngestionLimits(string cultureName, string errorCode, string expected)
    {
        using var culture = new TestCultureScope(cultureName);
        using var handler = new DatasetHandler { Existing = true, WithHistory = true, HistoryErrorCode = errorCode };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.Name, "inventory").Add(c => c.ScopeRef, "/instance"));
        rendered.WaitForElement("[data-testid=dataset-composition]");
        DataSourceScreenTestSupport.Select(rendered, "acquisitions");
        rendered.WaitForAssertion(() =>
            Assert.Contains(expected, rendered.Find(".resource-details-section:not([hidden]) [data-state=Failed]").TextContent));
    }

    [TestMethod]
    public async Task OverviewOrdersAndLimitsHistoryAndReadingAnAcquisitionOpensTheContentTab()
    {
        using var handler = new DatasetHandler { Existing = true, WithHistory = true };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var rendered = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.Name, "inventory").Add(c => c.ScopeRef, "/instance"));
        rendered.WaitForAssertion(() => Assert.HasCount(3, rendered.FindAll(".resource-overview [data-testid=data-source-acquisition-row]")));
        var chain = rendered.Find("[data-testid=dataset-composition]");
        Assert.IsNotNull(chain.QuerySelector("a.resource-name-link[href^='/connected-services/fixture?']"));
        var operation = chain.QuerySelector("a.resource-name-link[href^='/connected-service-operations/inventory?']");
        Assert.IsNotNull(operation);
        Assert.Contains("scopeRef=%2Finstance", operation.GetAttribute("href")!);
        Assert.IsNotNull(chain.QuerySelector("a.resource-name-link[href$='#definition/storage']"));
        Assert.IsNotNull(chain.QuerySelector(".collection-name-heading > strong[title='Inventory']"));
        Assert.Contains("flow-3", rendered.FindAll(".resource-overview [data-testid=data-source-acquisition-row]")[0].TextContent);
        Assert.IsEmpty(rendered.FindAll("[data-testid=dataset-latest-acquisition]"));
        var panels = rendered.FindAll(".resource-overview [data-testid]").Select(element => element.GetAttribute("data-testid")).ToList();
        Assert.IsTrue(panels.IndexOf("dataset-composition") < panels.IndexOf("dataset-acquisitions"));
        Assert.IsTrue(panels.IndexOf("dataset-acquisitions") < panels.IndexOf("dataset-identity-summary"));
        Assert.IsTrue(panels.IndexOf("dataset-identity-summary") < panels.IndexOf("dataset-configuration-summary"));
        DataSourceScreenTestSupport.Select(rendered, "acquisitions");
        Assert.HasCount(4, rendered.FindAll(".resource-details-section:not([hidden]) [data-testid=data-source-acquisition-row]"));
        await rendered.InvokeAsync(() => rendered.FindComponents<CollectionView<DataSourceAcquisitionResource>>().Last().Instance.SetNarrow(true));
        Assert.HasCount(4, rendered.FindAll(".resource-details-section:not([hidden]) li[data-testid=data-source-acquisition-row]"));
        Assert.Contains("acq-3", rendered.FindAll(".resource-details-section:not([hidden]) [data-testid=data-source-acquisition-row]")[0].TextContent);
        Assert.AreEqual("Succeeded", rendered.FindAll(".resource-details-section:not([hidden]) [data-testid=data-source-acquisition-row]")[0].GetAttribute("data-state"));
        Assert.IsNotNull(rendered.Find("[data-testid=data-source-acquisition-row] .collection-actions [data-testid=dataset-read-content]"));
        await rendered.FindAll(".resource-details-section:not([hidden]) [data-testid=dataset-read-content]")[1].ClickAsync();
        rendered.WaitForAssertion(() => Assert.AreEqual("page", rendered.Find("[data-resource-section='content']").GetAttribute("aria-current")));
        Assert.Contains("acq-2", rendered.Find("[data-testid=dataset-content]").TextContent);
        Assert.AreEqual(1, handler.ContentReads);
        Assert.IsEmpty(rendered.FindAll(".resource-details-section:not([hidden]) [data-testid=data-source-acquisition-row]"));
        await rendered.Find("[data-testid=dataset-content] button").ClickAsync();
        Assert.IsEmpty(rendered.FindAll("[data-testid=dataset-content]"));
        await rendered.Find(".dataset-content-picker select").ChangeAsync(handler.Acquisitions[0].Uid.ToString());
        rendered.WaitForAssertion(() => Assert.Contains("acq-0", rendered.Find("[data-testid=dataset-content]").TextContent));
        Assert.AreEqual(2, handler.ContentReads);
        Assert.IsEmpty(rendered.FindAll("[role=alert]"));
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public async Task DataSpaceMappingIsTheOnlyStructuredDestination(string cultureName)
    {
        using var culture = new TestCultureScope(cultureName);
        using var documents = new StructuredStorageUiFixture(collection: true);
        using var handler = new DatasetHandler { Storage = documents.Storage, StorageTypes = [documents.Type] };
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var destination = new DataSourceStructuredDestinationTests.DestinationApi();
        using var destinationHttp = new HttpClient(destination, disposeHandler: false) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        context.Services.AddSingleton<IDataSpacesClient>(new DataSpacesApiClient(destinationHttp));
        context.Services.AddSingleton<IStructuredModelsClient>(new StructuredModelsApiClient(destinationHttp));
        context.Services.AddSingleton<IDataMaterializationsClient>(new DataMaterializationsApiClient(destinationHttp));
        context.ComponentFactories.AddStub<ReusableSchemaBindingEditor>();
        DataSourceScreenTestSupport.Configure(context);
        var page = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(page, handler, selectContentStorage: false);
        Assert.IsEmpty(page.FindAll($"[data-testid=dataset-storage] option[value^='{handler.Storage.Uid}']"));
        Assert.IsEmpty(page.FindAll("[data-testid=dataset-document-collection]"));
        Assert.IsFalse(ConfigurationComplete(page));

        await page.Find("[data-testid=structured-destination-configure]").ClickAsync();
        Assert.IsEmpty(page.FindAll("[data-testid=dataset-storage], [data-testid=dataset-document-collection-required]"));
        Assert.IsNotNull(page.Find("[data-testid=dataset-allow-direct]"));
        Assert.IsNotNull(page.Find("[data-testid=dataset-structured-mapping-required]"));
        Assert.IsFalse(ConfigurationComplete(page));
        Assert.IsNull(handler.Created);

        await page.Find("[data-testid=structured-destination-cancel]").ClickAsync();
        Assert.IsNotNull(page.Find("[data-testid=dataset-storage]"));
        Assert.IsEmpty(page.FindAll("[data-testid=dataset-document-collection]"));
        Assert.IsFalse(ConfigurationComplete(page));

        await page.Find("[data-testid=structured-destination-configure]").ClickAsync();
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"title":{"type":"string"}}}
            """);
        var logicalSource = new SchemaBinding { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = schema.RootElement } };
        var sourceEditor = page.FindComponent<DataSourceStructuredDestination>().FindComponent<Stub<ReusableSchemaBindingEditor>>().Instance;
        await page.InvokeAsync(() => sourceEditor.Parameters.Get(editor => editor.ValueChanged).InvokeAsync(new(logicalSource, schema.RootElement)));
        await page.Find("[data-testid=structured-destination-preview]").ClickAsync();
        Assert.IsFalse(ConfigurationComplete(page));
        await page.Find("[data-testid=structured-destination-apply]").ClickAsync();
        page.WaitForAssertion(() => Assert.IsNotNull(page.Find("[data-testid=dataset-storage-section] [data-testid=materialization-mapping]")));
        Assert.IsTrue(ConfigurationComplete(page));
        Assert.IsEmpty(page.FindAll("[data-testid=dataset-document-collection], [data-testid=dataset-structured-mapping-required]"));

        await CompleteCreationAsync(page);
        var saved = handler.Created?.Properties.Dataset;
        Assert.IsNotNull(saved);
        Assert.IsNull(saved.Storage);
        Assert.AreEqual(destination.Space.Uid, saved.Structured?.Destination.Uid);
        Assert.AreEqual(destination.Revision.EntitySets.Single().Uid, saved.Structured?.EntitySetUid);

        handler.Existing = true;
        page.Render(p => p.Add(c => c.Name, "inventory"));
        page.WaitForElement("[data-resource-section='queries']");
        Assert.IsNotNull(page.Find("[data-resource-section='tools']"));
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public async Task IncompleteStepsAllowNavigationButCreationReturnsToTheFirstInvalidStep(string cultureName)
    {
        using var culture = new TestCultureScope(cultureName);
        using var handler = new DatasetHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var page = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        page.WaitForElement("[data-testid=data-source-creation-wizard]");
        Assert.AreEqual("false", page.Find("[data-wizard-step=identity]").GetAttribute("data-step-complete"));
        await page.Find("form").SubmitAsync();
        Assert.AreEqual("acquisition", page.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.IsNull(handler.Created);
        await page.Find("[data-wizard-step=review]").ClickAsync();
        Assert.AreEqual("review", page.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.IsFalse(page.Find("[data-testid=data-source-save]").HasAttribute("disabled"));
        await page.Find("form").SubmitAsync();
        Assert.AreEqual("identity", page.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.IsNotNull(page.Find("[role=alert]"));
        Assert.IsNull(handler.Created);
        await page.Find("[data-testid=data-source-display-name]").ChangeAsync("Inventory");
        await page.Find("[data-testid=data-source-name]").ChangeAsync("inventory");
        Assert.AreEqual("true", page.Find("[data-wizard-step=identity]").GetAttribute("data-step-complete"));
        await page.Find("[data-wizard-step=review]").ClickAsync();
        await page.Find("form").SubmitAsync();
        Assert.AreEqual("acquisition", page.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.IsNotNull(page.Find("[role=alert]"));
        Assert.IsNull(handler.Created);
        await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        Assert.AreEqual("storage", page.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.IsNull(handler.Created);
    }

    [TestMethod]
    public async Task ReviewEditsPreserveParametersAndPinnedSelectionsWithoutCreating()
    {
        using var culture = new TestCultureScope("en-US");
        using var handler = new DatasetHandler(withParameters: true);
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var page = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(page, handler);
        await page.Find("[data-testid=dataset-parameters] [data-schema-path='$.query'] input").InputAsync("reviewed-query");
        var composition = page.FindComponent<SourceFlowCompositionEditor>().Instance;
        for (var index = 0; index < 5; index++) await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        Assert.AreEqual("review", page.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.Contains("default/inventory", page.Find("[data-testid=data-source-creation-review]").TextContent);
        Assert.Contains("reviewed-query", page.Find("[data-testid=data-source-creation-review]").TextContent);
        Assert.IsNull(handler.Created);
        await page.Find("button[aria-label='Edit acquisition']").ClickAsync();
        Assert.AreEqual("acquisition", page.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.AreEqual("reviewed-query", page.Find("[data-testid=dataset-parameters] [data-schema-path='$.query'] input").GetAttribute("value"));
        Assert.AreEqual(handler.Service.Uid.ToString(), page.Find("[data-testid=dataset-service]").GetAttribute("value"));
        Assert.AreEqual($"{handler.Operation.Uid}:{handler.Operation.Generation}:{handler.Operation.Definition.DefinitionDigest}", page.Find("[data-testid=dataset-operation]").GetAttribute("value"));
        Assert.AreSame(composition, page.FindComponent<SourceFlowCompositionEditor>().Instance);
        Assert.IsNull(handler.Created);
    }

    [TestMethod]
    [DataRow("", "default")]
    [DataRow(" Ventes.Europe ", "ventes.europe")]
    public async Task ReviewQualifiedIdentityMatchesTheNormalizedCreationNamespace(string typedNamespace, string expectedNamespace)
    {
        using var handler = new DatasetHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var page = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(page, handler);
        await page.Find("[data-testid=dataset-namespace]").ChangeAsync(typedNamespace);
        for (var index = 0; index < 5; index++) await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        Assert.Contains($"{expectedNamespace}/inventory", page.Find("[data-testid=data-source-creation-review]").TextContent);
        Assert.IsNull(handler.Created);
        await page.Find("form").SubmitAsync();
        page.WaitForAssertion(() => Assert.AreEqual(expectedNamespace, handler.Created?.Namespace));
    }

    [TestMethod]
    public async Task TheExplicitReviewCommandRetainsEditFormValidationBeforeCreating()
    {
        using var handler = new DatasetHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        DataSourceScreenTestSupport.Configure(context);
        var page = context.Render<DataSourceDatasetEditor>(p => p.Add(c => c.ScopeRef, "/instance"));
        await SelectAsync(page, handler);
        for (var index = 0; index < 5; index++) await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        var editContext = page.FindComponent<EditForm>().Instance.EditContext!;
        var validation = new ValidationMessageStore(editContext);
        validation.Add(new FieldIdentifier(page.Instance, "parameters"), "Invalid entered draft");
        await page.Find("[data-testid=data-source-save]").ClickAsync();
        Assert.IsNull(handler.Created);
        Assert.AreEqual("review", page.FindComponent<CreationWizard>().Instance.CurrentStepId);
        validation.Clear();
        await page.Find("[data-testid=data-source-save]").ClickAsync();
        page.WaitForAssertion(() => Assert.IsNotNull(handler.Created));
    }

    private static bool ConfigurationComplete(IRenderedComponent<DataSourceDatasetEditor> page) =>
        page.FindComponents<CreationWizard>().FirstOrDefault()?.Instance.Steps.All(step => step.IsComplete != false)
            ?? page.Find("form").GetAttribute("data-definition-complete") == "true";

    private static async Task CompleteCreationAsync(IRenderedComponent<DataSourceDatasetEditor> page)
    {
        for (var index = 0; index < 5 && page.FindComponent<CreationWizard>().Instance.CurrentStepId != "review"; index++)
            await page.Find("[data-testid=creation-wizard-next]").ClickAsync();
        Assert.AreEqual("review", page.FindComponent<CreationWizard>().Instance.CurrentStepId);
        Assert.IsFalse(page.Find("[data-testid=data-source-save]").HasAttribute("disabled"));
        await page.Find("form").SubmitAsync();
    }

    private static async Task SelectAsync(IRenderedComponent<DataSourceDatasetEditor> rendered, DatasetHandler handler, bool selectContentStorage = true)
    {
        rendered.WaitForElement("[data-testid='dataset-storage']");
        await rendered.Find("[data-testid=data-source-display-name]").ChangeAsync("Inventory");
        await rendered.Find("[data-testid=data-source-name]").ChangeAsync("inventory");
        if (selectContentStorage)
        {
            var storage = handler.Storage;
            await rendered.Find("[data-testid='dataset-storage']").ChangeAsync($"{storage.Uid}:{storage.Generation}:{storage.ObservedState!.BindingDigest}");
        }
        await rendered.Find("[data-testid='dataset-service']").ChangeAsync(handler.Service.Uid.ToString());
        var operation = handler.Operation;
        await rendered.Find("[data-testid='dataset-operation']").ChangeAsync($"{operation.Uid}:{operation.Generation}:{operation.Definition.DefinitionDigest}");
    }

    private static async Task<BunitContext> SetupAsync(HttpClient http)
    {
        var context = new BunitContext();
        context.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetVoidResult();
        context.JSInterop.SetupVoid("agentstrationDataSources.focusTab", _ => true).SetVoidResult();
        var module = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/collection-ui.js");
        foreach (var method in new[] { "observeCollection", "releaseCollection", "attachDisclosure", "releaseDisclosure" })
            module.SetupVoid(method, _ => true).SetVoidResult();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var state = new ConsoleContextState(new ContextProvider());
        await state.EnsureLoadedAsync(default);
        context.Services.AddSingleton(state);
        context.Services.AddSingleton<IParametersClient>(new ParametersApiClient(http));
        context.Services.AddSingleton<ISecretsClient>(new SecretsApiClient(http));
        context.Services.AddSingleton<ISchemasClient>(new SchemasApiClient(http));
        context.Services.AddSingleton<IDataSpacesClient>(new DataSpacesApiClient(http));
        context.Services.AddSingleton<IStructuredModelsClient>(new StructuredModelsApiClient(http));
        context.Services.AddSingleton<IDataMaterializationsClient>(new DataMaterializationsApiClient(http));
        context.Services.AddSingleton<IDataSourcesClient>(new DataSourcesApiClient(http));
        context.Services.AddSingleton<IStoragesClient>(new StoragesApiClient(http));
        context.Services.AddSingleton<IConnectedServicesClient>(new ConnectedServicesApiClient(http));
        context.Services.AddSingleton<IConnectedServiceOperationsClient>(new ConnectedServiceOperationsApiClient(http));
        context.Services.AddSingleton<IResourceAccessPolicyClient>(new ResourceAccessPolicyApiClient(http));
        context.Services.AddSingleton<IResourceScopeInventoryClient>(new ResourceScopeInventoryApiClient(http));
        return context;
    }

    private sealed class ArtifactNavigationContext : IConsoleNavigationContext
    {
        public string? ScopeRef => "/instance";
        public string AddToUri(string uri) => Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(uri, "context", "/instance");
    }

    private sealed class DatasetHandler : HttpMessageHandler
    {
        public DatasetHandler(bool withParameters = false)
        {
            if (withParameters) Operation = Operation with
            {
                Definition = Operation.Definition with
                {
                    Definition = JsonSerializer.SerializeToElement(new
                    {
                        isReadOnly = true,
                        queryParameters = new[] { "query" },
                        responseShape = new { type = "object" },
                        requestShape = new
                        { type = "object", properties = new { query = new { type = "string", maxLength = 2048 } }, required = new[] { "query" }, additionalProperties = false }
                    })
                }
            };
        }
        public IReadOnlyList<StorageTypeResource> StorageTypes { get; set; } = [];
        public bool HideTypeCatalogue { get; set; }
        public bool MissingAdapter { get; set; }
        public bool FailSave { get; set; }
        public string SaveFailureCode { get; set; } = "data_source_rule_invalid";
        public bool StaleType { get; set; }
        public ConnectedServiceOperationTypeResource OperationType => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = "ConnectedServiceOperationType",
            Uid = Operation.Definition.Type.TypeUid,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "fixture-operation" },
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Fixture operation",
                PreferredVersion = "1.0.0",
                Versions = [new("1.0.0", StaleType ? "other-digest" : "type-digest", JsonSerializer.SerializeToElement(new { type = "object" }),
                    ConnectedServiceOperationInteraction.RequestResponse, new("fixture.read", "1.0.0"))
                { Acquisition = MissingAdapter ? null : new(new()
                    { Flow = new("fixture-acquire", ResourceScopeRef.Instance), FlowUid = Guid.NewGuid(), Version = "1.0.0", DefinitionHash = "flow-hash", Contract = "connected-service-operation-acquisition/v1" },
                    InputSchemaProperty: "requestShape", OutputSchemaProperty: "responseShape", ReadOnlyProperty: "isReadOnly") }]
            }
        };
        public CreateDataSourceRequest? Created { get; private set; }
        public int Activations { get; private set; }
        public int Discoveries { get; private set; }
        public bool NewerOperation { get; set; }
        public bool Existing { get; set; }
        public string SavedName { get; set; } = "Inventory";
        public string ReadEtag { get; set; } = "\"fixture\"";
        public HttpStatusCode? ReadFailure { get; set; }
        public bool WithHistory { get; set; }
        public string? HistoryErrorCode { get; set; }
        public int ArtifactCount { get; set; }
        public int ContentReads { get; private set; }
        public IReadOnlyList<DataSourceAcquisitionResource> Acquisitions => Enumerable.Range(0, 4).Select(index => new DataSourceAcquisitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = "DataSourceAcquisition",
            Uid = Guid.Parse($"00000000-0000-0000-0000-{index + 1:D12}"),
            Metadata = new() { Name = $"acq-{index}" },
            ScopeRef = ResourceScopeRef.Instance,
            DataSourceScopeRef = ResourceScopeRef.Instance,
            DataSourceUid = Source.Uid,
            DataSourceName = Source.Name,
            DataSourceNamespace = Source.Namespace,
            DataSourceGeneration = 1,
            FlowRunId = $"flow-{index}",
            State = index == 3 && HistoryErrorCode is not null ? DataSourceAcquisitionState.Failed : DataSourceAcquisitionState.Succeeded,
            ErrorCode = index == 3 ? HistoryErrorCode : null,
            CorrelationId = "fixture",
            RequestHash = "fixture",
            CreatedBy = Guid.Empty,
            TenantId = Guid.Empty,
            WorkspaceId = Guid.Empty,
            CreatedAt = DateTimeOffset.Parse("2026-11-09T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture).AddHours(index),
            Content = index == 3 && HistoryErrorCode is not null ? null : new($"acq-{index}", "v1", 20, "digest", "reference"),
            Manifest = ArtifactCount == 0 ? null : new()
            {
                Artifacts = Enumerable.Range(0, ArtifactCount).Select(value => new DataSourceAcquisitionArtifact
                {
                    ArtifactId = (value + 1).ToString("D32", System.Globalization.CultureInfo.InvariantCulture),
                    Kind = DataSourceArtifactKind.Durable,
                    Disposition = DataSourceArtifactDisposition.Publishable,
                    Name = "Item " + value
                }).ToArray()
            }
        }).ToArray();
        public ConnectedServiceResource Service => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = "ConnectedService",
            Uid = Operation.Definition.Service.ServiceUid,
            ScopeRef = ResourceScopeRef.Instance,
            Generation = 1,
            Metadata = new() { Name = "fixture" },
            Definition = new() { DisplayName = "Fixture", Type = null!, Options = JsonSerializer.SerializeToElement(new { }) }
        };
        public ConnectedServiceResource OtherService { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = "ConnectedService",
            Uid = Guid.NewGuid(),
            ScopeRef = ResourceScopeRef.Instance,
            Generation = 1,
            Metadata = new() { Name = "other" },
            Definition = new() { DisplayName = "Fixture", Type = null!, Options = JsonSerializer.SerializeToElement(new { }) }
        };
        public ConnectedServiceOperationResource OtherOperation => Operation with
        {
            Uid = OtherService.Uid,
            Metadata = new() { Name = "other-operation" },
            Definition = Operation.Definition with
            {
                DisplayName = "Other operation",
                Service = new()
                { ServiceUid = OtherService.Uid, Generation = 1, Service = new(OtherService.Address, OtherService.ScopeRef!.Value) }
            }
        };
        public DataSourceResource? SourceOverride { get; set; }
        public int SourceReads { get; private set; }
        public int SourceUpdates { get; private set; }
        public string? LastUpdatePath { get; private set; }
        public string? LastUpdateEtag { get; private set; }
        public DataSourceResource Source => SourceOverride ?? new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = "DataSource",
            Uid = Service.Uid,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "inventory" },
            Generation = 1,
            Definition = Created?.Properties ?? new()
            {
                DisplayName = SavedName,
                Dataset = new(
                new(new(Storage.ScopeRef!.Value, Storage.Namespace, Storage.Kind, Storage.Name), Storage.Uid, Storage.Generation, Storage.ObservedState!.BindingDigest!),
                new(Write: true), new(new(new(Operation.ScopeRef!.Value, Operation.Namespace, Operation.Kind, Operation.Name), Operation.Uid, Operation.Generation, Operation.Definition.DefinitionDigest), JsonSerializer.SerializeToElement(new { })))
            }
        };
        public StorageResource Storage { get; set; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = "Storage",
            Uid = Guid.NewGuid(),
            Generation = 3,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "local" },
            Definition = new() { DisplayName = "Local", Type = null!, Configuration = JsonSerializer.SerializeToElement(new { }), Envelope = JsonSerializer.SerializeToElement(new { }) },
            ObservedState = new(StorageAvailability.Ready, DateTimeOffset.UtcNow, "binding", [])
        };
        public ConnectedServiceOperationResource Operation { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = "ConnectedServiceOperation",
            Uid = Guid.NewGuid(),
            Generation = 7,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "inventory" },
            Enabled = true,
            Definition = new()
            {
                DisplayName = "Inventory",
                ExternalId = "inventory",
                Type = new() { Type = new("fixture-operation", ResourceScopeRef.Instance), TypeUid = Guid.NewGuid(), Version = "1.0.0", SchemaDigest = "type-digest" },
                DefinitionDigest = "operation-digest",
                Service = new() { Service = new(new(ResourceNamespace.Default, "ConnectedService", "fixture"), ResourceScopeRef.Instance), ServiceUid = Guid.NewGuid(), Generation = 1 },
                Definition = JsonSerializer.SerializeToElement(new { requestShape = new { type = "object", additionalProperties = false }, responseShape = new { type = "object" }, isReadOnly = true }),
                Provenance = new() { Discovery = new(ResourceScopeRef.Instance, ResourceNamespace.Default, "ConnectedServiceOperationDiscovery", "discovery"), DiscoveryUid = Guid.NewGuid(), ManifestDigest = "manifest", DiscoveredAt = DateTimeOffset.UtcNow }
            },
            ObservedState = new() { Availability = ConnectedServiceOperationAvailability.Available, ObservedAt = DateTimeOffset.UtcNow }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/schemas") return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { value = Array.Empty<object>() }) };
            if (path == "/api/parameters") return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[] { new ParameterResource
                { ApiVersion = ResourceApiVersions.CoreV1, Kind = ParameterResourceKinds.Parameter, Metadata = new() { Name = "query-value" }, ScopeRef = ResourceScopeRef.Instance,
                    Definition = new() { DisplayName = "Query", ValueType = ParameterValueType.Text, Value = JsonSerializer.SerializeToElement("synthetic-parameter-value") } } })
            };
            if (path == "/api/secrets") return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[] { new SecretResponse(new SecretResource
                { ApiVersion = ResourceApiVersions.CoreV1, Kind = SecretResourceKinds.Secret, Metadata = new() { Name = "query-value" }, ScopeRef = ResourceScopeRef.Instance,
                    Definition = new() { DisplayName = "Query", Vault = new("fixture", ResourceScopeRef.Instance), Key = "query" } }, "configured", true) })
            };
            object body;
            if (request.Method == HttpMethod.Post && path == "/api/datasources")
            {
                if (FailSave)
                {
                    var failure = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                    {
                        Content = JsonContent.Create(new
                        {
                            title = "Invalid Data Source",
                            type = "https://agentstration.dev/problems/" + SaveFailureCode,
                            detail = "private-saved-value",
                            compositionErrorCode = SaveFailureCode == "data_source_composition_invalid" ? "flow_composition_function_input_incompatible" : null
                        })
                    };
                    failure.Headers.Add("X-Correlation-ID", "fixture-error-reference");
                    return failure;
                }
                Created = await request.Content!.ReadFromJsonAsync<CreateDataSourceRequest>(cancellationToken);
                body = new DataSourceResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = "DataSource",
                    Uid = Guid.NewGuid(),
                    Metadata = new() { Name = Created!.Name },
                    ScopeRef = ResourceScopeRef.Instance,
                    Generation = 1,
                    Definition = Created.Properties
                };
            }
            else if (path == "/api/connected-service-operation-types") body = HideTypeCatalogue ? Array.Empty<ConnectedServiceOperationTypeResource>() : new[] { OperationType };
            else if (path == "/api/connected-service-operations/contract")
            {
                var reference = await request.Content!.ReadFromJsonAsync<ConnectedServiceOperationRevisionReference>(cancellationToken);
                body = new ConnectedServiceOperationContract(reference!, OperationType.Definition.Versions.Single());
            }
            else if (path == "/api/connected-service-operations") body = new[] { NewerOperation ? Operation with { Generation = Operation.Generation + 1 } : Operation, OtherOperation };
            else if (path == "/api/connected-services/fixture/operations") body = new[] { NewerOperation ? Operation with { Generation = Operation.Generation + 1 } : Operation, OtherOperation };
            else if (path == "/api/connected-services/other/operations") body = new[] { OtherOperation, Operation };
            else if (path == "/api/connected-services") body = new[] { Service, OtherService };
            else if (path == "/api/datasources/inventory" && Existing)
            {
                if (request.Method == HttpMethod.Put) { SourceUpdates++; LastUpdatePath = request.RequestUri!.PathAndQuery; LastUpdateEtag = request.Headers.IfMatch.Single().ToString(); var update = await request.Content!.ReadFromJsonAsync<PutDataSourceRequest>(cancellationToken); SourceOverride = Source with { Definition = update!.Properties }; }
                else { SourceReads++; if (ReadFailure is { } status) return new(status); }
                body = Source;
            }
            else if (path.EndsWith("/operation-discoveries", StringComparison.Ordinal)) { Discoveries++; body = Array.Empty<ConnectedServiceOperationDiscoveryResource>(); }
            else if (path == "/api/storage-types") body = new { value = StorageTypes };
            else if (path == "/api/storages") body = new { value = new[] { Storage } };
            else if (path.EndsWith("/readiness", StringComparison.Ordinal)) body = new DataSourceReadiness(true, true, null, []) { CanAcquire = true };
            else if (path.EndsWith("/acquisitions", StringComparison.Ordinal)) body = WithHistory ? Acquisitions : Array.Empty<DataSourceAcquisitionResource>();
            else if (path.StartsWith("/api/datasourceacquisitions/", StringComparison.Ordinal) && path.EndsWith("/content", StringComparison.Ordinal))
            {
                ContentReads++;
                var acquisition = Acquisitions.Single(item => path.Contains($"/{item.Name}/", StringComparison.Ordinal));
                body = new StorageObjectContent(acquisition.Content!, 0, Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{{\"name\":\"{acquisition.Name}\"}}")), true);
            }
            else if (path.EndsWith("/enabled", StringComparison.Ordinal)) { Activations++; body = Operation; }
            else return new(HttpStatusCode.NotFound);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
            response.Headers.ETag = new(ReadEtag);
            return response;
        }
    }

    private sealed class ContextProvider : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new ConsoleContextSnapshot(
            Guid.NewGuid(), "Administrator", "/instance", ConsoleContextKind.Instance, Guid.NewGuid(), "instance", "Instance",
            Guid.NewGuid(), "operations", "Operations", new HashSet<string> { AuthorizationPermissions.ResourcesWrite }, [], []));
    }
}
