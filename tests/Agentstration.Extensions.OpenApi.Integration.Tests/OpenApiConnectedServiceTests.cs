using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Aep.Client;
using Agentstration.Extensions.OpenApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Agentstration.Extensions.OpenApi.Tests;

public sealed partial class OpenApiExtensionTests
{
    [TestMethod]
    public async Task ConnectedServiceDiscoveryRetrievesRealBoundedDocumentAndKeepsStableIdentity()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(OpenApiService).Assembly.GetName().Name,
            Args = []
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        var current = JsonContract;
        var accepted = 0;
        server.MapGet("/openapi.json", (HttpRequest request) =>
        {
            if (request.Headers.Authorization != "Bearer synthetic-discovery-token") return Results.Unauthorized();
            Interlocked.Increment(ref accepted);
            return Results.Text(current, "application/json");
        });
        await server.StartAsync();
        var origin = server.Urls.Single();
        var settings = DefaultOptions() with { AllowedDomains = ["127.0.0.1"], AllowedPorts = [new Uri(origin).Port] };
        using var http = new HttpClient();
        var service = new OpenApiService(http, new(Options.Create(settings), new Resolver(IPAddress.Parse("8.8.8.8"))),
            Parser(settings), Options.Create(settings), NullLogger<OpenApiService>.Instance);
        var result = await service.DiscoverConnectionAsync(origin, ["/openapi.json"], "synthetic-discovery-token", "first", default);
        Assert.HasCount(1, result.Operations);
        Assert.AreEqual("openapi-operation", result.Operations[0].TypeId);
        Assert.AreEqual("getOrder", result.Operations[0].Definition.GetProperty("operationId").GetString());
        current = JsonContract.Replace("Get one order", "Get an updated order", StringComparison.Ordinal);
        var changed = await service.DiscoverConnectionAsync(origin, ["/openapi.json"], "synthetic-discovery-token", "second", default);
        Assert.AreEqual(result.Operations[0].ExternalId, changed.Operations[0].ExternalId);
        Assert.AreNotEqual(result.Operations[0].Definition.GetProperty("contractDigest").GetString(),
            changed.Operations[0].Definition.GetProperty("contractDigest").GetString());
        Assert.AreEqual(2, accepted);
        Assert.DoesNotContain("synthetic-discovery-token", JsonSerializer.Serialize(changed), StringComparison.Ordinal);
        await server.StopAsync();
    }

    [TestMethod]
    public async Task ConnectedServiceAepEndpointRequiresEnrollmentTransportAuthentication()
    {
        const string workloadToken = "synthetic-openapi-workload-token-123456";
        await using var factory = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OpenApi:AllowedDomains:0", "example.test");
            builder.ConfigureServices(services => services.AddAepStaticBearerAuthentication(options =>
                options.AddToken("openapi-test", "authority-test", workloadToken)));
        });
        using var http = factory.CreateClient();
        using var anonymous = await http.PostAsJsonAsync(AepConnectedServiceDiscoveryProtocol.Path,
            new AepConnectedServiceDiscoveryRequest("unknown", "1.0.0", JsonSerializer.SerializeToElement(new { }), [], "test"), AepProtocol.JsonOptions);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var anonymousCatalogue = await http.GetAsync(AepDeclarativeCatalogueProtocol.Path);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousCatalogue.StatusCode);
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", workloadToken);
        using var authenticated = await http.PostAsJsonAsync(AepConnectedServiceDiscoveryProtocol.Path,
            new AepConnectedServiceDiscoveryRequest("unknown", "1.0.0", JsonSerializer.SerializeToElement(new { }), [], "test"), AepProtocol.JsonOptions);
        Assert.AreEqual(HttpStatusCode.NotFound, authenticated.StatusCode);

        var client = new AepClient(http);
        var inventory = await client.GetDeclarativeCataloguesAsync();
        Assert.IsNotNull(inventory);
        var release = inventory.Catalogues.Single(value => value.Version == "1.0.0");
        Assert.AreEqual("openapi", release.Namespace);
        Assert.AreEqual("1.0.0", release.Version);
        var profile = release.Profiles.Single();
        Assert.AreEqual("openapi-connected-service-flows", profile.Name);
        Assert.AreEqual("1.0.0", profile.Version);
        Assert.AreEqual(AepDeclarativeCatalogueProtocol.ProfileDigest(profile.Files), profile.Digest);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in profile.Files)
            files.Add(file.Path, Encoding.UTF8.GetString(await client.ReadDeclarativeProfileFileAsync(release, profile, file)));
        Assert.HasCount(3, files);
        Assert.Contains("targetScope: instance", files["profile.yaml"]);
        Assert.AreEqual(OpenApiConnectedService.Flow.ReplaceLineEndings("\n"), files["10-operation-discovery.yaml"]);
        Assert.AreEqual(OpenApiConnectedService.AcquisitionFlow.ReplaceLineEndings("\n"), files["20-operation-acquisition.yaml"]);

        var governed = inventory.Catalogues.Single(value => value.Version == "1.1.0");
        Assert.AreEqual("openapi", governed.Namespace);
        var flows = governed.Profiles.Single(value => value.Name == "openapi-governed-flows");
        Assert.AreEqual("1.0.0", flows.Version);
        Assert.AreEqual(AepDeclarativeCatalogueProtocol.ProfileDigest(flows.Files), flows.Digest);
        var discovery = await client.ReadDeclarativeProfileFileAsync(governed, flows,
            flows.Files.Single(file => file.Path == "10-discovery-flow.yaml"));
        var acquisition = await client.ReadDeclarativeProfileFileAsync(governed, flows,
            flows.Files.Single(file => file.Path == "20-acquisition-flow.yaml"));
        Assert.Contains("version: 1.0.2", Encoding.UTF8.GetString(discovery));
        Assert.Contains("resourceId: openapi-governed, version: 1.0.0, scopeRef: /instance, namespace: default", Encoding.UTF8.GetString(discovery));
        Assert.Contains("resourceId: artifact-storage-filesystem-write-builtin, versionStrategy: exact, version: 1.0.0, scopeRef: /instance",
            Encoding.UTF8.GetString(acquisition));

        var indexPin = governed.ManifestIndex!;
        using var nativeIndex = JsonDocument.Parse(await client.ReadDeclarativeManifestFileAsync(governed, indexPin));
        var entry = nativeIndex.RootElement.GetProperty("definition").GetProperty("entries").EnumerateArray().Single();
        var manifestPin = governed.ManifestFiles.Single(file => file.Path == entry.GetProperty("path").GetString());
        Assert.AreEqual(entry.GetProperty("contentDigest").GetString(), manifestPin.Digest);
        using var nativeProfile = JsonDocument.Parse(await client.ReadDeclarativeManifestFileAsync(governed, manifestPin));
        Assert.AreEqual("DataSourceProfile", nativeProfile.RootElement.GetProperty("kind").GetString());
        Assert.AreEqual("openapi-governed", nativeProfile.RootElement.GetProperty("metadata").GetProperty("name").GetString());
        CollectionAssert.AreEqual(new[] { "discover", "invoke", "provider" },
            nativeProfile.RootElement.GetProperty("bindings").EnumerateArray().Select(binding => binding.GetProperty("name").GetString()).ToArray());
        var definition = nativeProfile.RootElement.GetProperty("definition");
        Assert.AreEqual("1.0.2", definition.GetProperty("discoveryFlow").GetProperty("version").GetString());
        Assert.AreEqual("1.0.0", definition.GetProperty("acquisitionFlow").GetProperty("version").GetString());
        Assert.IsTrue(definition.GetProperty("policies").GetProperty("explicitOperationSelection").GetBoolean());

        var toolSets = inventory.Catalogues.Single(value => value.Version == "1.2.0");
        var toolSetPin = toolSets.ManifestFiles.Single(file => file.Path == "manifests/openapi-governed.json");
        using var toolSet = JsonDocument.Parse(await client.ReadDeclarativeManifestFileAsync(toolSets, toolSetPin));
        Assert.AreEqual("ToolSet", toolSet.RootElement.GetProperty("kind").GetString());
        var toolSetDefinition = toolSet.RootElement.GetProperty("definition");
        Assert.IsTrue(toolSetDefinition.GetProperty("publish").GetBoolean());
        CollectionAssert.AreEqual(new[] { "discover", "invoke" }, toolSetDefinition.GetProperty("members").EnumerateArray()
            .Select(member => member.GetProperty("tool").GetProperty("binding").GetString()).ToArray());
    }

    [TestMethod]
    public async Task ConnectedServiceAepEndpointRejectsMalformedOversizedAndUnknownRequests()
    {
        await using var factory = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("OpenApi:AllowedDomains:0", "example.test"));
        using var http = factory.CreateClient();
        using var malformed = await http.PostAsync(AepConnectedServiceDiscoveryProtocol.Path, new StringContent("{"));
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var oversized = await http.PostAsync(AepConnectedServiceDiscoveryProtocol.Path, new StringContent(new string('x', 65537)));
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        var options = JsonSerializer.SerializeToElement(new { candidatePaths = new[] { "/openapi.json" } });
        using var unknown = await http.PostAsJsonAsync(AepConnectedServiceDiscoveryProtocol.Path,
            new AepConnectedServiceDiscoveryRequest("other-provider", "1.0.0", options, [], "unknown"), AepProtocol.JsonOptions);
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        using var invalidOptions = await http.PostAsJsonAsync(AepConnectedServiceDiscoveryProtocol.Path,
            new AepConnectedServiceDiscoveryRequest("openapi", "1.0.0", JsonSerializer.SerializeToElement(new { }),
                [AepBoundValue.Inline("baseUrl", JsonSerializer.SerializeToElement("https://origin.example.test"))], "invalid"), AepProtocol.JsonOptions);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidOptions.StatusCode);
    }

    [TestMethod]
    public async Task ConnectedServiceAepEndpointValidatesBindingsAndUsesProtectedSecretGrant()
    {
        var redeemed = 0;
        await using var factory = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OpenApi:AllowedDomains:0", "example.test");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IOpenApiAddressResolver>();
                services.AddSingleton<IOpenApiAddressResolver>(new Resolver(IPAddress.Parse("8.8.8.8")));
                services.AddHttpClient<OpenApiService>().ConfigurePrimaryHttpMessageHandler(() => new Handler((request, _) =>
                {
                    Assert.AreEqual("Bearer synthetic-grant-value", request.Headers.Authorization?.ToString());
                    return Task.FromResult(Response(JsonContract, "application/json"));
                }));
                services.AddHttpClient("openapi-secret-access").ConfigurePrimaryHttpMessageHandler(() => new Handler((request, _) =>
                {
                    Assert.AreEqual(AepProtocol.SecretAccessPath, request.RequestUri!.AbsolutePath);
                    Assert.AreEqual(1, Interlocked.Increment(ref redeemed));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new AepSecretAccessResponse(AepProtocol.SecretAccessVersion,
                            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("synthetic-grant-value"))), options: AepProtocol.JsonOptions)
                    });
                }));
            });
        });
        using var http = factory.CreateClient();
        var options = JsonSerializer.SerializeToElement(new { candidatePaths = new[] { "/openapi.json" } });
        var baseUrl = AepBoundValue.Inline("baseUrl", JsonSerializer.SerializeToElement("https://origin.example.test"));
        using var invalid = await http.PostAsJsonAsync(AepConnectedServiceDiscoveryProtocol.Path,
            new AepConnectedServiceDiscoveryRequest("openapi", "1.0.0", options,
                [baseUrl, AepBoundValue.Inline("bearerToken", JsonSerializer.SerializeToElement("raw-secret"))], "invalid"), AepProtocol.JsonOptions);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.AreEqual(0, redeemed);
        var grant = AepBoundValue.Secured("bearerToken", new(AepProtocol.SecretAccessVersion,
            new Uri("https://callback.example.test" + AepProtocol.SecretAccessPath), "Agentstration.Extensions.OpenApi",
            "bearerToken", "execution", "synthetic-capability"));
        var result = await new AepClient(http).DiscoverConnectedServiceOperationsAsync(new("openapi", "1.0.0", options,
            [baseUrl, grant], "valid"));
        Assert.HasCount(1, result.Operations);
        Assert.AreEqual(1, redeemed);
        Assert.DoesNotContain("synthetic-grant-value", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        using var missing = await http.PostAsJsonAsync(AepConnectedServiceDiscoveryProtocol.Path,
            new AepConnectedServiceDiscoveryRequest("openapi", "1.0.0", options, [], "missing"), AepProtocol.JsonOptions);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
    }
}
