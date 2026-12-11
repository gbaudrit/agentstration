using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Agentstration.Infrastructure.Sources;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Sources.Contracts;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class SourceRegistryInfrastructureTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task ConnectionTimeDnsPolicyReportsDeniedInternalHost()
    {
        var options = new SourceRegistryTransportOptions { ConnectTimeoutSeconds = 2 };
        using var client = new HttpClient(HttpSourceRegistryDocumentRetriever.CreatePrimaryHandler(options));
        var retriever = new HttpSourceRegistryDocumentRetriever(client, options);

        var failure = await Assert.ThrowsAsync<SourceRetrievalException>(() => retriever.RetrieveAsync(
            new Uri("https://localhost:9443/v1/index.json"), null, null, 1024, Context(), default));

        Assert.AreEqual("source_registry_endpoint_policy_denied", failure.Code);
    }

    [TestMethod]
    public async Task FileCachePublishesCompleteObservationsAndLeavesExistingOnFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), $"agentstration-registry-cache-{Guid.NewGuid():N}");
        try
        {
            var cache = new FileSystemSourceRegistryCacheStore(root);
            var first = new SourceRegistryCachedPublication(
                Guid.NewGuid(),
                "index"u8.ToArray(),
                new Dictionary<string, byte[]> { ["registry.json"] = "registry"u8.ToArray() });
            await cache.StoreAsync(first, default);

            var invalid = new SourceRegistryCachedPublication(
                Guid.NewGuid(),
                "index"u8.ToArray(),
                new Dictionary<string, byte[]> { ["../registry.json"] = "invalid"u8.ToArray() });
            await Assert.ThrowsAsync<SourceValidationException>(() => cache.StoreAsync(invalid, default));

            var preserved = await cache.GetAsync(first.ObservationId, default);
            Assert.IsNotNull(preserved);
            CollectionAssert.AreEqual("index"u8.ToArray(), preserved.Index);
            CollectionAssert.AreEqual("registry"u8.ToArray(), preserved.Catalogs["registry.json"]);

            await cache.RemoveAsync(first.ObservationId, default);
            Assert.IsNull(await cache.GetAsync(first.ObservationId, default));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static SourceRegistryRetrievalContext Context(SourceRegistryEndpointPolicy? policy = null) =>
        new(
            ResourceScopeRef.Instance,
            Agentstration.Resources.ResourceAddress.Create(Agentstration.Resources.ResourceNamespace.Default, SourceRegistryKinds.SourceRegistryRegistration, "test"),
            policy ?? new SourceRegistryEndpointPolicy(),
            SourceRegistryAuthenticationMode.None,
            null);
}
