using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Aep.Client;
using Agentstration.Extensions.OpenApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Agentstration.Extensions.OpenApi.Tests;

public sealed partial class OpenApiExtensionTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task ConnectedServiceDiscoveryUsesOperationIdWhenSummaryIsBlank()
    {
        var contract = JsonContract.Replace("Get one order", " ", StringComparison.Ordinal);
        var result = await Service((_, _) => Task.FromResult(Response(contract, "application/json")))
            .DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], null, "blank-summary", default);
        Assert.AreEqual("getOrder", result.Operations.Single().DisplayName);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ConnectedServiceDiscoveryRefusesReflectedCredentialInContractMetadata()
    {
        const string credential = "synthetic-reflected-credential";
        var contract = JsonContract.Replace("Get one order", credential, StringComparison.Ordinal);
        var service = Service((_, _) => Task.FromResult(Response(contract, "application/json")));
        var error = await Assert.ThrowsAsync<OpenApiExtensionException>(() => service.DiscoverConnectionAsync(
            "https://origin.example.test", ["/openapi.json"], credential, "reflected", default));
        Assert.AreEqual("openapi_sensitive_contract", error.Code);
        Assert.DoesNotContain(credential, error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ConnectedServiceDiscoverySeparatesIdenticalOperationIdsAcrossContracts()
    {
        var result = await Service((_, _) => Task.FromResult(Response(JsonContract, "application/json")))
            .DiscoverConnectionAsync("https://origin.example.test", ["/one.json", "/two.json"], null, "multiple", default);
        Assert.HasCount(2, result.Operations);
        Assert.AreNotEqual(result.Operations[0].ExternalId, result.Operations[1].ExternalId);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ConnectedServiceDiscoveryRejectsOversizedManifestRatherThanTruncatingOperations()
    {
        var operations = string.Join(',', Enumerable.Range(0, 150).Select(index =>
            $"\"/p{index}\":{{\"get\":{{\"operationId\":\"op{index}\",\"responses\":{{\"200\":{{\"description\":\"ok\"}}}}}}}}"));
        var contract = "{\"openapi\":\"3.1.0\",\"info\":{\"title\":\"bounded\",\"version\":\"1\"},\"paths\":{" + operations + "}}";
        var service = Service((_, _) => Task.FromResult(Response(contract, "application/json")));
        var error = await Assert.ThrowsAsync<OpenApiExtensionException>(() => service.DiscoverConnectionAsync(
            "https://origin.example.test", ["/openapi.json"], null, "large", default));
        Assert.AreEqual("openapi_manifest_too_large", error.Code);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ConnectedServiceAepClientBoundsErrorResponsesBeforeParsingThem()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(new string('x', AepConnectedServiceDiscoveryProtocol.MaximumResponseBytes + 1))
        })))
        { BaseAddress = new("https://extension.example.test") };
        var error = await Assert.ThrowsAsync<AepProtocolException>(() => new AepClient(http)
            .DiscoverConnectedServiceOperationsAsync(new("openapi", "1.0.0", JsonSerializer.SerializeToElement(new { }), [], "bounded")));
        Assert.AreEqual("response_too_large", error.Code);
    }
}
