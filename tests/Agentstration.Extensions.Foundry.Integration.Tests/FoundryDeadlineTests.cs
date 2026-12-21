using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Extensions.Foundry;

namespace Agentstration.ModelProviders.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class FoundryDeadlineTests
{
    [TestMethod]
    public async Task ConfiguredDeadlineCancelsTheOutstandingInferenceRequest()
    {
        var transport = new StalledInferenceHandler();
        using var client = new HttpClient(transport) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new FoundryExtensionOptions { RequestTimeout = TimeSpan.FromSeconds(1) };
        var provider = new FoundryAepModelProvider(client, options, new FoundryBoundConnectionResolver(client));
        var request = new AepChatRequest("deployment", [new(AepRole.User, [AepContent.FromText("hello")])],
            BoundValues:
            [
                AepBoundValue.Inline(FoundryValueRequirements.ProjectEndpoint, JsonSerializer.SerializeToElement("https://foundry.example/api/projects/demo")),
                AepBoundValue.Inline(FoundryValueRequirements.InferenceEndpoint, JsonSerializer.SerializeToElement("https://foundry.example/openai/v1")),
                AepBoundValue.Inline(FoundryValueRequirements.AuthenticationMode, JsonSerializer.SerializeToElement("ApiKey")),
                AepBoundValue.Secured(FoundryValueRequirements.Credential, new(AepProtocol.SecretAccessVersion,
                    new Uri("https://secrets.test/redeem"), "Agentstration.Extensions.Foundry", FoundryValueRequirements.Credential, "execution", "grant"))
            ]);

        var error = await Assert.ThrowsAsync<AepServerException>(() => provider.ChatAsync(request, default)
            .WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.AreEqual("provider_timeout", error.Code);
        Assert.IsTrue(transport.InferenceToken.IsCancellationRequested);
    }

    private sealed class StalledInferenceHandler : HttpMessageHandler
    {
        public CancellationToken InferenceToken { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "secrets.test")
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new AepSecretAccessResponse(AepProtocol.SecretAccessVersion, "a2V5"), options: AepProtocol.JsonOptions)
                };

            InferenceToken = cancellationToken;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The stalled inference request must be cancelled.");
        }
    }
}
