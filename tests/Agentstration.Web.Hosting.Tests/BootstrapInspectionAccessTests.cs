using Agentstration.Web.Console;

namespace Agentstration.Web.Tests;

[TestClass]
[TestCategory("Component")]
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
}
