using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Aep.Client;
using Agentstration.Extensions.OpenApi;
using Agentstration.Schemas;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Extensions.OpenApi.Tests;

public sealed partial class OpenApiExtensionTests
{
    [TestMethod]
    [DataRow("valid", null)]
    [DataRow("parameterized-media", null)]
    [DataRow("changed-contract", "openapi_contract_digest_mismatch")]
    [DataRow("foreign-contract", "openapi_connection_origin_denied")]
    [DataRow("foreign-server", "openapi_connection_origin_denied")]
    [DataRow("action", "openapi_acquisition_action_denied")]
    [DataRow("credential-reflection", "openapi_sensitive_response")]
    [DataRow("response-status-mismatch", "openapi_response_selection_mismatch")]
    public async Task ProtectedOpenApiAcquisitionUsesSavedSelectorAndRefusesChangedOrForeignAuthority(string scenario, string? expected)
    {
        var businessCalls = 0;
        var current = AcquisitionContract;
        if (scenario == "parameterized-media") current = current.Replace("\"application/json\":", "\"application/json; charset=utf-8\":", StringComparison.Ordinal);
        var service = Service((request, _) =>
        {
            Assert.AreEqual("Bearer synthetic-acquisition-token", request.Headers.Authorization?.ToString());
            if (request.RequestUri!.AbsolutePath == "/openapi.json") return Task.FromResult(Response(current, "application/json"));
            businessCalls++;
            var response = Response(scenario == "credential-reflection" ? "{\"token\":\"synthetic-acquisition-token\"}" : "{\"dataset\":\"alpha\"}", "application/json");
            if (scenario == "response-status-mismatch") response.StatusCode = HttpStatusCode.PartialContent;
            return Task.FromResult(response);
        });
        var discovery = await service.DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"],
            "synthetic-acquisition-token", "discover", default);
        var selected = discovery.Operations.Single(item => item.Definition.GetProperty("operationId").GetString() == (scenario == "action" ? "postItems" : "getItems"));
        var definition = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(selected.Definition)!;
        if (scenario == "changed-contract") current = current.Replace("Items", "Changed", StringComparison.Ordinal);
        if (scenario == "foreign-contract") definition["contractUri"] = JsonSerializer.SerializeToElement("https://other.example.test/openapi.json");
        if (scenario == "foreign-server")
        {
            // A legitimately discovered foreign server is still outside the configured connection's authority.
            current = current.Replace("\"paths\":", "\"servers\":[{\"url\":\"https://other.example.test\"}],\"paths\":", StringComparison.Ordinal);
            var foreign = await service.DiscoverConnectionAsync("https://origin.example.test", ["/openapi.json"], "synthetic-acquisition-token", "foreign", default);
            definition = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(foreign.Operations.Single(item => item.Definition.GetProperty("operationId").GetString() == "getItems").Definition)!;
        }
        using var factory = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder => builder.UseSetting("OpenApi:AllowedDomains:0", "example.test").ConfigureServices(services =>
        {
            services.AddSingleton(service);
            services.AddHttpClient("openapi-secret-access").ConfigurePrimaryHttpMessageHandler(() => new Handler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new AepSecretAccessResponse(
                    AepProtocol.SecretAccessVersion, Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("synthetic-acquisition-token"))))
                })));
        }));
        var grant = AepBoundValue.Secured("bearerToken", new(AepProtocol.SecretAccessVersion, new("https://authority.example.test/aep/v1/secrets/redeem"),
            "Agentstration.Extensions.OpenApi", "bearerToken", "call", "synthetic-grant"));
        var provider = new OpenApiConnectedServiceAcquisition(service,
            new(Microsoft.Extensions.Options.Options.Create(DefaultOptions()), new Resolver(IPAddress.Parse("8.8.8.8"))), factory.Services.GetRequiredService<IHttpClientFactory>());
        var request = new AepConnectedServiceAcquisitionRequest("openapi", "1.0.0", JsonSerializer.SerializeToElement(new { }),
            [AepBoundValue.Inline("baseUrl", JsonSerializer.SerializeToElement("https://origin.example.test")), grant], "openapi-operation", "1.0.0",
            JsonSerializer.SerializeToElement(definition), JsonSerializer.SerializeToElement(new { query = new { dataset = "alpha" } }), "acquire");
        if (expected is null)
        {
            var output = await provider.AcquireAsync(request, default);
            Assert.AreEqual("alpha", output.Result.GetProperty("dataset").GetString());
        }
        else
        {
            var failure = await Assert.ThrowsAsync<Agentstration.Aep.AspNetCore.AepServerException>(() => provider.AcquireAsync(request, default));
            Assert.AreEqual(expected, failure.Code);
        }
        Assert.AreEqual(scenario is "valid" or "parameterized-media" or "credential-reflection" or "response-status-mismatch" ? 1 : 0, businessCalls);
    }

    [TestMethod]
    public async Task AcquisitionEndpointUsesEnrollmentAuthenticationAndRejectsMalformedOrUnprotectedInputs()
    {
        await using var factory = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("OpenApi:AllowedDomains:0", "example.test").ConfigureServices(services => services.AddAepStaticBearerAuthentication(options =>
                options.AddToken("extension", "authority", "synthetic-openapi-acquisition-token-123456"))));
        using var http = factory.CreateClient();
        using var anonymous = await http.PostAsync(AepConnectedServiceAcquisitionProtocol.Path, new StringContent("{}"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-openapi-acquisition-token-123456");
        using var malformed = await http.PostAsync(AepConnectedServiceAcquisitionProtocol.Path, new StringContent("{"));
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var oversized = await http.PostAsync(AepConnectedServiceAcquisitionProtocol.Path,
            new StringContent(new string('x', AepConnectedServiceAcquisitionProtocol.MaximumRequestBytes + 1)));
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        var request = new AepConnectedServiceAcquisitionRequest("openapi", "1.0.0", JsonSerializer.SerializeToElement(new { }),
            [AepBoundValue.Inline("baseUrl", JsonSerializer.SerializeToElement("https://origin.example.test")),
             AepBoundValue.Inline("bearerToken", JsonSerializer.SerializeToElement("forbidden-inline-credential"))],
            "openapi-operation", "1.0.0", JsonSerializer.SerializeToElement(new { readOnly = true }), JsonSerializer.SerializeToElement(new { }), "test");
        using var invalid = await http.PostAsJsonAsync(AepConnectedServiceAcquisitionProtocol.Path, request, AepProtocol.JsonOptions);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
    }
}
