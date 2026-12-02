using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class ResourceRelatedAccessPanelTests
{
    [TestMethod]
    [DataRow("all", "en-US")]
    [DataRow("tenant", "fr-FR")]
    [DataRow("workspace", "en-US")]
    public void ParentDraftImmediatelyPreviewsFeaturesAndUsesOneStandardSaveBar(string target, string culture)
    {
        using var cultureScope = new TestCultureScope(culture);
        var fixture = new Fixture { Combined = true, ParentAllowed = false, Partial = true };
        using var context = Context(fixture);
        var page = RenderCombined(context, fixture);
        if (target == "all") page.Find("[data-testid=resource-access-all-descendants] input").Change(true);
        else
        {
            page.Find("[data-testid=resource-access-targeted-toggle]").Click();
            page.Find("[data-testid=resource-access-open-add]").Click();
            page.Find("[data-testid=resource-access-target]").Change((target == "tenant" ? fixture.Tenant : fixture.Workspace).Value);
            if (target == "tenant") page.Find(".access-add input[role=switch]").Change(true);
        }
        page.WaitForAssertion(() => StringAssert.Contains(page.Find($".related-access-row[data-scope-ref='{fixture.Workspace.Value}']").TextContent, "2/3"));
        Assert.IsNull(fixture.SavedParent);
        Assert.IsEmpty(fixture.DraftSaves);
        Assert.AreEqual(0, fixture.ParentPuts);
        Assert.HasCount(1, page.FindAll(".unsaved-changes-bar"));
        Assert.DoesNotContain("<>", page.Markup);
        Assert.DoesNotContain("</>", page.Markup);
        Assert.IsEmpty(page.FindAll(".access-draft-actions, .related-draft-actions"));
        Assert.IsTrue(page.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!());
        page.Find("[data-testid=resource-access-save]").Click();
        page.WaitForAssertion(() => Assert.HasCount(1, fixture.DraftSaves));
        Assert.IsNotNull(fixture.DraftSaves.Single().ParentPolicy);
        Assert.IsTrue(fixture.DraftSaves.Single().GrantParentAccessToMembers);
        Assert.AreEqual(0, fixture.ParentPuts, "One atomic command saves parent and features together.");
        page.WaitForAssertion(() => Assert.IsEmpty(page.FindAll(".unsaved-changes-bar")));
    }

    [TestMethod]
    public async Task ParentGrantDuringInitialRelatedPreviewReplaysTheLatestDraft()
    {
        var fixture = new Fixture { Combined = true, ParentAllowed = false, HoldFirstPreview = true };
        using var context = Context(fixture);
        var page = RenderCombined(context, fixture);
        page.WaitForAssertion(() => Assert.IsNotNull(fixture.FirstPreviewResult));
        page.Find("[data-testid=resource-access-all-descendants] input").Change(true);
        await page.InvokeAsync(() => fixture.FirstPreview.SetResult(fixture.FirstPreviewResult!));
        page.WaitForAssertion(() => StringAssert.Contains(page.Find($".related-access-row[data-scope-ref='{fixture.Workspace.Value}']").TextContent, "3/3"));
        page.WaitForAssertion(() => Assert.IsFalse(page.Find("[data-testid=resource-access-save]").HasAttribute("disabled")));
        Assert.IsNull(fixture.SavedParent);
        Assert.IsEmpty(fixture.DraftSaves);
    }

    [TestMethod]
    public void DiscardRestoresBothPanelsAndConflictKeepsTheWholeDraft()
    {
        var fixture = new Fixture { Combined = true, ParentAllowed = false };
        using var context = Context(fixture);
        var page = RenderCombined(context, fixture);
        page.Find("[data-testid=resource-access-all-descendants] input").Change(true);
        page.WaitForAssertion(() => StringAssert.Contains(page.Find($".related-access-row[data-scope-ref='{fixture.Workspace.Value}']").TextContent, "3/3"));
        page.Find("[data-testid=resource-access-discard]").Click();
        page.WaitForAssertion(() => Assert.IsEmpty(page.FindAll(".unsaved-changes-bar")));
        Assert.IsFalse(page.Find("[data-testid=resource-access-all-descendants] input").HasAttribute("checked"));
        Assert.IsNull(fixture.SavedParent);
        page.Find("[data-testid=resource-access-all-descendants] input").Change(true);
        fixture.ThrowOnWrite = fixture.FailPreviewAfterWrite = true;
        page.Find("[data-testid=resource-access-save]").Click();
        page.WaitForAssertion(() => Assert.HasCount(1, fixture.DraftSaves));
        Assert.IsNull(fixture.SavedParent);
        Assert.HasCount(1, page.FindAll(".unsaved-changes-bar"));
        Assert.IsTrue(page.Find("[data-testid=resource-access-save]").HasAttribute("disabled"));
        Assert.HasCount(1, page.FindAll("[data-testid=resource-related-review]"));
    }

    private static IRenderedComponent<ConsoleResourceDetailsTemplate> RenderCombined(BunitContext context, Fixture fixture)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("http://localhost/extensions/fixture-root#access");
        var resource = new Agentstration.Extensions.Contracts.ExtensionRegistrationResource
        {
            Uid = fixture.ParentUid, ApiVersion = ResourceApiVersions.CoreV1, Kind = "ExtensionRegistration",
            ScopeRef = ResourceScopeRef.Instance, Metadata = new() { Name = "fixture-root" },
            Definition = new() { DisplayName = "Fixture", Endpoint = new Uri("http://localhost:1") }
        };
        return context.Render<ConsoleResourceDetailsTemplate>(p => p.Add(c => c.Resource, resource)
            .Add(c => c.OverviewConfiguration, "<p>Saved configuration</p>").Add(c => c.Yaml, "kind: ExtensionRegistration")
            .Add(c => c.ResourceIdentity, "shared-access").Add(c => c.Name, "Fixture").Add(c => c.ResourceType, "Extension")
            .Add(c => c.DefinitionContent, _ => builder => builder.AddContent(0, "Definition"))
            .Add(c => c.RelatedAccessContent, builder =>
            {
                builder.OpenComponent<Agentstration.Web.Components.Pages.ResourceRelatedAccessPanel>(0);
                builder.AddAttribute(1, "ParentUid", fixture.ParentUid); builder.CloseComponent();
            }));
    }
}
