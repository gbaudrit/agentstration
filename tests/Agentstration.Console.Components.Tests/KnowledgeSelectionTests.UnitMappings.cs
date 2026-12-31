using Agentstration.Resources;
using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSelectionTests
{
    [TestMethod]
    [DataRow("en-US", "Delete unit", "Units and bindings", "Knowledge units")]
    [DataRow("fr-FR", "Supprimer l’unité", "Unités et liaisons", "Unités de connaissance")]
    public async Task RemovingOnlyTheSelectedUnitClosesItsEditorAndDiscardRestoresTheDraft(string culture, string remove, string heading, string column)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new KnowledgeApi();
        using var context = Console(api);
        var page = RenderConfiguration(context, api);
        Assert.DoesNotContain("InitializeDefaultDrives", page.Markup);
        Assert.AreEqual(heading, page.Find(".knowledge-mappings h2").TextContent.Trim());
        Assert.AreEqual(column, page.Find(".knowledge-labels strong").TextContent.Trim());
        const string delete = "[data-testid=knowledge-delete-unit]";
        Assert.IsTrue(page.Find(delete).HasAttribute("disabled"));
        Assert.AreEqual(remove + " alpha", page.Find(delete).GetAttribute("aria-label"));
        Assert.IsEmpty(page.FindAll(VersionSelect));
        var longText = string.Concat(Enumerable.Repeat("Long description of a knowledge unit. ", 25));
        await page.Find(UnitDescription).InputAsync(longText);
        await page.Find("[data-testid=knowledge-add-unit]").ClickAsync();
        await page.Find("[data-testid=knowledge-unit-key]").InputAsync("beta");
        await page.Find("[data-testid=knowledge-add-unit]").ClickAsync();
        await page.Find("[data-testid=knowledge-unit-key]").InputAsync("gamma");
        const string open = ".knowledge-unit-card button[data-testid=knowledge-edit-unit]";
        Assert.AreEqual("false", page.Find(open).GetAttribute("aria-expanded"));
        await page.Find(open).ClickAsync();
        Assert.AreEqual("true", page.Find(open).GetAttribute("aria-expanded"));
        Assert.HasCount(1, page.FindAll(".knowledge-unit-card button[aria-expanded=true]"));
        await page.FindAll(delete)[1].ClickAsync();
        Assert.HasCount(2, page.FindAll(delete));
        Assert.AreEqual(longText, page.Find(UnitDescription).GetAttribute("value"));
        Assert.AreEqual(remove + " gamma", page.FindAll(delete)[1].GetAttribute("aria-label"));
        await page.Find(delete).ClickAsync();
        Assert.IsEmpty(page.FindAll(UnitDescription));
        Assert.IsTrue(page.Find(delete).HasAttribute("disabled"));
        await page.Find(".unsaved-changes-bar .button-secondary").ClickAsync();
        Assert.AreEqual("Unit", page.Find(UnitDescription).GetAttribute("value"));
        Assert.AreEqual(remove + " alpha", page.Find(delete).GetAttribute("aria-label"));
        Assert.IsEmpty(api.Writes);
    }

    [TestMethod]
    [DataRow("en-US", "Tool name", "Qualified Tool name")]
    [DataRow("fr-FR", "Nom du Tool", "Nom qualifié du Tool")]
    public async Task OfferEditsAreValidatedAndPublishedTogetherOutsideTheEditor(string culture, string name, string qualified)
    {
        using var locale = new TestCultureScope(culture);
        using var api = new KnowledgeApi { WithOfferOperations = true };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        DataSourceScreenTestSupport.Select(page, OfferPath);
        const string toolName = "[data-testid=knowledge-tool-name]";
        const string publish = "[data-testid=knowledge-offer-publish]";
        Assert.Contains(qualified, page.Find(".knowledge-labels").TextContent);
        await page.Find(EditOffer).ClickAsync();
        Assert.Contains(name, page.Find(toolName).Closest("section")!.TextContent);
        Assert.Contains(qualified, page.Find(toolName).Closest("section")!.TextContent);
        await page.Find(toolName).InputAsync("custom");
        var qualifiedField = page.Find("[data-testid=knowledge-qualified-tool-name]");
        Assert.IsTrue(qualifiedField.HasAttribute("readonly"));
        Assert.AreEqual("alpha_custom", qualifiedField.GetAttribute("value"));
        await page.FindAll(EditOffer)[1].ClickAsync();
        await page.Find("[data-testid=knowledge-include-tool]").ChangeAsync(true);
        await page.Find(toolName).InputAsync("custom");
        Assert.IsTrue(page.Find(publish).HasAttribute("disabled"));
        Assert.IsNotEmpty(page.FindAll("[role=alert]"));
        await page.Find(toolName).InputAsync("memory");
        await page.Find("[data-testid=knowledge-close-offer]").ClickAsync();
        Assert.IsEmpty(page.FindAll(toolName));
        Assert.IsEmpty(api.Writes);
        Assert.HasCount(1, page.FindAll(publish));
        await page.Find(publish).ClickAsync();
        Assert.HasCount(1, api.Writes);
        CollectionAssert.AreEqual(new[] { "custom", "memory" }, api.Review!.Operations.Select(value => value.Name).ToArray());
        DataSourceScreenTestSupport.Select(page, "versions");
        var recap = page.Find("[data-testid=knowledge-published-offer]").TextContent;
        Assert.HasCount(2, page.FindAll(".knowledge-published-tool"));
        Assert.HasCount(1, page.FindAll("[data-testid=knowledge-published-offer] .status-success"));
        Assert.Contains("alpha_custom", recap);
        Assert.Contains("alpha_memory", recap);
        Assert.IsEmpty(page.FindAll(publish));
    }

    [TestMethod]
    public async Task ManagedOfferRetainsReadOnlyDetailsAndCannotBePublished()
    {
        using var api = new KnowledgeApi
        {
            WithOfferOperations = true,
            BindingGovernance = ResourceGovernance.Pack("fixture", "fixture/knowledge", "1.0.0")
        };
        using var context = Console(api);
        var page = RenderVersions(context, api);
        DataSourceScreenTestSupport.Select(page, OfferPath);
        await page.Find(EditOffer).ClickAsync();
        Assert.IsTrue(page.Find("[data-testid=knowledge-tool-name]").HasAttribute("disabled"));
        Assert.IsTrue(page.Find("[data-testid=knowledge-include-tool]").HasAttribute("disabled"));
        Assert.IsEmpty(page.FindAll("[data-testid=knowledge-offer-publish]"));
        Assert.IsEmpty(api.Writes);
    }
}
