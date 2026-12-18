extern alias apphost;
using apphost::Agentstration.AppHost;

namespace Agentstration.AppHost.Tests;

[TestClass]
public sealed class DevelopmentHostingStartupTests
{
    [TestMethod]
    [DataRow(null, "Microsoft.WebTools.ApiEndpointDiscovery")]
    [DataRow(" Custom.Startup ; ;", "Custom.Startup;Microsoft.WebTools.ApiEndpointDiscovery")]
    [DataRow("microsoft.webtools.apiendpointdiscovery; Custom.Startup", "microsoft.webtools.apiendpointdiscovery;Custom.Startup")]
    public void ApiEndpointDiscoveryExclusionPreservesExistingEntries(string? configuredExclusions, string expected)
    {
        Assert.AreEqual(expected, DevelopmentHostingStartup.ExcludeApiEndpointDiscovery(configuredExclusions));
    }
}
