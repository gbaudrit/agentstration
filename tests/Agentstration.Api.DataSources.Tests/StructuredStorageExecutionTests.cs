using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class StructuredStorageExecutionTests : ResourceManagementApiTestBase
{
    [TestMethod]
    public async Task StorageCollectionsNoLongerExposeMutableRoutes()
    {
        await using var product = Factory();
        using var client = product.CreateClient();
        using var result = await client.GetAsync($"/api/storages/example/collections/{Guid.NewGuid():D}/capabilities?scopeRef=/instance");
        Assert.AreEqual(System.Net.HttpStatusCode.NotFound, result.StatusCode);
    }
}
