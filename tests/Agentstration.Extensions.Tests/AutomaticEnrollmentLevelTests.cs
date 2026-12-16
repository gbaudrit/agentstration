using Agentstration.Extensions.Aep;

namespace Agentstration.Extensions.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class AutomaticEnrollmentLevelTests
{
    [TestMethod]
    [DataRow("")]
    [DataRow("/workspaces/default")]
    [DataRow("/tenants/dev/")]
    [DataRow("/tenants/../workspaces/default")]
    [DataRow("/instance/anything")]
    public void AutomaticEnrollmentRejectsMalformedTargets(string level) =>
        Assert.ThrowsExactly<AepEnrollmentException>(() => ExtensionEnrollmentPolicyService.ValidateLevel(level));
}
