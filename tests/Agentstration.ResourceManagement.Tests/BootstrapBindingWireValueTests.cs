using System.Text.Json;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.ResourceManagement.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class BootstrapBindingWireValueTests
{
    [TestMethod]
    public void ExistingBindingKindsKeepTheirAcceptedNumericWireValues()
    {
        Assert.AreEqual(BootstrapBindingTargetKind.Parameter, JsonSerializer.Deserialize<BootstrapBindingTargetKind>("5"));
        Assert.AreEqual(BootstrapBindingTargetKind.Secret, JsonSerializer.Deserialize<BootstrapBindingTargetKind>("6"));
    }
}
