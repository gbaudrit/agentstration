extern alias localai;
extern alias ollama;

using Agentstration.Aep.Client;
using Agentstration.Aep.MicrosoftExtensionsAI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using LocalAi = localai::Agentstration.Extensions.LocalAI.LocalAiAepModelProvider;
using Ollama = ollama::Agentstration.Extensions.Ollama.OllamaAepModelProvider;
using OllamaInference = ollama::Agentstration.Extensions.Ollama.OllamaInferenceOptions;

namespace Agentstration.ModelProviders.MockServerTests;

internal static class ExtensionHosts
{
    internal static WebApplicationFactory<Ollama> OllamaHost(string timeout = "00:00:15") =>
        new WebApplicationFactory<Ollama>().WithWebHostBuilder(builder =>
        {
            Configure(builder, new Dictionary<string, string?>
            {
                ["Ollama:Endpoint"] = MockServerFixture.Endpoint.AbsoluteUri,
                ["Ollama:Inference:Timeout"] = timeout,
                ["Ollama:ToolDiagnostics:Enabled"] = "false"
            });
            builder.ConfigureServices(services =>
            {
                services.AddHttpClient("ollama").ConfigurePrimaryHttpMessageHandler(MockServerFixture.LocalTransport);
                services.AddHttpClient(OllamaInference.HttpClientName).ConfigurePrimaryHttpMessageHandler(MockServerFixture.LocalTransport);
            });
        });

    internal static WebApplicationFactory<LocalAi> LocalAiHost() =>
        new WebApplicationFactory<LocalAi>().WithWebHostBuilder(builder =>
        {
            Configure(builder, new Dictionary<string, string?>
            {
                ["LocalAI:Endpoint"] = MockServerFixture.Endpoint.AbsoluteUri,
                ["LocalAI:ApiKey"] = MockServerFixture.TestCredential
            });
            builder.ConfigureServices(services =>
                services.AddHttpClient<LocalAi>().ConfigurePrimaryHttpMessageHandler(MockServerFixture.LocalTransport));
        });

    private static void Configure(IWebHostBuilder builder, Dictionary<string, string?> settings)
    {
        builder.UseEnvironment("Testing")
            .UseSetting("Logging:LogLevel:Default", "Warning");
        foreach (var (key, value) in settings) builder.UseSetting(key, value);
    }

    internal static HttpClient StartLoopback<TEntryPoint>(WebApplicationFactory<TEntryPoint> factory)
        where TEntryPoint : class
    {
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        factory.StartServer();
        var address = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        factory.ClientOptions.BaseAddress = new Uri(address);
        factory.ClientOptions.AllowAutoRedirect = false;
        return factory.CreateClient();
    }

    internal static AepChatClient ChatClient(HttpClient transport, string contribution, string model = MockServerFixture.Model) =>
        new(new AepClient(transport).CreateModelProvider(contribution), model);
}
