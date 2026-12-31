using System.Net;
using System.Net.Http.Json;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSelectionTests
{
    private const string BindingDiscard = "[data-testid=knowledge-binding-discard]";
    private const string BindingRow = "[data-testid=knowledge-binding-edit]";
    private const string VersionSelect = "[data-testid=knowledge-version-select]";
    private const string OfferPath = "definition/tool-offer";
    private const string EditOffer = "[data-testid=knowledge-edit-offer]";

    [TestMethod]
    [DataRow("en-US", true, false)]
    [DataRow("fr-FR", true, false)]
    [DataRow("en-US", false, false)]
    [DataRow("fr-FR", false, false)]
    [DataRow("en-US", true, true)]
    [DataRow("fr-FR", true, true)]
    [DataRow("en-US", false, true)]
    [DataRow("fr-FR", false, true)]
    public async Task ClosingABindingOrSwitchingVersionsRequiresExplicitDiscard(string culture, bool create, bool switchVersion)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new KnowledgeApi { WithSecondVersion = true };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        var french = culture == "fr-FR";
        var open = create ? BindingAction(page, french ? "Ajouter une liaison" : "Add binding") : page.Find(BindingRow);
        await open.ClickAsync(new());
        Assert.IsFalse(HasUnsavedBinding(page));
        if (create)
            await BindingEditor(page).Find("input[type=text]").InputAsync("new-local");
        else
            await BindingEditor(page).Find("select").ChangeAsync(nameof(InitiatorIsolationMode.PerInitiatorIdentity));

        Task Transition() => switchVersion
            ? page.Find(VersionSelect).ChangeAsync(api.SecondVersionUid.ToString())
            : (create ? BindingAction(page, french ? "Fermer les détails" : "Close details", "button:not([aria-expanded])")
            : page.Find(BindingRow)).ClickAsync(new());

        Assert.IsTrue(HasUnsavedBinding(page));
        Assert.IsEmpty(page.FindAll(".unsaved-changes-bar"));
        await Transition();
        Assert.AreEqual(french ? "Abandonner les modifications ?" : "Discard unsaved changes?", page.Find($"{BindingDiscard} h2").TextContent);
        Assert.AreEqual(french ? "Abandonner" : "Discard", page.Find($"{BindingDiscard} .button-danger").TextContent);
        await page.Find($"{BindingDiscard} .button-secondary").ClickAsync(new());
        Assert.IsEmpty(page.FindAll(BindingDiscard));
        Assert.IsTrue(HasUnsavedBinding(page));
        var retained = BindingEditor(page);
        Assert.AreEqual(api.Publication.Uid, retained.Instance.Publication.Uid);
        if (create)
            Assert.AreEqual("new-local", retained.Find("input[type=text]").GetAttribute("value"));
        else
        {
            Assert.AreEqual(api.VisibleBinding.Uid, retained.Instance.Existing!.Uid);
            Assert.AreEqual(InitiatorIsolationMode.PerInitiatorIdentity, Isolation(page));
        }

        await Transition();
        await page.Find($"{BindingDiscard} .button-danger").ClickAsync(new());
        Assert.IsEmpty(page.FindAll(BindingDiscard));
        Assert.IsEmpty(page.FindComponents<KnowledgeLocalBindings>());
        Assert.IsFalse(HasUnsavedBinding(page));
        Assert.AreEqual(switchVersion ? api.SecondVersionUid : api.Publication.Uid,
            page.FindComponent<KnowledgeVersionsPanel>().Instance.SelectedVersion);
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    [DataRow("en-US", "Add binding")]
    [DataRow("fr-FR", "Ajouter une liaison")]
    public async Task ChangingTheRelationsPublicationConfirmsOnlyTheBindingDraft(string culture, string addBinding)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new KnowledgeApi { WithSecondVersion = true };
        using var context = Console(api);
        context.Services.AddSingleton<IConsoleNavigationContext>(new KnowledgeNavigation());
        context.ComponentFactories.AddStub<ConsoleResourceRelations>();
        var page = RenderVersions(context, api);
        DataSourceScreenTestSupport.Select(page, "definition/identity");
        await page.Find("[data-testid=knowledge-display-name]").InputAsync("Uncommitted definition");
        DataSourceScreenTestSupport.Select(page, "versions");
        await BindingAction(page, addBinding).ClickAsync();
        await BindingEditor(page).Find("input[type=text]").InputAsync("pending-local-binding");
        DataSourceScreenTestSupport.Select(page, "relations");

        const string discard = "[data-testid=knowledge-relationship-discard]";
        string? Root() => page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.SelectedRelationshipRoot;
        Task ChooseOtherVersion() => page.FindAll(".relationship-version-option")
            .Single(option => option.TextContent.Trim() == "2.0.0").ClickAsync();

        Assert.AreEqual(SystemGraphIds.Definition(api.Publication.Uid), Root());
        await ChooseOtherVersion();
        Assert.IsNull(page.Find(discard).Closest("[hidden]"));
        Assert.AreEqual(SystemGraphIds.Definition(api.Publication.Uid), Root());
        await page.Find($"{discard} .button-secondary").ClickAsync();
        Assert.IsEmpty(page.FindAll(discard));
        DataSourceScreenTestSupport.Select(page, "versions");
        Assert.AreEqual("pending-local-binding", BindingEditor(page).Find("input[type=text]").GetAttribute("value"));
        DataSourceScreenTestSupport.Select(page, "relations");

        await ChooseOtherVersion();
        await page.Find($"{discard} .button-danger").ClickAsync();
        Assert.AreEqual(SystemGraphIds.Definition(api.SecondVersionUid), Root());
        Assert.IsEmpty(page.FindComponents<KnowledgeLocalBindings>());
        Assert.IsFalse(page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.HasAdditionalDraft);
        DataSourceScreenTestSupport.Select(page, "definition/identity");
        Assert.AreEqual("Uncommitted definition", page.Find("[data-testid=knowledge-display-name]").GetAttribute("value"));
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable, true)]
    [DataRow(HttpStatusCode.Forbidden, false)]
    [DataRow(HttpStatusCode.NotFound, false)]
    public async Task PublicationRefreshKeepsDraftOnlyWhileItsVersionRemainsAvailable(HttpStatusCode response, bool retain)
    {
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var page = RenderVersions(context, api);
        await page.Find(BindingRow).ClickAsync();
        await BindingEditor(page).Find("select").ChangeAsync(nameof(InitiatorIsolationMode.PerInitiatorRun));
        api.VersionsFailure = response;

        await page.Find(RefreshDefinition).ClickAsync();

        var template = page.FindComponent<ConsoleResourceDetailsTemplate>().Instance;
        Assert.AreEqual(retain, template.HasAdditionalDraft);
        Assert.AreEqual(retain ? SystemGraphIds.Definition(api.Publication.Uid) : null, template.SelectedRelationshipRoot);
        if (retain) Assert.AreEqual(InitiatorIsolationMode.PerInitiatorRun, Isolation(page));
        else Assert.IsEmpty(page.FindComponents<KnowledgeLocalBindings>());
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    public async Task RetryingAfterDefinitionAccessLossRestoresTheRequestedPublication()
    {
        using var api = new KnowledgeApi { WithSecondVersion = true };
        using var context = Console(api);
        context.Services.AddSingleton<IConsoleNavigationContext>(new KnowledgeNavigation());
        context.ComponentFactories.AddStub<ConsoleResourceRelations>();
        context.Services.GetRequiredService<NavigationManager>()
            .NavigateTo($"/knowledge/definitions/{api.Alpha.Name}?uid={api.Alpha.Uid:D}&version=2.0.0#relations");
        var page = context.Render<KnowledgeDefinitionDetails>(parameters => parameters.Add(c => c.Name, api.Alpha.Name));
        string? Root() => page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.SelectedRelationshipRoot;
        Assert.AreEqual(SystemGraphIds.Definition(api.SecondVersionUid), Root());

        api.AlphaResponse = Task.FromResult(Failure(HttpStatusCode.Forbidden));
        await page.Find(RefreshDefinition).ClickAsync();
        Assert.IsNull(Root());
        Assert.IsEmpty(page.FindAll("[data-testid=knowledge-relationship-version]"));

        api.AlphaResponse = null;
        await page.InvokeAsync(() => page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.OnRetry.InvokeAsync());
        Assert.AreEqual(SystemGraphIds.Definition(api.SecondVersionUid), Root());
        Assert.IsEmpty(api.Writes);
    }

    private sealed class KnowledgeNavigation : IConsoleNavigationContext
    {
        public string ScopeRef => ResourceScopeRef.Instance.Value;
        public string AddToUri(string uri) => uri;
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Forbidden, "resource-scope-access-denied", false)]
    [DataRow(HttpStatusCode.NotFound, "knowledge_binding_unavailable", false)]
    [DataRow(HttpStatusCode.Forbidden, "knowledge_target_denied", true)]
    [DataRow(HttpStatusCode.Forbidden, "knowledge_version_unavailable", true)]
    [DataRow(HttpStatusCode.Forbidden, "store_profile_version_unavailable", true)]
    [DataRow(HttpStatusCode.NotFound, "store_profile_not_found", true)]
    [DataRow(HttpStatusCode.Conflict, "resource-version-conflict", true)]
    public async Task BindingWriteFailureRetainsOnlyCorrectableDrafts(HttpStatusCode status, string code, bool retain)
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi
        {
            BindingWriteFailure = KnowledgeFailure(status, code)
        };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        await page.Find(BindingRow).ClickAsync(new());
        await BindingEditor(page).Find("select").ChangeAsync(nameof(InitiatorIsolationMode.PerInitiatorRun));
        await BindingAction(page, "Save binding").ClickAsync(new());

        Assert.IsNotEmpty(BindingEditor(page).FindAll("[role=alert]"));
        Assert.AreEqual(retain, HasUnsavedBinding(page));
        Assert.AreEqual(retain ? InitiatorIsolationMode.PerInitiatorRun : InitiatorIsolationMode.None, Isolation(page));
        Assert.AreEqual(!retain, BindingAction(page, "Save binding").HasAttribute("disabled"));
        Assert.HasCount(1, api.Writes);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Forbidden, "store_profile_version_unavailable")]
    [DataRow(HttpStatusCode.NotFound, "store_profile_not_found")]
    public async Task StoreProfileLookupFailureRetainsBindingDraftWithoutWriting(HttpStatusCode status, string code)
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi
        {
            ProfileVersionFailure = new(status)
            {
                Content = JsonContent.Create(new { code, status = (int)status, detail = "Store profile unavailable." })
            }
        };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        await page.Find(BindingRow).ClickAsync(new());
        await BindingEditor(page).FindComponent<ClearableSelect<Guid?>>().Find("select").ChangeAsync(api.Profile.Uid.ToString());
        await BindingEditor(page).Find("input[type=text]").InputAsync("2.1.0");
        Assert.IsTrue(HasUnsavedBinding(page));
        await BindingAction(page, "Save binding").ClickAsync(new());

        Assert.AreEqual("/api/store-profiles/articles/versions/2.1.0?scopeRef=%2Finstance&resourceNamespace=default", api.ProfileVersionRequest);
        Assert.IsEmpty(api.Writes);
        var editor = BindingEditor(page);
        Assert.IsNotEmpty(editor.FindAll("[role=alert]"));
        Assert.AreEqual<Guid?>(api.Profile.Uid, editor.FindComponent<ClearableSelect<Guid?>>().Instance.Value);
        Assert.AreEqual("2.1.0", editor.Find("input[type=text]").GetAttribute("value"));
        Assert.IsFalse(BindingAction(page, "Save binding").HasAttribute("disabled"));
        Assert.IsTrue(HasUnsavedBinding(page));
    }

    private static HttpResponseMessage KnowledgeFailure(HttpStatusCode status, string code) => new(status)
    {
        Content = JsonContent.Create(new { title = "Request failed", type = $"https://agentstration.dev/problems/{code}" })
    };

    [TestMethod]
    public async Task MajorUnavailableRetainsIndependentBindingDraft()
    {
        using var api = new KnowledgeApi
        {
            WithRelease = true,
            MajorFailure = KnowledgeFailure(HttpStatusCode.Forbidden, "knowledge_version_unavailable")
        };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        await page.Find(BindingRow).ClickAsync(new());
        await BindingEditor(page).Find("select").ChangeAsync(nameof(InitiatorIsolationMode.PerInitiatorRun));
        await page.Find("[data-testid=knowledge-major-toggle]").ClickAsync(new());
        await page.Find("[data-testid=knowledge-major-confirm]").ClickAsync(new());

        Assert.AreEqual(InitiatorIsolationMode.PerInitiatorRun, Isolation(page));
        Assert.IsTrue(HasUnsavedBinding(page));
        Assert.HasCount(1, api.Writes);
    }

    [TestMethod]
    public async Task RemovedBindingInvalidatesOfferAndPreventsRepublishingIt()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi
        {
            WithOfferOperations = true,
            BindingWriteFailure = KnowledgeFailure(HttpStatusCode.NotFound, "knowledge_binding_unavailable")
        };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        DataSourceScreenTestSupport.Select(page, OfferPath);
        await page.Find(EditOffer).ClickAsync();
        await page.Find("input[value=published_query]").InputAsync("local_query");
        Assert.IsTrue(HasUnsavedBinding(page));
        await BindingAction(page, "Publish Tool offer").ClickAsync(new());

        Assert.IsFalse(HasUnsavedBinding(page));
        Assert.IsEmpty(page.FindAll("input[value=local_query]"));
        Assert.DoesNotContain("Publish Tool offer", BindingEditor(page).Markup);
        Assert.IsNotEmpty(BindingEditor(page).FindAll("[role=alert]"));
        Assert.HasCount(1, api.Writes);
    }

    [TestMethod]
    public async Task BindingDraftSurvivesRefreshSectionChangesAndConflictUntilSavedWithItsOwnETag()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi { BindingWriteFailure = Failure(HttpStatusCode.PreconditionFailed) };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        await page.Find(BindingRow).ClickAsync(new());
        await BindingEditor(page).Find("select").ChangeAsync(nameof(InitiatorIsolationMode.PerInitiatorRun));
        var navigation = page.FindComponent<ResourceNavigation>().Instance;
        Task Visit(string path) => page.InvokeAsync(() => navigation.ObserveLocation(
            page.Find($"[data-resource-section='{path}']").GetAttribute("href")!));
        await Visit("overview");
        Assert.AreEqual("overview", navigation.CurrentPath);
        Assert.IsTrue(HasUnsavedBinding(page));
        api.AlphaResponse = Task.FromResult(NewerAlpha(api));
        await page.Find(RefreshDefinition).ClickAsync(new());
        await Visit("versions");
        Assert.AreEqual("versions", navigation.CurrentPath);
        Assert.AreEqual(InitiatorIsolationMode.PerInitiatorRun, Isolation(page));
        Assert.IsEmpty(api.Writes);

        await BindingAction(page, "Save binding").ClickAsync(new());
        Assert.IsNotEmpty(BindingEditor(page).FindAll("[role=alert]"));
        Assert.AreEqual(("/api/knowledge-bindings/local", "\"binding\""), api.Writes.Single());
        Assert.IsNull(api.SavedBinding);
        Assert.AreEqual(InitiatorIsolationMode.PerInitiatorRun, Isolation(page));
        Assert.IsTrue(HasUnsavedBinding(page));

        api.BindingWriteFailure = null;
        await BindingAction(page, "Save binding").ClickAsync(new());
        Assert.HasCount(2, api.Writes);
        Assert.AreEqual(api.Writes[0], api.Writes[1]);
        Assert.IsNotNull(api.SavedBinding);
        Assert.AreEqual(InitiatorIsolationMode.PerInitiatorRun, api.SavedBinding.Policy.Isolation);
        Assert.AreEqual(api.Version, api.SavedBinding.Version);
        Assert.IsFalse(HasUnsavedBinding(page));
        await page.Find(BindingRow).ClickAsync(new());
        Assert.IsEmpty(page.FindAll(BindingDiscard));
        Assert.IsEmpty(page.FindComponents<KnowledgeLocalBindings>());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SwitchingSectionsRetainsBindingDraftAndItsPublication(bool create)
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var page = RenderVersions(context, api);
        await (create ? BindingAction(page, "Add binding") : page.Find(BindingRow)).ClickAsync(new());
        if (create) await BindingEditor(page).Find("input[type=text]").InputAsync("new-local");
        await BindingEditor(page).Find("select").ChangeAsync(nameof(InitiatorIsolationMode.PerInitiatorIdentity));

        foreach (var section in new[] { "overview", "definition/configuration" })
        {
            DataSourceScreenTestSupport.Select(page, section);
            DataSourceScreenTestSupport.Select(page, "versions");
            Assert.IsTrue(HasUnsavedBinding(page));
            Assert.AreEqual(api.Publication.Uid, BindingEditor(page).Instance.Publication.Uid);
            Assert.AreEqual(InitiatorIsolationMode.PerInitiatorIdentity, Isolation(page));
            if (create) Assert.AreEqual("new-local", BindingEditor(page).Find("input[type=text]").GetAttribute("value"));
            else Assert.AreEqual(api.VisibleBinding.Uid, BindingEditor(page).Instance.Existing!.Uid);
        }
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    public async Task EditedToolOfferIsProtectedWhenSwitchingFromAnExistingBindingToANewOne()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi { WithOfferOperations = true };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        DataSourceScreenTestSupport.Select(page, OfferPath);
        Assert.IsFalse(HasUnsavedBinding(page));
        await page.Find(EditOffer).ClickAsync();
        await page.Find("input[value=published_query]").InputAsync("local_query");
        await page.Find("[data-testid=knowledge-tool-description]").InputAsync("Edited description");
        const string include = "input[role=switch][aria-label^='Include in offer · ']";
        await page.FindAll(include)[1].ChangeAsync(true);
        Assert.IsTrue(HasUnsavedBinding(page));
        DataSourceScreenTestSupport.Select(page, "versions");
        Assert.Contains("alpha_published_query", page.Find("[data-testid=knowledge-published-offer]").TextContent);
        Assert.DoesNotContain("alpha_local_query", page.Markup);
        await BindingAction(page, "Add binding").ClickAsync(new());
        await page.Find($"{BindingDiscard} .button-secondary").ClickAsync(new());
        DataSourceScreenTestSupport.Select(page, OfferPath);
        await page.Find(EditOffer).ClickAsync();
        Assert.IsNotNull(page.Find("input[value=local_query]"));
        Assert.Contains("Edited description", page.Find("[data-testid=knowledge-tool-description]").GetAttribute("value")!);
        Assert.IsTrue(page.FindAll(include)[1].HasAttribute("checked"));
        Assert.IsTrue(HasUnsavedBinding(page));
        await page.Find("[data-testid=knowledge-offer-discard]").ClickAsync(new());
        Assert.IsFalse(HasUnsavedBinding(page));
        Assert.IsFalse(page.FindAll(include)[1].HasAttribute("checked"));
        await page.FindAll(include)[1].ChangeAsync(true);
        Assert.IsTrue(HasUnsavedBinding(page));
        DataSourceScreenTestSupport.Select(page, "versions");
        await BindingAction(page, "Add binding").ClickAsync(new());
        await page.Find($"{BindingDiscard} .button-danger").ClickAsync(new());
        Assert.IsNull(BindingEditor(page).Instance.Existing);
        Assert.IsFalse(HasUnsavedBinding(page));
        Assert.IsEmpty(page.FindAll(include));
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    [DataRow(ResourceOriginKind.Pack)]
    [DataRow(ResourceOriginKind.Extension)]
    public async Task ManagedBindingIsReadOnlyAndDoesNotBlockANewLocalDraft(ResourceOriginKind origin)
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi
        {
            BindingGovernance = origin == ResourceOriginKind.Pack
                ? ResourceGovernance.Pack("installation", "publisher/example", "1.0.0")
                : ResourceGovernance.Extension("installation", "example.extension", "1.0.0")
        };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        await page.Find(BindingRow).ClickAsync(new());
        var editor = BindingEditor(page);
        Assert.IsTrue(editor.Find("select").HasAttribute("disabled"));
        Assert.IsEmpty(editor.FindAll("select:not([disabled]), button.button-primary"));
        Assert.IsFalse(HasUnsavedBinding(page));

        await BindingAction(page, "Add binding").ClickAsync(new());
        Assert.IsEmpty(page.FindAll(BindingDiscard));
        Assert.IsNull(BindingEditor(page).Instance.Existing);
        await BindingEditor(page).Find("input[type=text]").InputAsync("user-owned");
        Assert.IsTrue(HasUnsavedBinding(page));
        Assert.IsEmpty(api.Writes);
    }

    private static IRenderedComponent<KnowledgeDefinitionDetails> RenderVersions(BunitContext context, KnowledgeApi api)
    {
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/dialog.js").Mode = JSRuntimeMode.Loose;
        context.Services.GetRequiredService<NavigationManager>()
            .NavigateTo($"/knowledge/definitions/{api.Alpha.Name}?uid={api.Alpha.Uid:D}#versions");
        return context.Render<KnowledgeDefinitionDetails>(parameters => parameters.Add(c => c.Name, api.Alpha.Name));
    }

    private static IElement BindingAction(IRenderedComponent<KnowledgeDefinitionDetails> page, string label, string selector = "button") =>
        page.FindAll(selector).Single(button => button.TextContent.Trim() == label);

    private static IRenderedComponent<KnowledgeLocalBindings> BindingEditor(IRenderedComponent<KnowledgeDefinitionDetails> page) =>
        page.FindComponent<KnowledgeLocalBindings>();

    private static bool HasUnsavedBinding(IRenderedComponent<KnowledgeDefinitionDetails> page) =>
        page.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!();

    private static InitiatorIsolationMode Isolation(IRenderedComponent<KnowledgeDefinitionDetails> page) =>
        BindingEditor(page).FindComponent<ClearableSelect<InitiatorIsolationMode>>().Instance.Value;
}
