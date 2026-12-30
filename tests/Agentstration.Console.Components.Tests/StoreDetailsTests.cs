using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class StoreDetailsTests
{
    [TestMethod]
    [DataRow("en-US", "Some Storage resources are unavailable")]
    [DataRow("fr-FR", "Certaines ressources de stockage sont indisponibles")]
    public void CreationStillOffersHealthyStorageWhenAnotherRevisionBecomesUnavailable(string culture, string diagnostic)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new StoreApi { OtherStorageFailure = HttpStatusCode.Conflict };
        using var context = Console(api);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/stores/new?context=%2Finstance");
        var screen = context.Render<StoreDetails>();
        StringAssert.Contains(screen.Find("[role=status]").TextContent, diagnostic);
        var option = screen.FindAll("[data-testid=store-storage] option:not([value=''])").Single();
        StringAssert.Contains(option.TextContent, "PostgreSQL");
        screen.Find("[data-testid=store-display-name]").Input("Articles");
        screen.Find("[data-testid=store-storage]").Change(option.GetAttribute("value"));
        screen.Find("[data-testid=store-create-submit]").Click();
        Assert.IsNotNull(api.Created?.NewProfile);
        Assert.AreEqual(api.Storage.Uid, api.Created.NewProfile.Storage.StorageUid);
        Assert.Contains(new StoreOperationRequirement("store.ensure", "asc.store/1", "1.0.0"), api.Created.NewProfile.Operations);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Forbidden)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    public void StorageCatalogDoesNotHideAuthorizationOrServerFailures(HttpStatusCode failure)
    {
        using var api = new StoreApi { OtherStorageFailure = failure };
        using var context = Console(api);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/stores/new?context=%2Finstance");
        var screen = context.Render<StoreDetails>();
        Assert.IsNotEmpty(screen.FindAll("[role=alert]"));
        Assert.IsEmpty(screen.FindAll("[data-testid=store-storage] option:not([value=''])"));
        Assert.IsNull(api.Created);
    }

    [TestMethod]
    [DataRow("en-US", "You need write permission to provision or bind a Store.")]
    [DataRow("fr-FR", "Vous devez disposer des droits d’écriture pour provisionner ou lier un Store.")]
    public void BindingWizardExplainsReadOnlyAccessWithoutRequestingStoresOrProfiles(string culture, string explanation)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new StoreApi();
        using var context = Console(api, canWrite: false);
        var page = context.Render<StoreBindingPage>();

        Assert.IsEmpty(page.FindAll("#store-provision-form"));
        Assert.AreEqual("/stores", page.Find("a[href='/stores']").GetAttribute("href"));
        Assert.AreEqual(0, api.RequestCount);
        Assert.AreEqual(explanation, page.Find("[role=status]").TextContent.Trim());
    }

    [TestMethod]
    public void BindingPreviewDoesNotApplyAndKeepsTheReviewedSelection()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new StoreApi();
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/provision?context=%2Finstance");
        var page = context.Render<StoreBindingPage>();
        var option = page.Find("#store-binding-profile option:not([value=''])");
        page.Find("#store-binding-profile").Change(option.GetAttribute("value"));
        page.Find("#store-binding-version").Input("1.0.0");
        page.Find("#store-binding-description").Input("Articles");
        page.Find("[data-testid=creation-wizard-next]").Click();
        Assert.IsNotNull(api.BindingPreview);
        Assert.IsNull(api.AppliedBinding);
        StringAssert.Contains(page.Find("[data-step-id=review]").TextContent, "A Store will be provisioned");
        var reviewed = api.BindingPreview;
        Assert.AreEqual("article-store-v1", reviewed.Profile?.Address.Name);
        Assert.IsNull(reviewed.Existing);
        page.Find("[data-testid=creation-wizard-previous]").Click();
        page.Find("[data-testid=creation-wizard-next]").Click();
        Assert.AreEqual(reviewed.BindingUid, api.BindingPreview.BindingUid);
        page.Find("[data-testid=store-binding-apply]").Click();
        Assert.AreEqual(reviewed, api.AppliedBinding);
        Assert.AreEqual("/stores/page-1", new Uri(navigation.Uri).AbsolutePath);
    }

    [TestMethod]
    [DataRow("en-US", "This binding will use the existing Store.", "Use this Store")]
    [DataRow("fr-FR", "Cette liaison utilisera le Store existant.", "Utiliser ce Store")]
    public void BorrowPreviewPinsTheExistingOwnerAndNeverSubmitsAProfile(string culture, string message, string action)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new StoreApi();
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/bind?context=%2Finstance");
        var page = context.Render<StoreBindingPage>();
        page.Find("#store-binding-profile").Change(page.Find("#store-binding-profile option:not([value=''])").GetAttribute("value"));
        page.Find("#store-binding-version").Input("1.0.0");
        page.Find("#store-binding-description").Input("Different Store");
        page.Find("[data-testid=creation-wizard-next]").Click();
        var provision = api.BindingPreview;
        Assert.IsNotNull(provision?.Profile);
        page.Find("[data-testid=creation-wizard-previous]").Click();
        page.Find("#store-binding-source").Change("existing");
        Assert.IsEmpty(page.FindAll("#store-binding-profile, #store-binding-version, #store-binding-description"));
        var option = page.FindAll("#store-binding-existing option:not([value=''])").Single();
        StringAssert.Contains(option.TextContent, "docs/common");
        page.Find("#store-binding-existing").Change(option.GetAttribute("value"));
        page.Find("[data-testid=creation-wizard-next]").Click();
        var reviewed = api.BindingPreview;
        Assert.IsNotNull(reviewed?.Existing);
        Assert.AreNotEqual(provision.BindingUid, reviewed.BindingUid);
        Assert.AreEqual(api.CommonStore.Uid, reviewed.Existing.Uid);
        Assert.AreEqual(new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Parse("docs"),
            StoreResourceKinds.Store, "common"), reviewed.Existing.Address);
        Assert.IsNull(reviewed.Profile);
        Assert.IsNull(api.AppliedBinding);
        Assert.IsNull(api.Created);
        var review = page.Find("[data-step-id=review]").TextContent;
        StringAssert.Contains(review, message);
        StringAssert.Contains(review, "docs/common");
        StringAssert.Contains(review, "Common documentation");
        var apply = page.Find("[data-testid=store-binding-apply]");
        Assert.AreEqual(action, apply.TextContent.Trim());
        apply.Click();
        Assert.AreEqual(reviewed, api.AppliedBinding);
        Assert.IsNull(api.Created);
        Assert.AreEqual("/stores/common", new Uri(navigation.Uri).AbsolutePath);
    }

    [TestMethod]
    [DataRow(true, "unavailable")]
    [DataRow(false, "conflicts")]
    public void DeniedOrReplacedStoreCannotBeConfirmedOrImplicitlyProvisioned(bool deny, string diagnostic)
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new StoreApi { DenyBorrow = deny, ReplaceBorrowedStore = !deny };
        using var context = Console(api);
        var page = context.Render<StoreBindingPage>();
        page.Find("#store-binding-source").Change("existing");
        page.Find("#store-binding-existing").Change(api.CommonStore.Uid.ToString());
        page.Find("[data-testid=creation-wizard-next]").Click();
        StringAssert.Contains(page.Find("[role=alert]").TextContent, diagnostic);
        Assert.IsNotNull(api.BindingPreview?.Existing);
        Assert.IsNull(api.BindingPreview.Profile);
        Assert.IsEmpty(page.FindAll("[data-testid=store-binding-apply]"));
        Assert.IsNull(api.AppliedBinding);
        Assert.IsNull(api.Created);
    }

    [TestMethod]
    public async Task CheckingProducerFreshnessShowsProgressUntilTheInventoryArrives()
    {
        using var culture = new TestCultureScope("fr-FR");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = new StoreApi { Provisioned = true, ProducerReadGate = gate.Task };
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/existing?context=%2Finstance#producers");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<StoreDetails>(p => p.Add(c => c.Name, "existing"));

        var pending = screen.WaitForElement("[data-testid=producer-observe]").ClickAsync(new());
        try
        {
            screen.WaitForAssertion(() =>
            {
                Assert.AreEqual(1, api.ProducerReads);
                Assert.Contains("Vérification de la fraîcheur", screen.Find("[data-testid=store-producers] .state-panel").TextContent);
                Assert.IsTrue(screen.Find("[data-testid=producer-observe]").HasAttribute("disabled"));
                Assert.IsTrue(screen.Find("[data-testid=producer-add]").HasAttribute("disabled"));
            });
        }
        finally { gate.SetResult(); }
        await pending;
        Assert.IsEmpty(screen.FindAll("[data-testid=store-producers] .spinner"));
        Assert.IsFalse(screen.Find("[data-testid=producer-observe]").HasAttribute("disabled"));
        Assert.IsFalse(screen.Find("[data-testid=producer-add]").HasAttribute("disabled"));
        Assert.AreEqual("2", screen.Find("[data-testid=store-producers] h2 .producer-count").TextContent);
        Assert.HasCount(2, screen.FindAll("[data-testid=store-producer-row]"));
        Assert.AreEqual(0, api.RefreshCalls);
    }

    [TestMethod]
    public async Task StoreWithoutProducersCompletesTheCheckAndAllowsAnotherObservation()
    {
        using var culture = new TestCultureScope("fr-FR");
        using var api = new StoreApi { EmptyInventory = true };
        using var context = Console(api);
        var panel = RenderProducers(context, api);
        await panel.Find("[data-testid=producer-observe]").ClickAsync(new());
        Assert.IsEmpty(panel.FindAll(".spinner, [data-testid=store-producer-row]"));
        Assert.Contains("Aucun producteur lié", panel.Find(".producer-status").TextContent);
        Assert.IsFalse(panel.Find("[data-testid=producer-observe]").HasAttribute("disabled"));
        await panel.Find("[data-testid=producer-observe]").ClickAsync(new());
        Assert.AreEqual(2, api.ProducerReads);
        Assert.AreEqual(0, api.RefreshCalls);
    }

    [TestMethod]
    public void ProducerRefreshUpdatesOnlyTheSelectedFeedEvidence()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new StoreApi();
        using var context = Console(api);
        var panel = RenderProducers(context, api);
        panel.Find("[data-testid=producer-observe]").Click();
        Assert.Contains("Stale", panel.Markup);
        Assert.Contains("Refresh failed", panel.Markup);
        panel.Find("[data-testid=producer-refresh]").Click();
        Assert.AreEqual(api.ProducerUid, api.RefreshedProducer);
        Assert.Contains("Up to date", panel.Markup);
        Assert.Contains("Refresh failed", panel.Markup);
    }

    [TestMethod]
    [DataRow("en-US", "timed out", "Up to date", false)]
    [DataRow("fr-FR", "délai de réponse", "À jour", true)]
    public async Task TimedOutRefreshObservesThePendingPublicationWithoutSubmittingItAgain(string culture, string diagnostic, string fresh,
        bool observationTimesOut)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new StoreApi { TimeoutRefresh = true, TimeoutObservation = observationTimesOut };
        using var context = Console(api);
        var panel = RenderProducers(context, api);
        await panel.Find("button").ClickAsync(new());
        await panel.Find("[data-testid=producer-refresh]").ClickAsync(new());
        StringAssert.Contains(panel.Find("[role=alert]").TextContent, diagnostic);
        Assert.AreEqual(2, api.ProducerReads);
        Assert.IsEmpty(panel.FindAll("[data-testid=producer-refresh]"));
        Assert.IsFalse(panel.Find("button").HasAttribute("disabled"));

        await panel.Find("button").ClickAsync(new());
        StringAssert.Contains(panel.Find("[data-testid=store-producer-row]").TextContent, fresh);
        Assert.IsEmpty(panel.FindAll("[role=alert]"));
        Assert.AreEqual(1, api.RefreshCalls);
        Assert.AreEqual(3, api.ProducerReads);
    }

    [TestMethod]
    [DataRow("en-US", "Freshness not checked", "No date set")]
    [DataRow("fr-FR", "Fraîcheur non vérifiée", "Aucune date définie")]
    public void ProvisionedStoreSeparatesLifecycleAndProducerChecks(string locale, string uncheckedLabel, string noDate)
    {
        using var culture = new TestCultureScope(locale);
        using var api = new StoreApi { Provisioned = true };
        using var context = Console(api, canWrite: false);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/existing?context=%2Finstance#lifecycle");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<StoreDetails>(p => p.Add(c => c.Name, "existing"));

        screen.WaitForElement("[data-testid=store-inspect]");
        Assert.AreEqual(0, api.RetirementChecks);
        Assert.AreEqual(0, api.ProducerReads);
        Assert.Contains(uncheckedLabel, screen.Find("[data-testid=store-producers-summary]").TextContent);
        Assert.IsNotNull(screen.Find(".resource-overview a[href$='#lifecycle']"));
        Assert.IsNotNull(screen.Find(".resource-overview a[href$='#producers']"));
        screen.Find("[data-testid=store-inspect]").Click();
        Assert.AreEqual(1, api.RetirementChecks);
        Assert.Contains(noDate, screen.Find("[data-testid=store-retirement] table").TextContent);
        Assert.IsEmpty(screen.FindAll("[data-testid=store-retirement] .button-danger"));

        DataSourceScreenTestSupport.Select(screen, "producers");
        Assert.Contains("database-import", screen.Find("[data-resource-section=producers] use").GetAttribute("href")!);
        Assert.IsEmpty(screen.FindAll("[data-testid=producer-add]"));
        screen.Find("[data-testid=producer-observe]").Click();
        Assert.HasCount(2, screen.FindAll("[data-testid=store-producer-row]"));
        Assert.IsEmpty(screen.FindAll("[data-testid=producer-edit], [data-testid=producer-refresh]"));
        DataSourceScreenTestSupport.Select(screen, "overview");
        Assert.DoesNotContain(uncheckedLabel, screen.Find("[data-testid=store-producers-summary]").TextContent);
        Assert.AreEqual(1, api.ProducerReads);
    }

    [TestMethod]
    public void BindingDrawerDiscardsNewDraftPreservesConflictAndSavesTheSelectedBinding()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new StoreApi { Provisioned = true, Conflict = true };
        using var context = Console(api);
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/dialog.js");
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/existing?context=%2Finstance#producers");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<StoreDetails>(p => p.Add(c => c.Name, "existing"));

        screen.WaitForElement("[data-testid=producer-add]").Click();
        Assert.AreEqual("60", screen.Find("dialog [data-testid=producer-age]").GetAttribute("value"));
        screen.Find("[data-testid=producer-age]").Change("30");
        screen.Find("[data-testid=producer-cancel]").Click();
        Assert.IsEmpty(screen.FindAll("dialog"));
        Assert.AreEqual(0, api.BindingWrites);
        screen.Find("[data-testid=producer-observe]").Click();
        screen.FindAll("[data-testid=producer-edit]").First().Click();
        Assert.AreEqual("10", screen.Find("dialog [data-testid=producer-age]").GetAttribute("value"));
        Assert.HasCount(2, screen.FindAll("[data-testid=store-producer-row]"));
        screen.Find("[data-testid=producer-fallback]").Change("5");
        Assert.IsTrue(screen.Find("[data-testid=producer-save]").HasAttribute("disabled"));
        screen.Find("[data-testid=producer-fallback]").Change("20");
        screen.Find("[data-testid=producer-save]").Click();
        Assert.AreEqual(1, api.BindingWrites);
        Assert.IsNotNull(screen.Find("dialog [role=alert]"));
        Assert.AreEqual("20", screen.Find("[data-testid=producer-fallback]").GetAttribute("value"));
        api.Conflict = false;
        screen.Find("[data-testid=producer-save]").Click();
        Assert.AreEqual(2, api.BindingWrites);
        Assert.AreEqual(api.ProducerUid, api.EditedBinding);
        Assert.AreEqual(TimeSpan.FromMinutes(20), api.LastPolicy?.MaximumFallbackAge);
        Assert.IsEmpty(screen.FindAll("dialog"));
        Assert.AreEqual(2, api.ProducerReads);
    }

    private static IRenderedComponent<StoreProducersPanel> RenderProducers(BunitContext context, StoreApi api)
    {
        var target = new StoreResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreResourceKinds.Store,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "existing" },
            Definition = new("Store", new(new(ResourceScopeRef.Instance, ResourceNamespace.Default,
                StorageResourceKinds.Storage, "backend"), api.Storage.Uid, 1, "digest"))
        };
        return context.Render<StoreProducersPanel>(parameters => parameters
            .Add(value => value.Store, new ResourceSnapshot<StoreResource>(target, "\"1\"")).Add(value => value.CanRefresh, true));
    }

    [TestMethod]
    public void CreatesWithSharedIdentityAndOpensTheSavedOverview()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new StoreApi();
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/new?context=%2Finstance");
        var screen = context.Render<StoreDetails>();

        Assert.IsNotNull(screen.Find("form#store-create-form"));
        screen.Find("[data-testid='store-display-name']").Input("RSS Articles");
        Assert.AreEqual("rss-articles", screen.Find("[data-testid='store-name']").GetAttribute("value"));
        var storage = screen.Find("[data-testid='store-storage'] option:not([value=''])");
        screen.Find("[data-testid='store-storage']").Change(storage.GetAttribute("value"));
        screen.Find("[data-testid='store-create-submit']").Click();

        Assert.IsNotNull(api.Created);
        Assert.AreEqual("RSS Articles", api.Created.DisplayName);
        Assert.AreEqual(ResourceScopeRef.Instance, api.Created.ScopeRef);
        Assert.AreEqual(api.Storage.Uid, api.Created.NewProfile!.Storage.StorageUid);
        Assert.AreEqual("/stores/rss-articles?namespace=default&scopeRef=%2Finstance&context=%2Finstance",
            new Uri(navigation.Uri).PathAndQuery + new Uri(navigation.Uri).Fragment);

        SetupSections(context, navigation.Uri);
        screen.Render(parameters => parameters.Add(page => page.Name, api.Created.Name));
        screen.WaitForAssertion(() =>
        {
            Assert.AreEqual("RSS Articles", screen.Find("h1").TextContent.Trim());
            Assert.Contains("No model has been adopted", screen.Markup);
            Assert.IsEmpty(screen.FindAll("form#store-adoption-form"));
            Assert.IsNotEmpty(screen.FindAll("a[href$='#definition/identity']"));
            Assert.IsNotEmpty(screen.FindAll("a[href$='#yaml']"));
            Assert.IsEmpty(screen.FindAll(".spinner"));
        });
        screen.Render();
        Assert.AreEqual(1, api.ReadCount);
    }

    [TestMethod]
    public void DisplaysSavedModelEvenWhenTheAdoptionCatalogIsUnavailable()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new StoreApi { RejectCatalog = true };
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/existing?context=%2Finstance#model");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<StoreDetails>(parameters => parameters.Add(page => page.Name, "existing"));

        screen.WaitForAssertion(() =>
        {
            Assert.AreEqual("Existing Store", screen.Find("h1").TextContent.Trim());
            Assert.AreEqual("#definition/model", new Uri(navigation.Uri).Fragment);
            Assert.IsEmpty(screen.FindAll(".resource-readonly-notice"));
            Assert.IsNotNull(screen.Find(".panel-header [data-testid=store-open-adoption]"));
            Assert.Contains("Fixture.Article", screen.Find(".store-model-set .panel-header").TextContent);
            Assert.AreEqual("Id", screen.Find(".store-property-name").TextContent);
            Assert.AreEqual("page", screen.Find("[data-resource-section='definition/model']").GetAttribute("aria-current"));
            Assert.IsEmpty(screen.FindAll("[data-resource-section='model']"));
            Assert.Contains("publishedAt", screen.Markup);
            Assert.AreEqual(0, api.CatalogReads);
            Assert.IsEmpty(screen.FindAll("form#store-adoption-form, .required-fields-note"));
        });
        screen.Find("[data-testid='store-open-adoption']").Click();
        screen.WaitForAssertion(() =>
        {
            Assert.Contains("catalog could not be loaded", screen.Find("[role='alert']").TextContent);
            Assert.Contains("publishedAt", screen.Markup);
            Assert.IsEmpty(screen.FindAll(".spinner"));
        });
    }

    [TestMethod]
    public void LongPropertyTypesRemainAvailableForInspectionAndCopy()
    {
        using var culture = new TestCultureScope("fr-FR");
        using var api = new StoreApi();
        using var context = Console(api);
        const string type = "Fixture.ClassifiedRecord_Complex_6AC3135CBF674D57BAA441128414A8D9";
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {
              "$Version": "4.01", "$EntityContainer": "Fixture.Container",
              "Fixture": {
                "ClassifiedRecord_Complex_6AC3135CBF674D57BAA441128414A8D9": {
                  "$Kind": "ComplexType", "description": { "$Type": "Edm.String" }
                },
                "Record": { "$Kind": "EntityType", "$Key": ["Id"],
                  "Id": { "$Type": "Edm.Guid" },
                  "classification": { "$Type": "Fixture.ClassifiedRecord_Complex_6AC3135CBF674D57BAA441128414A8D9" }
                },
                "Container": { "$Kind": "EntityContainer", "Records": { "$Collection": true, "$Type": "Fixture.Record" } }
              }
            }
            """);
        var screen = context.Render<StoreModelSchema>(p => p.Add(c => c.Content, schema).Add(c => c.Dialect, "4.01"));

        Assert.AreEqual(type, screen.Find(".store-complex-type .disclosure-trigger").GetAttribute("title"));
        Assert.Contains(type, screen.Find(".store-complex-type .copy-value").GetAttribute("aria-label")!);
        Assert.IsNotNull(screen.Find(".store-property-key"));
        Assert.IsEmpty(screen.FindAll(".collection-view-switch"));
    }

    [TestMethod]
    public void OverviewLinksToTheAdoptedModelWithItsExactSchemaAndSets()
    {
        using var culture = new TestCultureScope("fr-FR");
        using var api = new StoreApi();
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/existing?context=%2Finstance");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<StoreDetails>(parameters => parameters.Add(page => page.Name, "existing"));

        screen.WaitForAssertion(() =>
        {
            Assert.Contains("Modèle actuel", screen.Markup);
            Assert.Contains("2.0.0", screen.Markup);
            Assert.Contains("default/articles", screen.Markup);
            Assert.Contains("Articles", screen.Markup);
            Assert.IsNotNull(screen.Find(".button-secondary[href$='#definition/model']"));
            Assert.IsEmpty(screen.FindAll("form#store-adoption-form, .required-fields-note"));
        });
        Assert.AreEqual(0, api.CatalogReads);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public void HistoricalSchemaCanBeInspectedWithReadOnlyPermissions(bool canWrite, bool managed)
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new StoreApi { Managed = managed };
        using var context = Console(api, canWrite);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/existing?context=%2Finstance#model");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<StoreDetails>(parameters => parameters.Add(page => page.Name, "existing"));
        screen.WaitForAssertion(() => Assert.Contains("publishedAt", screen.Markup));
        screen.Find("[data-testid='store-model-revision']").Change(api.FirstRevision.Uid.ToString());
        screen.WaitForAssertion(() =>
        {
            Assert.Contains("Edm.String", screen.Markup);
            Assert.DoesNotContain("publishedAt", screen.Markup);
            Assert.Contains("$EntityContainer", screen.Find("pre").TextContent);
            Assert.IsNotNull(screen.Find(".resource-readonly-notice"));
            Assert.IsEmpty(screen.FindAll("[data-testid='store-open-adoption']"));
        });
        Assert.AreEqual(0, api.CatalogReads);
    }

    [TestMethod]
    public void AdoptionIsExplicitAndRefreshesTheCurrentModel()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new StoreApi();
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/existing?context=%2Finstance#model");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<StoreDetails>(parameters => parameters.Add(page => page.Name, "existing"));
        screen.WaitForAssertion(() => Assert.IsEmpty(screen.FindAll("form#store-adoption-form")));

        screen.Find("[data-testid='store-open-adoption']").Click();
        screen.WaitForElement("[data-testid='store-adoption-schema']").Change(api.Schema.Uid.ToString());
        screen.WaitForAssertion(() => Assert.Contains("2026.1", screen.Find("[data-testid='store-adoption-schema-version']").TextContent));
        screen.Find("[data-testid='store-adoption-schema-version']").Change("2026.1");
        screen.Find("[data-testid='store-adoption-model-version']").Change("2.0.0");
        Assert.IsTrue(screen.Find("[data-testid='store-adopt-submit']").HasAttribute("disabled"));
        Assert.Contains("has not been adopted yet", screen.Markup);
        screen.Find("[data-testid='store-adoption-model-version']").Change("3.0.0");
        Assert.IsTrue(screen.Find("[data-testid=store-adopt-submit]").HasAttribute("disabled"));
        screen.Find("[data-testid=store-adoption-preview]").Click();
        var impact = screen.WaitForElement("[data-testid=store-adoption-impact]").TextContent;
        StringAssert.Contains(impact, "The provider accepts model version 3.0.0");
        StringAssert.Contains(impact, "Entries/rank · Default changes from 7 to 8.");
        StringAssert.Contains(impact, "Entries/note · New property");
        StringAssert.Contains(impact, "published Queries and Tools keep their versions");
        Assert.AreEqual("\"1\"", api.PreviewETag);
        var consumers = screen.WaitForElement("form#store-adoption-form .configuration-summary");
        StringAssert.Contains(consumers.TextContent, "Feed articles");
        StringAssert.Contains(consumers.TextContent, "Mapping feed-items, version 1.0.0");
        Assert.DoesNotContain("version 2.0.0", consumers.TextContent);
        Assert.DoesNotContain("Unbound feed", screen.Find("form#store-adoption-form").TextContent);
        consumers.QuerySelector("button")!.Click();
        screen.WaitForAssertion(() => StringAssert.Contains(screen.Find("form#store-adoption-form").TextContent, "top-news · 1.0.0"));
        Assert.IsNull(api.Adopted);
        screen.Find("[data-testid=store-adoption-model-version]").Change("3.0.1");
        Assert.IsEmpty(screen.FindAll("[data-testid=store-adoption-impact]"));
        Assert.IsTrue(screen.Find("[data-testid=store-adopt-submit]").HasAttribute("disabled"));
        screen.Find("[data-testid=store-adoption-model-version]").Change("3.0.0");
        screen.Find("[data-testid=store-adoption-preview]").Click();
        screen.WaitForElement("[data-testid=store-adoption-impact]");
        Assert.IsNull(api.Adopted);
        screen.Find("form#store-adoption-form").Submit();
        screen.WaitForAssertion(() =>
        {
            Assert.IsNotNull(api.Adopted);
            Assert.AreEqual(api.Previewed, api.Adopted);
            Assert.AreEqual("2026.1", api.Adopted.Model.Reference?.Version);
            Assert.AreEqual("3.0.0", api.Adopted.Version);
            Assert.AreEqual("fixture-schema-digest", api.Adopted.ExpectedSchemaHash);
            Assert.AreEqual("\"1\"", api.AdoptionETag);
            Assert.IsEmpty(screen.FindAll("form#store-adoption-form, .required-fields-note"));
            Assert.Contains("3.0.0 · Current", screen.Find("[data-testid='store-model-revision']").TextContent);
            Assert.Contains("Model version 3.0.0 adopted.", screen.Markup);
        });
    }

    [TestMethod]
    [DataRow("en-US", false, "The provider refused this model.", "Default changes from 7 to 8.", "Some dependencies could not be checked.")]
    [DataRow("fr-FR", false, "Le fournisseur a refusé ce modèle.", "La valeur par défaut passe de 7 à 8.", "Certaines dépendances n’ont pas pu être vérifiées.")]
    [DataRow("en-US", true, "This Store profile does not support model compatibility checks.", "Default changes from 7 to 8.", "Some dependencies could not be checked.")]
    [DataRow("fr-FR", true, "Le profil de ce Store ne permet pas de vérifier la compatibilité des modèles.", "La valeur par défaut passe de 7 à 8.", "Certaines dépendances n’ont pas pu être vérifiées.")]
    public void RefusedPreviewBlocksAdoptionAndRetryShowsTheLocalizedImpact(string culture, bool unavailableOperation, string refusal, string change, string unavailable)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new StoreApi { RefusePreview = true, UnavailableOperation = unavailableOperation, DenyProducerInventory = true };
        using var context = Console(api);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/stores/existing?context=%2Finstance#model");
        SetupSections(context, navigation.Uri);
        var screen = context.Render<StoreDetails>(parameters => parameters.Add(page => page.Name, "existing"));
        screen.WaitForElement("[data-testid=store-open-adoption]").Click();
        screen.WaitForElement("[data-testid=store-adoption-schema]").Change(api.Schema.Uid.ToString());
        screen.WaitForElement("[data-testid=store-adoption-schema-version] option[value='2026.1']");
        screen.Find("[data-testid=store-adoption-schema-version]").Change("2026.1");
        screen.Find("[data-testid=store-adoption-model-version]").Change("3.0.0");
        screen.Find("[data-testid=store-adoption-preview]").Click();
        screen.WaitForAssertion(() => StringAssert.Contains(screen.Find(".store-model-adoption [role=alert]").TextContent, refusal));
        var retry = screen.Find("[data-testid=store-adoption-preview]");
        Assert.AreEqual("true", retry.GetAttribute("data-preserve-preview-focus"));
        Assert.IsFalse(retry.HasAttribute("disabled"));
        Assert.AreEqual("3.0.0", screen.Find("[data-testid=store-adoption-model-version]").GetAttribute("value"));
        Assert.IsEmpty(screen.FindAll("[data-testid=store-adoption-impact]"));
        Assert.IsTrue(screen.Find("[data-testid=store-adopt-submit]").HasAttribute("disabled"));
        screen.Find("form#store-adoption-form").Submit();
        Assert.IsNull(api.Adopted);
        api.RefusePreview = false;
        screen.Find("[data-testid=store-adoption-preview]").Click();
        StringAssert.Contains(screen.WaitForElement("[data-testid=store-adoption-impact]").TextContent, $"Entries/rank · {change}");
        Assert.IsFalse(screen.Find("[data-testid=store-adopt-submit]").HasAttribute("disabled"));
        screen.WaitForAssertion(() => StringAssert.Contains(screen.Find("form#store-adoption-form").TextContent, unavailable));
        Assert.DoesNotContain("Feed articles", screen.Markup);
        Assert.IsNull(api.Adopted);
    }

    [TestMethod]
    public void RecreatedProducerAtTheSameAddressDoesNotRevealTheOriginalBinding()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new StoreApi();
        using var context = Console(api);
        var original = api.Existing();
        var binding = original.Producers.Single();
        var config = binding.Configuration;
        var store = original with
        {
            Producers = [binding with { Configuration = config with { Producer = config.Producer with { Uid = Guid.NewGuid() } } }]
        };
        var panel = context.Render<StoreAdoptionSources>(parameters => parameters.Add(page => page.Store, store));
        panel.WaitForAssertion(() => StringAssert.Contains(panel.Find("[role=status]").TextContent, "Some dependencies could not be checked."));
        Assert.DoesNotContain("Feed articles", panel.Markup);
        Assert.DoesNotContain("feed-items", panel.Markup);
        Assert.IsEmpty(panel.FindAll("button"));
    }

    [TestMethod]
    [DataRow(true, "The Query inventory is unavailable.", "top-news · 1.0.0", "Latest headlines")]
    [DataRow(false, "The Tool inventory is unavailable.", "Latest headlines", "top-news")]
    public void VisibleInventoryRemainsAvailableWhenAccessToTheOtherIsDenied(
        bool denyQueries, string denied, string visible, string hidden)
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new StoreApi { DenyQueries = denyQueries, DenyTools = !denyQueries };
        using var context = Console(api);
        var panel = context.Render<StoreAdoptionSources>(parameters => parameters.Add(page => page.Store, api.Existing()));
        panel.WaitForElement("button").Click();
        panel.WaitForAssertion(() =>
        {
            var text = panel.Find(".configuration-summary").TextContent;
            StringAssert.Contains(text, denied);
            StringAssert.Contains(text, visible);
            Assert.DoesNotContain(hidden, text);
        });
    }

    [TestMethod]
    public void ListUsesContinuationAndRetriesTheRequestedPageWithoutLosingRows()
    {
        using var culture = new TestCultureScope("en-US");
        using var api = new StoreApi();
        using var context = Console(api);
        var list = context.Render<Agentstration.Web.Components.Pages.Stores>();
        Assert.AreEqual("Store on page 1", list.Find(".resource-name-link").TextContent.Trim());
        Assert.IsEmpty(list.FindAll(".collection-page-number, input[type=search]"));
        StringAssert.Contains(list.Find(".collection-result-count").TextContent, "loaded");

        list.Find(".collection-pager button:last-child").Click();
        Assert.AreEqual("Store on page 1", list.Find(".resource-name-link").TextContent.Trim());
        list.Find("[role='alert'] button").Click();
        Assert.AreEqual("Store on page 2", list.Find(".resource-name-link").TextContent.Trim());
        CollectionAssert.AreEqual(new[] { 0, 20, 20 }, api.Offsets);
    }

    private static void SetupSections(BunitContext context, string uri)
    {
        uri = uri.Replace("#model", "#definition/model", StringComparison.Ordinal);
        var navigation = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        navigation.Setup<string>("currentLocation", _ => true).SetResult(uri);
        navigation.Setup<string>("navigate", _ => true).SetResult(uri.Contains('#') ? uri : uri + "#overview");
    }

    private static BunitContext Console(StoreApi api, bool canWrite = true)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IConsoleContextProvider>(new ContextProvider(canWrite));
        context.Services.AddSingleton<ConsoleContextState>();
        context.Services.AddSingleton(_ => new HttpClient(api, disposeHandler: false) { BaseAddress = new("http://localhost/") });
        context.Services.AddSingleton<IStoresClient, StoresApiClient>();
        context.Services.AddSingleton<IDataSourcesClient, DataSourcesApiClient>();
        context.Services.AddSingleton<IStoragesClient, StoragesApiClient>();
        context.Services.AddSingleton<ISchemasClient, SchemasApiClient>();
        return context;
    }

    private sealed class ContextProvider(bool canWrite) : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new ConsoleContextSnapshot(
            Guid.NewGuid(), "Administrator", "/instance", ConsoleContextKind.Instance, Guid.NewGuid(), "instance", "Instance",
            Guid.NewGuid(), "operations", "Operations", canWrite ? new HashSet<string> { AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.ResourcesWrite }
                : new HashSet<string> { AuthorizationPermissions.ResourcesRead }, [], []));
    }

    private sealed class StoreApi : HttpMessageHandler
    {
        private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
        public bool RejectCatalog { get; init; }
        public int RequestCount { get; private set; }
        public int ReadCount { get; private set; }
        public int CatalogReads { get; private set; }
        public AdoptStoreModelRequest? Previewed { get; private set; }
        public string? PreviewETag { get; private set; }
        public bool RefusePreview { get; set; }
        public bool UnavailableOperation { get; init; }
        public bool DenyProducerInventory { get; init; }
        public bool DenyQueries { get; init; }
        public bool DenyTools { get; init; }
        public AdoptStoreModelRequest? Adopted { get; private set; }
        public string? AdoptionETag { get; private set; }
        public StoreModelRevision FirstRevision { get; } = Revision("1.0.0", Csdl(false));
        private StoreModelRevision LatestRevision { get; } = Revision("2.0.0", Csdl(true));
        public SchemaResource Schema { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SchemaResourceKinds.Schema,
            Uid = Guid.NewGuid(),
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "articles" },
            Generation = 1,
            Definition = new() { DisplayName = "Articles", Format = SchemaFormatIds.CsdlJson, Dialect = "4.01", Content = Csdl(true) }
        };
        private readonly Guid profileUid = Guid.NewGuid();
        private readonly Guid profileVersionUid = Guid.NewGuid();
        private StoreProfileDefinitionResource Profile => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreProfileKinds.Definition,
            Uid = profileUid,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "article-store" },
            Definition = new("Articles", ResourceForPage(1).Definition.Storage, new("fixture-documents", "1.0.0", "digest"), Empty, [])
        };

        private StoreProfileVersionResource Version => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreProfileKinds.Version,
            Uid = profileVersionUid,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "article-store-v1" },
            Definition = new(ResourceScopeRef.Instance, Profile.Namespace, Profile.Kind, Profile.Name),
            DefinitionUid = profileUid,
            Version = "1.0.0",
            Digest = "fixture-digest",
            PublishedAt = DateTimeOffset.UnixEpoch,
            Snapshot = new(Profile.Definition.Storage, Profile.Definition.StoreType, Empty,
                new(new() { Type = new("postgresql"), TypeUid = Storage.Uid, Version = "1.0.0", SchemaDigest = "schema", ContractDigest = "contract" },
                    null, "schema", []), null, StoreDeletionGuarantee.None)
        };

        public bool DenyBorrow { get; init; }
        public bool ReplaceBorrowedStore { get; init; }
        public StoreResource CommonStore => ResourceForPage(1) with
        {
            Metadata = new() { Name = "common", Namespace = ResourceNamespace.Parse("docs") },
            Definition = ResourceForPage(1).Definition with
            {
                DisplayName = "Common documentation",
                ProfileVersion = StoreProfileManagementService.Reference(Version)
            },
            Status = new() { ProvisioningState = ProvisioningState.Succeeded }
        };
        public List<int> Offsets { get; } = [];
        public CreateStoreRequest? Created { get; private set; }
        public ManualStoreBindingRequest? BindingPreview { get; private set; }
        public ManualStoreBindingRequest? AppliedBinding { get; private set; }
        public Guid ProducerUid { get; } = Guid.NewGuid();
        private readonly Guid otherProducer = Guid.NewGuid();
        public Guid? RefreshedProducer { get; private set; }
        public bool TimeoutRefresh { get; init; }
        public bool TimeoutObservation { get; init; }
        public int RefreshCalls { get; private set; }
        public int ProducerReads { get; private set; }
        public Task? ProducerReadGate { get; init; }
        public bool EmptyInventory { get; init; }
        public bool Managed { get; init; }
        public bool Provisioned { get; init; }
        public bool Conflict { get; set; }
        public int BindingWrites { get; private set; }
        public int RetirementChecks { get; private set; }
        public Guid? EditedBinding { get; private set; }
        public StoreProducerFreshnessPolicy? LastPolicy { get; private set; }
        public HttpStatusCode? OtherStorageFailure { get; init; }
        public StorageResource Storage { get; } = new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            Uid = Guid.NewGuid(),
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "postgresql" },
            Generation = 1,
            Definition = new() { DisplayName = "PostgreSQL", Type = null!, Configuration = Empty, Envelope = Empty }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            if (request.RequestUri!.AbsolutePath.EndsWith("/refresh", StringComparison.Ordinal))
            {
                RefreshCalls++;
                RefreshedProducer = Guid.Parse(request.RequestUri.Segments[^2].TrimEnd('/'));
                if (TimeoutRefresh) throw new TaskCanceledException("Request timed out.", new TimeoutException());
                return Reply(ProducerState().Producers.Single(item => item.Binding.Uid == RefreshedProducer));
            }
            if (request.Method == HttpMethod.Put && request.RequestUri.AbsolutePath.StartsWith("/api/stores/existing/producers/", StringComparison.Ordinal))
            {
                BindingWrites++;
                EditedBinding = Guid.Parse(request.RequestUri.Segments[^1]);
                LastPolicy = (await request.Content!.ReadFromJsonAsync<StoreProducerBindingInput>(cancellationToken))!.Freshness;
                return Conflict ? new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { code = "store_producer_overlap" }) } : Reply(Existing());
            }
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/storages":
                    var storages = new List<StorageResource> { Storage };
                    if (OtherStorageFailure is not null)
                        storages.Add(Storage with { Metadata = new() { Name = "other" }, Uid = Guid.NewGuid() });
                    return Reply(new { value = storages });
                case "/api/store-profiles":
                    return Reply(new { value = new[] { Profile } });
                case "/api/store-profiles/article-store/versions/1.0.0":
                    return Reply(Version);
                case "/api/stores/bindings/preview":
                    BindingPreview = await request.Content!.ReadFromJsonAsync<ManualStoreBindingRequest>(cancellationToken);
                    if (BindingPreview?.Existing is { } borrowed)
                    {
                        if (DenyBorrow) return new(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { title = "store_borrow_unavailable" }) };
                        return Reply(new StoreBindingPreview(borrowed.Address, ReplaceBorrowedStore ? Guid.NewGuid() : CommonStore.Uid,
                            true, CommonStore.Definition.ProfileVersion!));
                    }
                    var target = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default, StoreResourceKinds.Store, "page-1");
                    return Reply(new StoreBindingPreview(target, null, false, StoreProfileManagementService.Reference(Version)));
                case "/api/stores/bindings":
                    AppliedBinding = await request.Content!.ReadFromJsonAsync<ManualStoreBindingRequest>(cancellationToken);
                    if (AppliedBinding?.Existing is not null) return Reply(CommonStore);
                    return Reply(ResourceForPage(1) with { Status = new() { ProvisioningState = ProvisioningState.Succeeded } });
                case "/api/store-profiles/compatible-types":
                    var backend = await request.Content!.ReadFromJsonAsync<StorageRevisionReference>(cancellationToken);
                    if (backend!.Storage.Name == "other" && OtherStorageFailure is { } failure)
                        return new(failure) { Content = JsonContent.Create(new { title = "storage_revision_stale" }) };
                    return Reply(new StoreProfileTypeOption[] { new(new("fixture-documents", "1.0.0", "digest"), "Documents", Empty,
                        [new("store.ensure", "asc.store/1", "1.0.0")]) });
                case "/api/schemas":
                    CatalogReads++;
                    return RejectCatalog ? new(HttpStatusCode.ServiceUnavailable) : Reply(new { value = new[] { Schema } });
                case "/api/schemas/articles/versions":
                    return Reply(new
                    {
                        value = new[] { new SchemaVersionResource
                    {
                        ApiVersion = ResourceApiVersions.CoreV1, Kind = SchemaResourceKinds.SchemaVersion, Uid = Guid.NewGuid(),
                        ScopeRef = ResourceScopeRef.Instance, Metadata = new() { Name = "articles-2026" },
                        SchemaUid = Schema.Uid, SchemaName = Schema.Name, SchemaNamespace = ResourceNamespace.Default,
                        SchemaGeneration = Schema.Generation, Version = "2026.1", Format = SchemaFormatIds.CsdlJson,
                        Dialect = "4.01", Content = Csdl(true), DefinitionHash = "fixture-schema-digest", PublishedAt = DateTimeOffset.UnixEpoch
                    } }
                    });
                case "/api/stores" when request.Method == HttpMethod.Get:
                    var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                    if (query["take"] == "100") return Reply(new { value = new[] { ResourceForPage(1), CommonStore } });
                    var offset = int.Parse(query["skip"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
                    Offsets.Add(offset);
                    if (Offsets.Count == 2) return new(HttpStatusCode.ServiceUnavailable);
                    var item = ResourceForPage(offset == 0 ? 1 : 2);
                    return Reply(new { value = new[] { item }, nextLink = offset == 0 ? "/api/stores?skip=20&take=20" : null });
                case "/api/stores":
                    Created = await request.Content!.ReadFromJsonAsync<CreateStoreRequest>(cancellationToken);
                    return Reply(Resource(Created!));
                case "/api/stores/rss-articles":
                    ReadCount++;
                    return Reply(Resource(Created!));
                case "/api/stores/existing":
                    return Reply(Existing());
                case "/api/stores/existing/retirement":
                    Assert.AreEqual(HttpMethod.Get, request.Method);
                    RetirementChecks++;
                    return Reply(new StoreRetirementPreview("blocked", StoreDeletionGuarantee.None, 2, null, false, "referenced"));
                case "/api/stores/existing/producers":
                    ProducerReads++;
                    if (ProducerReadGate is { } gate) await gate.WaitAsync(cancellationToken);
                    if (TimeoutObservation && ProducerReads == 2)
                        return new(HttpStatusCode.GatewayTimeout) { Content = JsonContent.Create(new { title = "Timeout" }) };
                    return Reply(EmptyInventory ? new StoreProducerInventory(StoreProducerFreshness.Unknown, []) : ProducerState());
                case "/api/stores/existing/producer-candidates":
                    if (DenyProducerInventory)
                        return new(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { code = "store_access_denied" }) };
                    return Reply(new StoreProducerCandidate[] {
                        new(BoundProducer with { Generation = 2 }, "Feed articles", new(),
                            PinnedMapping with { Version = "2.0.0", Fingerprint = "other" }),
                        new(new(new(ResourceScopeRef.Instance, ResourceNamespace.Default,
                            DataSourceResourceKinds.DataSource, "other"), otherProducer, 1), "Unbound feed", new(), null) });
                case "/api/datasourcequeries":
                case "/api/datasourcequeries/tools":
                    var selector = QueryHelpers.ParseQuery(request.RequestUri.Query);
                    Assert.AreEqual(ProducerUid.ToString(), selector["sourceUid"].ToString());
                    Assert.AreEqual(ResourceScopeRef.Instance.Value, selector["scopeRef"].ToString());
                    bool tools = request.RequestUri.AbsolutePath.EndsWith("/tools", StringComparison.Ordinal);
                    if (tools ? DenyTools : DenyQueries)
                        return new(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { code = "forbidden" }) };
                    return tools
                        ? Reply(new DataSourceQueryToolPublication[] { new(new("top-news", ResourceScopeRef.Instance, ResourceNamespace.Default),
                            Guid.NewGuid(), "news-query", "1.0.0", "1.0.0", null) })
                        : Reply(new DataSourceQueryResource[] { new()
                        {
                            ApiVersion = ResourceApiVersions.CoreV1, Kind = DataSourceResourceKinds.DataSourceQuery,
                            ScopeRef = ResourceScopeRef.Instance, Metadata = new() { Name = "news-query" },
                            Definition = new()
                            {
                                DisplayName = "Latest headlines", Query = Empty, Selection = new()
                                {
                                    Source = new("feed", ResourceScopeRef.Instance, ResourceNamespace.Default),
                                    SourceUid = ProducerUid, AcquisitionScope = ResourceScopeRef.Instance,
                                    Contract = new(new StorageQueryProfilePin("odata/4.01", "1.0", "odata-options+json", "model"))
                                }
                            }
                        } });
                case "/api/stores/existing/adopt/preview":
                    PreviewETag = request.Headers.IfMatch.Single().Tag;
                    Previewed = await request.Content!.ReadFromJsonAsync<AdoptStoreModelRequest>(cancellationToken);
                    if (RefusePreview && UnavailableOperation)
                        return new(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { code = "store_operation_unavailable" }) };
                    if (RefusePreview)
                        return new(HttpStatusCode.UnprocessableEntity) { Content = JsonContent.Create(new { code = "store_provider_model_incompatible" }) };
                    return Reply(new StoreModelAdoptionPreview("2.0.0", Previewed!.Version, Previewed.ExpectedSchemaHash!,
                        [new("Entries", "rank", false, "7", "8"), new("Entries", "note", true)], 1, 1, 1));
                case "/api/stores/existing/adopt":
                    AdoptionETag = request.Headers.IfMatch.Single().Tag;
                    Adopted = await request.Content!.ReadFromJsonAsync<AdoptStoreModelRequest>(cancellationToken);
                    var current = Existing();
                    return Reply(current with { ModelRevisions = [.. current.ModelRevisions, Revision(Adopted!.Version, Csdl(true))] });
                default: return new(HttpStatusCode.NotFound);
            }
        }

        private StoreProducerInventory ProducerState()
        {
            var reference = new StoreProducerReference(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "DataSource", "feed"),
                ProducerUid, 1);
            var binding = new StoreProducerBindingInput(reference, new(), new(TimeSpan.FromMinutes(10), true));
            return new(StoreProducerFreshness.Failed,
            [
                new(new(ProducerUid, binding), RefreshedProducer is null ? StoreProducerFreshness.Stale
                    : TimeoutRefresh && ProducerReads == 2 ? StoreProducerFreshness.Refreshing : StoreProducerFreshness.Fresh, false),
                new(new(otherProducer, binding with { Freshness = binding.Freshness with { RefreshOnDemand = false } }),
                    StoreProducerFreshness.Failed, false)
            ]);
        }

        private StoreProducerReference BoundProducer => new(new(ResourceScopeRef.Instance, ResourceNamespace.Default,
            DataSourceResourceKinds.DataSource, "feed"), ProducerUid, 1);

        private DataMaterializationReference PinnedMapping { get; } = new(new(ResourceScopeRef.Instance, ResourceNamespace.Default,
            DataMaterializationKinds.DataMaterialization, "feed-items"), Guid.NewGuid(), "1.0.0", "mapping");

        public StoreResource Existing() => Resource(new("existing", "Existing Store", ResourceScopeRef.Instance)) with
        {
            Governance = Managed ? ResourceGovernance.Core("fixture") : ResourceGovernance.User,
            Provisioning = Provisioned ? new("fixture", true) : null,
            ModelRevisions = [FirstRevision, LatestRevision],
            Producers = [new(Guid.NewGuid(), new(BoundProducer, new(LatestRevision.EntitySets.Single().Uid),
                new(TimeSpan.FromMinutes(10), false), PinnedMapping))]
        };

        private static StoreModelRevision Revision(string version, JsonElement schema) => new(Guid.NewGuid(), version,
            new("/model", SchemaFormatIds.CsdlJson, "4.01", schema, "fixture-schema-digest",
                new() { Name = "articles", Namespace = ResourceNamespace.Default, ScopeRef = ResourceScopeRef.Instance, Version = version }),
            [new(Guid.NewGuid(), "Articles")], DateTimeOffset.UnixEpoch);

        private static JsonElement Csdl(bool withDate) => JsonSerializer.Deserialize<JsonElement>($$"""
            {
              "$Version": "4.01", "$EntityContainer": "Fixture.Container",
              "Fixture": {
                "Article": { "$Kind": "EntityType", "$Key": ["Id"],
                  "Id": { "$Type": "Edm.Guid" }, "title": { "$Type": "Edm.String" }
                  {{(withDate ? """, "publishedAt": { "$Type": "Edm.DateTimeOffset", "$Nullable": true }""" : "")}}
                },
                "Container": { "$Kind": "EntityContainer", "Articles": { "$Collection": true, "$Type": "Fixture.Article" } }
              }
            }
            """);

        private StoreResource ResourceForPage(int page) => Resource(new($"page-{page}", $"Store on page {page}", ResourceScopeRef.Instance));

        private StoreResource Resource(CreateStoreRequest request) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreResourceKinds.Store,
            Uid = new("02825fe6-fa15-40c1-bc1a-79560c58054a"),
            ScopeRef = request.ScopeRef,
            Metadata = new() { Name = request.Name, Namespace = request.Namespace ?? ResourceNamespace.Default },
            Generation = 1,
            Definition = new(request.DisplayName, request.NewProfile?.Storage ?? new(new(ResourceScopeRef.Instance, Storage.Namespace,
                Storage.Kind, Storage.Name), Storage.Uid, Storage.Generation, "digest"), request.Description)
        };

        private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(value),
            Headers = { ETag = new("\"1\"") }
        };
    }
}
