using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class BootstrapContentConfigurationTests
{
    [TestMethod]
    [DataRow("MaximumArchiveBytes", "0")]
    [DataRow("MaximumExpandedBytes", "-1")]
    [DataRow("MaximumEntries", "0")]
    [DataRow("MaximumDocumentBytes", "0")]
    public void InvalidLimitsFailDuringComposition(string name, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { [$"{BootstrapContentOptions.SectionName}:{name}"] = value }).Build();
        var options = configuration.GetSection(BootstrapContentOptions.SectionName).Get<BootstrapContentOptions>()!;
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAgentstration(new AgentstrationCompositionOptions
        {
            DataDirectory = "unused-invalid-bootstrap-configuration",
            BootstrapContent = options
        }));
        Assert.Contains(BootstrapContentOptions.SectionName, error.Message);
    }

    [TestMethod]
    public void ConfiguredLimitsAreRegisteredWithoutAnotherFixedCeiling()
    {
        var limits = new BootstrapContentOptions
        {
            MaximumArchiveBytes = int.MaxValue,
            MaximumExpandedBytes = long.MaxValue,
            MaximumEntries = int.MaxValue,
            MaximumDocumentBytes = int.MaxValue
        };
        using var provider = new ServiceCollection().AddAgentstration(new AgentstrationCompositionOptions
        {
            DataDirectory = "unused-valid-bootstrap-configuration",
            BootstrapContent = limits
        }).BuildServiceProvider();
        Assert.AreSame(limits, provider.GetRequiredService<BootstrapContentOptions>());
    }
}
