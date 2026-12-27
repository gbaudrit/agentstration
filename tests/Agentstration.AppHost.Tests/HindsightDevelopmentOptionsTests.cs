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
        Assert.AreEqual(18888, options.Port);
        Assert.AreEqual(5191, options.ExtensionPort);
    }

    [TestMethod]
    public void ManagedInferenceEnablesReflectAndExternalBootstrapIsExplicit()
    {
        Assert.IsTrue(Read(new() { ["Hindsight:Llm:Provider"] = "ollama" }).ReflectEnabled);
        var options = Read(new()
        {
            ["Hindsight:Provisioning"] = "External",
            ["Hindsight:Endpoint"] = "https://memory.example.test/",
            ["Hindsight:ReflectEnabled"] = "true",
            ["Hindsight:ExtensionPort"] = "6191"
        });
        Assert.IsFalse(options.Managed);
        Assert.IsFalse(options.Bootstrap);
        Assert.IsTrue(options.ReflectEnabled);
        Assert.AreEqual(6191, options.ExtensionPort);
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("65536")]
    public void HindsightRejectsInvalidExtensionPorts(string extensionPort)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => Read(new() { ["Hindsight:ExtensionPort"] = extensionPort }));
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
