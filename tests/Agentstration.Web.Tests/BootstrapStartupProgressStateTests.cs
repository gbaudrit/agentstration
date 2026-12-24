using Agentstration.Web.Console;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class BootstrapStartupProgressStateTests
{
    [TestMethod]
    public void DiscoveryRunsAreInspectableDuringBootstrapWhileExecutionCommandsStayFenced()
    {
        Assert.IsTrue(BootstrapStartupNavigation.IsInspectionPath("/flow-runs/discovery"));
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Path = "/api/flowRuns/discovery";
        context.Request.Method = "GET";
        Assert.IsTrue(Agentstration.Web.Hosting.BootstrapAdministrationAccess.IsInspectionRead(context.Request));
        context.Request.Method = "POST";
        context.Request.Path = "/api/flowRuns/discovery/cancel";
        Assert.IsFalse(Agentstration.Web.Hosting.BootstrapAdministrationAccess.IsInspectionRead(context.Request));
        Assert.IsFalse(Agentstration.Web.Hosting.BootstrapAdministrationAccess.IsAdministrationPath(context.Request.Path));
    }

    [TestMethod]
    public void BootstrapEntryPreservesAValidatedInspectionScopeSeparatelyFromItsReturnDestination()
    {
        var url = BootstrapStartupNavigation.ProgressUrl("/?context=%2Finstance");
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri("https://console.invalid" + url).Query);
        Assert.AreEqual("/instance", query["context"].ToString());
        Assert.AreEqual("/?context=%2Finstance", query["ReturnUrl"].ToString());
        var invalid = BootstrapStartupNavigation.ProgressUrl("/?context=https%3A%2F%2Fexample.invalid");
        Assert.IsFalse(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri("https://console.invalid" + invalid).Query).ContainsKey("context"));
    }

    [TestMethod]
    [DataRow("https://example.test", "/")]
    [DataRow("//example.test", "/")]
    [DataRow("/\\example.test", "/")]
    [DataRow("/startup/progress?ReturnUrl=%2F", "/")]
    [DataRow("/agents/assistant?tab=overview", "/agents/assistant?tab=overview")]
    public void ProgressReturnDestinationsRemainLocalAndAvoidLoops(string input, string expected) =>
        Assert.AreEqual(expected, BootstrapStartupNavigation.LocalReturnUrl(input));
}
