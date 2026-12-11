using System.Text.Json;
using Agentstration.Models;

namespace Agentstration.Models.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class LegacyProviderOptionsTests
{
    [TestMethod]
    public void LegacyProviderOptionsRemainReadableForExplicitMigration()
    {
        var options = JsonSerializer.Deserialize<VersionedExtensionOptions>("""{"minP":0.05,"repeatPenalty":1.1}""");

        Assert.IsNotNull(options);
        Assert.AreEqual(string.Empty, options.OptionSet);
        Assert.IsNotNull(options.LegacyValues);
        Assert.IsTrue(options.LegacyValues.ContainsKey("minP"));
    }
}
