using Agentstration.Web.Components;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class CollectionPagerTests
{
    [TestMethod]
    [DataRow("en-US", 0, "0 results")]
    [DataRow("en-US", 1, "1 result")]
    [DataRow("en-US", 2, "2 results")]
    [DataRow("fr-FR", 0, "0 résultat")]
    [DataRow("fr-FR", 1, "1 résultat")]
    [DataRow("fr-FR", 2, "2 résultats")]
    public void ResultStatusUsesTheLocalizedCount(string culture, int total, string expected)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");

        var pager = context.Render<CollectionPager>(parameters => parameters.Add(value => value.Total, total));

        Assert.AreEqual(expected, pager.Find("[role=status]").TextContent);
    }
}
