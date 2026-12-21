using System.Net;
using System.Security.Cryptography;
using System.Text;
using Agentstration.Infrastructure.Sources;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using static Agentstration.TestFixtures.SourceManifestFixtures;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class SourceRetrievalBehaviorTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task HttpRetrieverStreamsWithinBoundAndRetainsValidatorsAsync()
    {
        var handler = new StubHttpHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest("1", "Name", false)) };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"manifest-1\"");
            response.Content.Headers.LastModified = DateTimeOffset.Parse("2026-09-06T20:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
            return response;
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(1) };
        var retrieved = await new HttpSourceManifestRetriever(client).RetrieveAsync(new Uri("https://sources.example/source.yaml"), default);
        Assert.AreEqual("\"manifest-1\"", retrieved.Origin.ETag);
        Assert.AreEqual("https://sources.example/source.yaml", retrieved.Origin.Url);
        await Assert.ThrowsExactlyAsync<SourceRetrievalException>(() =>
            new HttpSourceManifestRetriever(client).RetrieveAsync(new Uri("file:///tmp/source.yaml"), default));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task HttpRetrieverUsesValidatorsAndAcceptsNotModifiedAsync()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpHandler(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });
        using var client = new HttpClient(handler);
        var previous = new SourceManifestOrigin
        {
            Url = "https://sources.example/source.yaml",
            ETag = "\"manifest-1\"",
            LastModified = DateTimeOffset.Parse("2026-09-06T20:00:00Z", System.Globalization.CultureInfo.InvariantCulture)
        };

        var retrieved = await new HttpSourceManifestRetriever(client).RetrieveAsync(
            new Uri(previous.Url), previous, default);

        Assert.IsTrue(retrieved.NotModified);
        Assert.AreEqual("\"manifest-1\"", captured!.Headers.IfNoneMatch.Single().ToString());
        Assert.AreEqual(previous.LastModified, captured.Headers.IfModifiedSince);
        Assert.AreEqual(previous, retrieved.Origin);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task VerificationIndexProviderIsOptionalAndRequiresHttpsAsync()
    {
        using var client = new HttpClient(new StubHttpHandler(_ => throw new AssertFailedException("No request was expected.")));
        var reader = new SourceVerificationIndexReader();
        var disabled = new HttpSourceVerificationIndexProvider(client, new SourceVerificationIndexOptions(), reader);
        Assert.IsNull(await disabled.GetAsync(default));

        var insecure = new HttpSourceVerificationIndexProvider(
            client,
            new SourceVerificationIndexOptions { Url = "http://registry.example/verified-sources.yaml" },
            reader);
        var error = await Assert.ThrowsExactlyAsync<SourceValidationException>(() => insecure.GetAsync(default));
        Assert.AreEqual("source_verification_index_url_invalid", error.Code);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }
}
