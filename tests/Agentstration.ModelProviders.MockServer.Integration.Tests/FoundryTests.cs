extern alias foundry;

using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MockServer.Client.Llm;
using MockServer.Client.Models;
using static Agentstration.ModelProviders.MockServerTests.MockServerFixture;
using FoundryProvider = foundry::Agentstration.Extensions.Foundry.FoundryAepModelProvider;
using FoundryTransport = foundry::Agentstration.Extensions.Foundry.FoundrySecureTransport;
using FoundryOptions = foundry::Agentstration.Extensions.Foundry.FoundryExtensionOptions;

namespace Agentstration.ModelProviders.MockServerTests;

public sealed partial class ProtocolTests
{
    [TestMethod]
    public async Task FoundryUsesTlsAndFictitiousSecuredApiKey()
    {
        var ct = TestContext.CancellationToken;
        const string discovery = "/api/projects/poc/deployments";
        const string chat = "/openai/v1/chat/completions";
        const string redemption = "/api/aep/secrets/redeem";
        const string model = "poc-foundry";
        var tls = new UriBuilder("https", "localhost", Endpoint.Port).Uri;
        var catalog = JsonReply("GET", discovery,
            """{"value":[{"type":"ModelDeployment","name":"poc-foundry","modelPublisher":"Microsoft","modelName":"phi","modelVersion":"1","capabilities":{"chat":true,"toolCalling":true}}]}""");
        await Client.UpsertAsync(catalog, Llm(chat, Provider.OPENAI, Usage().WithText("Foundry text"), model),
            JsonReply("POST", redemption, JsonSerializer.Serialize(new AepSecretAccessResponse(AepProtocol.SecretAccessVersion,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(TestCredential))), AepProtocol.JsonOptions)));

        using var root = await ReadTestAuthorityAsync(ct);
        var options = new FoundryOptions { AllowedPrivateHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { tls.Host } };
        using (var untrusted = new HttpClient(FoundryTransport.Create(options)))
        {
            // The test CA must be explicitly installed on this client to pass TLS validation.
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => untrusted.GetAsync(new Uri(tls, discovery), ct));
        }

        SocketsHttpHandler TrustedTransport()
        {
            var handler = (SocketsHttpHandler)FoundryTransport.Create(options);
            var chain = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = handler.SslOptions.CertificateRevocationCheckMode
            };
            chain.CustomTrustStore.Add(root);
            handler.SslOptions.CertificateChainPolicy = chain;
            return handler;
        }

        using (var trusted = new HttpClient(TrustedTransport()))
        using (var status = await trusted.PutAsync(new Uri(tls, "/mockserver/status"), null, ct))
            status.EnsureSuccessStatusCode();

        await using var extension = new WebApplicationFactory<FoundryProvider>().WithWebHostBuilder(builder => builder
            .UseEnvironment("Testing")
            .UseSetting("Foundry:AllowedPrivateHosts", tls.Host)
            .ConfigureServices(services =>
                services.AddHttpClient<FoundryProvider>().ConfigurePrimaryHttpMessageHandler(TrustedTransport)));
        using var http = extension.CreateClient();
        var provider = new AepClient(http).CreateModelProvider("microsoft-foundry");

        AepBoundValue Inline(string id, string value) => AepBoundValue.Inline(id, JsonSerializer.SerializeToElement(value));
        AepBoundValue[] values =
        [
            Inline("projectEndpoint", new Uri(tls, "/api/projects/poc").AbsoluteUri),
            Inline("inferenceEndpoint", new Uri(tls, "/openai/v1").AbsoluteUri),
            Inline("authenticationMode", "ApiKey"),
            AepBoundValue.Secured("credential", new(AepProtocol.SecretAccessVersion, new Uri(Endpoint, redemption),
                "Agentstration.Extensions.Foundry", "credential", "poc-execution", TestCredential))
        ];
        Assert.AreEqual(model, (await provider.ListModelsAsync(values, ct)).Single().Id);
        var response = await provider.ChatAsync(new AepChatRequest(model, [new(AepRole.User, [AepContent.FromText("Foundry request")])]) with
        {
            BoundValues = values
        }, ct);
        Assert.AreEqual("Foundry text", response.Messages.Single().Contents.Single().Text);
        Assert.AreEqual(19L, response.Usage?.TotalTokens);
        foreach (var request in new[] { Match("GET", discovery), Match("POST", chat) })
        {
            var received = (await Client.RetrieveRecordedRequestsAsync(request)).Single();
            Assert.IsTrue(received.Headers!.Any(header => header.Key.Equals("api-key", StringComparison.OrdinalIgnoreCase)
                && header.Value.Contains(TestCredential)));
        }
        await Client.VerifyAsync(Match("POST", redemption), VerificationTimes.ExactlyTimes(2));
    }
}
