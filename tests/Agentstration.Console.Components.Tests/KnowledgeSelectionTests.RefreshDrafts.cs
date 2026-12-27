using System.Net;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSelectionTests
{
    private const string UnitDescription = "[data-testid=knowledge-unit-description]";
    private const string RefreshDefinition = "[data-testid=knowledge-refresh]";
    private const string RefreshWarning = ".form-alert-warning[role=status]";

    [TestMethod]
    public async Task ChangingMajorStateBlocksOverlappingDefinitionRefresh()
    {
        using var api = new KnowledgeApi { WithRelease = true, MajorRelease = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        await page.Find("[data-testid=knowledge-major-toggle]").ClickAsync(new());
        var change = page.Find("[data-testid=knowledge-major-confirm]").ClickAsync(new());
        try
        {
            page.WaitForAssertion(() => Assert.IsTrue(page.Find(RefreshDefinition).HasAttribute("disabled")));
            Assert.AreEqual(1, api.AlphaReads);
        }
        finally
        {
            api.MajorRelease.TrySetResult();
        }
        await change;
        Assert.IsFalse(page.Find(RefreshDefinition).HasAttribute("disabled"));
        Assert.HasCount(1, api.Writes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RefreshAndRetryRetainTheDefinitionDraftAndItsEditContext(bool transientFailure)
    {
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var page = RenderConfiguration(context, api);
        var editContext = page.FindComponent<ResourceDefinitionForm>().Instance.EditContext;
        await page.Find(UnitDescription).InputAsync(new() { Value = "Edited unit" });
        if (transientFailure)
        {
            api.AlphaResponse = Task.FromResult(Failure(HttpStatusCode.ServiceUnavailable));
            await page.Find(RefreshDefinition).ClickAsync(new());
            AssertDefinitionDraft(page);
            api.AlphaResponse = null;
            await page.Find("[data-testid=knowledge-retry]").ClickAsync(new());
        }
        else
        {
            await page.Find(RefreshDefinition).ClickAsync(new());
        }

        Assert.AreEqual(transientFailure ? 3 : 2, api.AlphaReads);
        Assert.IsEmpty(page.FindAll(".resource-refresh-error, " + RefreshWarning));
        Assert.AreSame(editContext, page.FindComponent<ResourceDefinitionForm>().Instance.EditContext);
        AssertDefinitionDraft(page);
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    [DataRow("en-US", "A newer version is available")]
    [DataRow("fr-FR", "Une version plus récente est disponible")]
    public async Task RefreshPreservesTheOriginalETagThroughConflictUntilExplicitDiscard(string culture, string warning)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new KnowledgeApi { AlphaWriteFailure = HttpStatusCode.PreconditionFailed };
        using var context = Console(api);
        var page = RenderConfiguration(context, api);
        await page.Find(UnitDescription).InputAsync(new() { Value = "Edited unit" });
        api.AlphaResponse = Task.FromResult(NewerAlpha(api));
        await page.Find(RefreshDefinition).ClickAsync(new());

        AssertDefinitionDraft(page);
        StringAssert.Contains(page.Find(RefreshWarning).TextContent, warning);
        Assert.IsEmpty(api.Writes);
        await page.Find("#knowledge-definition-form").SubmitAsync(new());
        Assert.AreEqual(("/api/knowledge/alpha", "\"alpha\""), api.Writes.Single());
        AssertDefinitionDraft(page);

        await page.Find(".unsaved-changes-bar button[type=button]").ClickAsync(new());
        Assert.AreEqual("Server unit", page.Find(UnitDescription).GetAttribute("value"));
        Assert.IsEmpty(page.FindAll(".unsaved-changes-bar, " + RefreshWarning));
        Assert.IsFalse(page.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!());
        Assert.HasCount(1, api.Writes);
        Assert.AreEqual(2, api.AlphaReads);
        api.AlphaWriteFailure = null;
        await page.Find(UnitDescription).InputAsync(new() { Value = "After discard" });
        await page.Find("#knowledge-definition-form").SubmitAsync(new());
        Assert.HasCount(2, api.Writes);
        Assert.AreEqual(("/api/knowledge/alpha", "\"alpha-v2\""), api.Writes.Last());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OnlyACleanFormAdoptsTheResponseWhenRefreshCompletes(bool editDuringRefresh)
    {
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var page = RenderConfiguration(context, api);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.AlphaResponse = response.Task;
        var refresh = page.Find(RefreshDefinition).ClickAsync(new());
        try
        {
            page.WaitForAssertion(() => Assert.IsNotNull(page.Find(".resource-refresh-status")));
            if (editDuringRefresh)
            {
                Assert.IsFalse(page.Find(UnitDescription).HasAttribute("disabled"));
                await page.Find(UnitDescription).InputAsync(new() { Value = "Edited unit" });
            }
        }
        finally { response.SetResult(NewerAlpha(api)); }
        await refresh;

        Assert.IsEmpty(api.Writes);
        Assert.AreEqual(2, api.AlphaReads);
        if (editDuringRefresh) AssertDefinitionDraft(page);
        else
        {
            Assert.AreEqual("Server unit", page.Find(UnitDescription).GetAttribute("value"));
            Assert.IsFalse(page.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!());
            Assert.IsEmpty(page.FindAll(".unsaved-changes-bar, " + RefreshWarning));
        }
    }

    [TestMethod]
    public async Task RefreshKeepsAnUncommittedInvalidOperationAndItsValidation()
    {
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var page = RenderConfiguration(context, api);
        await page.Find("[data-testid=knowledge-unit-operations]").ChangeAsync("custom");
        const string operation = "[data-testid=knowledge-unit-custom-operation]";
        await page.Find(operation).InputAsync(new() { Value = "unfinished@" });
        await page.Find(RefreshDefinition).ClickAsync(new());

        Assert.AreEqual("unfinished@", page.Find(operation).GetAttribute("value"));
        Assert.IsNotNull(page.Find("[data-testid=knowledge-operation-validation]"));
        Assert.IsTrue(page.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!());
        await page.Find("#knowledge-definition-form").SubmitAsync(new());
        Assert.IsEmpty(api.Writes);

        await page.Find(operation).InputAsync(new() { Value = "valid" });
        Assert.IsEmpty(page.FindAll("[data-testid=knowledge-operation-validation]"));
        await page.Find("#knowledge-definition-form").SubmitAsync(new());
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    [DataRow(ResourceOriginKind.Pack)]
    [DataRow(ResourceOriginKind.Extension)]
    public async Task ManagedRefreshLocksTheDefinitionButStillAllowsALocalBinding(ResourceOriginKind origin)
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var page = RenderConfiguration(context, api);
        await page.Find(UnitDescription).InputAsync(new() { Value = "Edited unit" });
        AssertDefinitionDraft(page);
        var managed = origin == ResourceOriginKind.Pack
            ? ResourceGovernance.Pack("fixture", "fixture/knowledge", "1.0.0")
            : ResourceGovernance.Extension("fixture", "fixture.knowledge", "1.0.0");
        api.AlphaResponse = Task.FromResult(Reply(api.Alpha with { Governance = managed }, "managed"));
        await page.Find(RefreshDefinition).ClickAsync(new());

        Assert.AreEqual("Unit", page.Find(UnitDescription).GetAttribute("value"));
        Assert.IsTrue(page.Find(UnitDescription).HasAttribute("disabled"));
        Assert.IsTrue(page.Find("#knowledge-definition-form > fieldset").HasAttribute("disabled"));
        Assert.IsEmpty(page.FindAll(".unsaved-changes-bar, " + RefreshWarning));
        Assert.IsFalse(page.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!());
        await page.Find("#knowledge-definition-form").SubmitAsync(new());

        var navigation = page.FindComponent<ResourceNavigation>().Instance;
        await page.InvokeAsync(() => navigation.ObserveLocation(
            page.Find("[data-resource-section=versions]").GetAttribute("href")!));
        Assert.IsEmpty(page.FindAll("[data-testid=knowledge-publication-version]"));
        await BindingAction(page, "Add binding").ClickAsync(new());
        var editor = BindingEditor(page);
        Assert.IsNull(editor.Instance.Existing);
        Assert.IsTrue(editor.Instance.CanEdit);
        Assert.AreEqual(api.Publication.Uid, editor.Instance.Publication.Uid);
        await editor.Find("input[type=text]").InputAsync("local-copy");
        Assert.IsTrue(HasUnsavedBinding(page));
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Forbidden)]
    [DataRow(HttpStatusCode.Unauthorized)]
    [DataRow(HttpStatusCode.NotFound)]
    [DataRow(HttpStatusCode.OK)]
    public async Task RefreshClearsTheDraftOnLossOfAccessOrIdentityEvenWithoutAUidInTheRoute(HttpStatusCode status)
    {
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var page = RenderConfiguration(context, api, pinUid: false);
        await page.Find(UnitDescription).InputAsync(new() { Value = "Private draft" });
        api.AlphaResponse = Task.FromResult(status == HttpStatusCode.OK
            ? Reply(api.Alpha with { Uid = Guid.NewGuid() }, "replacement")
            : Failure(status));
        await page.Find(RefreshDefinition).ClickAsync(new());

        Assert.IsEmpty(page.FindAll("#knowledge-definition-form, .unsaved-changes-bar"));
        Assert.DoesNotContain("Private draft", page.Markup);
        Assert.IsFalse(page.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!());
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Forbidden)]
    [DataRow(HttpStatusCode.NotFound)]
    public async Task DeniedSaveAlsoClearsTheRefreshedResourceAndDraft(HttpStatusCode status)
    {
        using var api = new KnowledgeApi { AlphaWriteFailure = status };
        using var context = Console(api);
        var page = RenderConfiguration(context, api);
        await page.Find(UnitDescription).InputAsync(new() { Value = "Edited unit" });
        api.AlphaResponse = Task.FromResult(NewerAlpha(api));
        await page.Find(RefreshDefinition).ClickAsync(new());
        await page.Find("#knowledge-definition-form").SubmitAsync(new());

        Assert.HasCount(1, api.Writes);
        Assert.IsEmpty(page.FindAll("#knowledge-definition-form, .unsaved-changes-bar, " + RefreshWarning));
        Assert.IsFalse(page.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!());
    }

    private static IRenderedComponent<KnowledgeDefinitionDetails> RenderConfiguration(
        BunitContext context, KnowledgeApi api, bool pinUid = true)
    {
        var query = pinUid ? $"?uid={api.Alpha.Uid:D}" : "";
        context.Services.GetRequiredService<NavigationManager>()
            .NavigateTo($"/knowledge/definitions/{api.Alpha.Name}{query}#definition/configuration");
        return context.Render<KnowledgeDefinitionDetails>(parameters => parameters.Add(c => c.Name, api.Alpha.Name));
    }

    private static void AssertDefinitionDraft(IRenderedComponent<KnowledgeDefinitionDetails> page)
    {
        Assert.AreEqual("Edited unit", page.Find(UnitDescription).GetAttribute("value"));
        Assert.AreEqual("definition/configuration", page.FindComponent<ResourceNavigation>().Instance.CurrentPath);
        Assert.HasCount(1, page.FindAll(".unsaved-changes-bar"));
        Assert.IsTrue(page.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!());
    }

    private static HttpResponseMessage NewerAlpha(KnowledgeApi api) => Reply(api.Alpha with
    {
        Generation = 2,
        Definition = api.Alpha.Definition with { Units = [api.Alpha.Definition.Units.Single() with { Description = "Server unit" }] }
    }, "alpha-v2");
}
