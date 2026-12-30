using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class NamespacedAgentDetailsTests
{
    [TestMethod]
    [DataRow("en-US", "Settings")]
    [DataRow("fr-FR", "Paramètres")]
    public async Task ManagedAgentConfigurationPreservesQualifiedProfilesAndReadOnlyValues(string locale, string settings)
    {
        using var culture = new CultureScope(locale);
        using var context = ManagedContext(out var client);
        var page = RenderManaged(context);
        await ManagedSectionAsync(page, "definition/configuration");

        const string summary = "#managed-agent-inspection-form .resource-configuration-summary";
        var entries = page.FindAll(summary + " .configuration-value");
        Assert.HasCount(12, entries);
        Assert.Contains(settings, page.Find(summary).TextContent);
        Assert.AreEqual("Help the user.", entries[1].TextContent);
        Assert.AreEqual("shared.models/reasoning", entries[2].TextContent);
        Assert.AreEqual("/modelprofiles/reasoning?namespace=shared.models", entries[2].GetAttribute("href"));
        Assert.AreEqual("shared.platform/maf-shared", entries[3].TextContent);
        Assert.AreEqual("/runtimeprofiles/maf-shared?namespace=shared.platform", entries[3].GetAttribute("href"));
        Assert.IsTrue(page.Find("#managed-agent-inspection-form > fieldset").HasAttribute("disabled"));
        Assert.AreEqual(FakeManagementClient.PackNamespace, client.RequestedNamespace);
        Assert.AreEqual(1, client.Reads);
    }
}
