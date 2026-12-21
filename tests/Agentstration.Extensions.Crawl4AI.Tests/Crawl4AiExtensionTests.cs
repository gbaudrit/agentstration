using Agentstration.Extensions.Crawl4AI;
using Microsoft.Extensions.Options;

namespace Agentstration.Extensions.Crawl4AI.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class Crawl4AiExtensionTests
{
    [TestMethod]
    public async Task TokenProviderReturnsTheOrchestratorManagedToken()
    {
        var provider = new ConfiguredCrawl4AiTokenProvider(Options.Create(new Crawl4AiOptions
        {
            ApiToken = "managed-token"
        }));

        var token = await provider.GetTokenAsync(default);

        Assert.AreEqual("managed-token", token);
    }

    [TestMethod]
    public async Task TokenProviderRejectsMultilineManagedToken()
    {
        var provider = new ConfiguredCrawl4AiTokenProvider(Options.Create(new Crawl4AiOptions
        {
            ApiToken = "invalid\ntoken"
        }));

        var exception = await Assert.ThrowsAsync<Crawl4AiException>(() => provider.GetTokenAsync(default));

        Assert.AreEqual("crawl4ai_token_invalid", exception.Code);
    }
}
