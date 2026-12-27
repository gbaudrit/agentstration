using System.Net;
using System.Net.Http.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.ModelProviders.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class AepDiscoveryOptionsTests
{
    [TestMethod]
    public async Task ConfiguredDiscoveryPolicyAppliesToDifferentExtensionIdentities()
    {
        var services = new ServiceCollection();
        services.AddAgentstrationModelProviders(Configuration(("Timeout", "00:00:02"), ("RetryCount", "2")));
        using var handler = new DescriptorHandler();
        services.AddHttpClient("agentstration-aep").ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        var inspector = provider.GetRequiredService<AepModelProvider>();

        foreach (var name in new[] { "models", "sources" })
        {
            var endpoint = new Uri($"https://{name}.example.test/");
            var inspection = await inspector.InspectAsync(name, endpoint);
            Assert.AreEqual("available", inspection.Status);
            Assert.AreEqual(4, handler.Attempts[endpoint.Host]);
        }
        Assert.AreEqual(TimeSpan.FromSeconds(2), provider.GetRequiredService<AepDescriptorDiscovery>().ResolveTimeout(TimeSpan.FromSeconds(90)));
    }

    [TestMethod]
    [DataRow("Timeout", "00:00:00")]
    [DataRow("RetryCount", "-1")]
    public void InvalidDiscoverySettingsFailDuringComposition(string name, string value)
    {
        var error = Assert.ThrowsExactly<InvalidOperationException>(() =>
            new ServiceCollection().AddAgentstrationModelProviders(Configuration((name, value))));
        StringAssert.Contains(error.Message, $"{AepDiscoveryOptions.SectionName}:{name}");
    }

    private static IConfiguration Configuration(params (string Name, string Value)[] values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.ToDictionary(value => $"{AepDiscoveryOptions.SectionName}:{value.Name}", value => (string?)value.Value)).Build();

    private sealed class DescriptorHandler : HttpMessageHandler
    {
        public Dictionary<string, int> Attempts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual(AepProtocol.DiscoveryPath, request.RequestUri!.AbsolutePath);
            var host = request.RequestUri.Host;
            var attempt = Attempts[host] = Attempts.GetValueOrDefault(host) + 1;
            if (attempt <= 2)
                return Task.FromException<HttpResponseMessage>(new TaskCanceledException("HTTP request timed out.", new TimeoutException()));
            var manifest = new AepManifest(AepProtocol.Version, new(host, "Extension fixture", "1.0.0"),
                new Dictionary<string, AepCapabilityDescriptor>(), new([]));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(manifest, options: AepProtocol.JsonOptions) });
        }
    }
}
