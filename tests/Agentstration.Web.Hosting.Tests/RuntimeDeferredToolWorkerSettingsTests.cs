using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class RuntimeDeferredToolWorkerSettingsTests
{
    private const string PollIntervalKey = "Agentstration:RuntimeWorker:DeferredTools:PollInterval";

    [TestMethod]
    [DataRow(null, 1000)]
    [DataRow("00:00:02.500", 2500)]
    public void WorkerRegistrationUsesDefaultOrConfiguredInterval(string? setting, int expectedMilliseconds)
    {
        var configuration = CreateConfiguration(setting);
        using var provider = new ServiceCollection()
            .AddAgentstrationBackgroundWorkers(configuration, enabled: true)
            .BuildServiceProvider();

        var options = provider.GetRequiredService<RuntimeDeferredToolWorkerOptions>();
        Assert.AreEqual(TimeSpan.FromMilliseconds(expectedMilliseconds), options.PollInterval);
    }

    [TestMethod]
    [DataRow("00:00:00")]
    [DataRow("00:00:00.0001")]
    [DataRow("50.00:00:00")]
    public void WorkerRegistrationRejectsUnsupportedIntervals(string setting)
    {
        var configuration = CreateConfiguration(setting);

        var exception = Assert.ThrowsExactly<InvalidOperationException>(() =>
            new ServiceCollection().AddAgentstrationBackgroundWorkers(configuration, enabled: true));
        StringAssert.Contains(exception.Message, PollIntervalKey);
    }

    private static IConfiguration CreateConfiguration(string? setting) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            setting is null ? [] : [new KeyValuePair<string, string?>(PollIntervalKey, setting)]).Build();
}
