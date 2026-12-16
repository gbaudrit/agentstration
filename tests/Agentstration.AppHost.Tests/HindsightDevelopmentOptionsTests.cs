extern alias apphost;
using apphost::Agentstration.AppHost;
using Microsoft.Extensions.Configuration;

namespace Agentstration.AppHost.Tests;

[TestClass]
public sealed class HindsightDevelopmentOptionsTests
{
    [TestMethod]
    public void HindsightIsOptInAndDefaultsToManagedRecallWithBootstrap()
    {
        Assert.IsNull(HindsightDevelopmentOptions.Read(new ConfigurationBuilder().Build()));
        var options = Read(new());
        Assert.IsTrue(options.Managed);
        Assert.IsTrue(options.Bootstrap);
        Assert.AreEqual("none", options.LlmProvider);
        Assert.IsFalse(options.ReflectEnabled);
    }

    [TestMethod]
    public void ManagedInferenceEnablesReflectAndExternalBootstrapIsExplicit()
    {
        Assert.IsTrue(Read(new() { ["Hindsight:Llm:Provider"] = "ollama" }).ReflectEnabled);
        var options = Read(new()
        {
            ["Hindsight:Provisioning"] = "External",
            ["Hindsight:Endpoint"] = "https://memory.example.test/",
            ["Hindsight:ReflectEnabled"] = "true"
        });
        Assert.IsFalse(options.Managed);
        Assert.IsFalse(options.Bootstrap);
        Assert.IsTrue(options.ReflectEnabled);
    }

    [TestMethod]
    public void ExternalConnectionRejectsInsecureRemoteOriginsAndMissingBootstrapToken()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Hindsight:Provisioning"] = "External",
            ["Hindsight:Endpoint"] = "http://memory.example.test"
        };
        Assert.ThrowsExactly<InvalidOperationException>(() => Read(settings));
        settings["Hindsight:Endpoint"] = "http://localhost:8888";
        settings["Hindsight:Bootstrap"] = "true";
        Assert.ThrowsExactly<InvalidOperationException>(() => Read(settings));
    }

    private static HindsightDevelopmentOptions Read(Dictionary<string, string?> settings)
    {
        settings["Hindsight:Enabled"] = "true";
        return HindsightDevelopmentOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(settings).Build())!;
    }
}
