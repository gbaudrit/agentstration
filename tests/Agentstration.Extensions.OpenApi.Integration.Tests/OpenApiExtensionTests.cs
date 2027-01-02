using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.OpenApi;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;

namespace Agentstration.Extensions.OpenApi.Tests;

[TestClass]
public sealed partial class OpenApiExtensionTests
{
    [TestMethod]
    public async Task DiscoveredOperationSelectorMatchesMcpSchemaAndCanBeInvokedUnchanged()
    {
        HttpRequestMessage? invoked = null;
        var service = Service((request, _) =>
        {
            if (request.RequestUri!.Host == "origin.example.test")
                return Task.FromResult(Response(JsonContract, "application/json"));
            invoked = Clone(request);
            return Task.FromResult(Response("{\"id\":\"42\"}", "application/json"));
        });
        await using var factory = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OpenApi:AllowedDomains:0", "example.test");
            builder.ConfigureServices(services => services.AddSingleton(service));
        });
        using var http = factory.CreateClient();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "mcp"), Name = "openapi-selector-test" },
            http, NullLoggerFactory.Instance, ownsHttpClient: false);
        await using var mcp = await McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
        var invoke = (await mcp.ListToolsAsync()).Single(tool => tool.Name == "openapi_invoke");
        var discovery = await service.DiscoverAsync("https://origin.example.test", ["/openapi.json"],
            includeContracts: false, "selector-round-trip", default);
        var selector = discovery.Choices.Single(choice => choice.Eligible).Selector;
        var schema = invoke.JsonSchema.GetProperty("properties").GetProperty("selector");
        foreach (var required in schema.GetProperty("required").EnumerateArray())
            Assert.IsTrue(selector.TryGetProperty(required.GetString()!, out _),
                $"The discovered selector must contain the MCP field '{required.GetString()}'.");

        await invoke.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["selector"] = selector,
            ["arguments"] = JsonSerializer.SerializeToElement(new { path = new { id = "42" } })
        }));

        Assert.IsNotNull(invoked);
        Assert.AreEqual("https://api.example.test/orders/42", invoked.RequestUri!.AbsoluteUri);
    }

    [TestMethod]
    public async Task ExtensionPublishesSchemaFormatToolsAndNativeDataSourceCatalogue()
    {
        var keyFile = Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48));
            await File.WriteAllTextAsync(keyFile, key);
            await CheckPublishedResourcesAsync(keyFile, key);
        }
        finally { File.Delete(keyFile); }
    }

    private static async Task CheckPublishedResourcesAsync(string keyFile, string key)
    {
        await using var factory = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OpenApi:AllowedDomains:0", "example.test");
            builder.UseSetting("Aep:EnrollmentMode", "SharedKeyFile");
            builder.UseSetting("Aep:SharedKeyFile:Path", keyFile);
        });
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var client = new AepClient(http);
        var manifest = await client.GetManifestAsync();

        Assert.AreEqual("Agentstration.Extensions.OpenApi", manifest.Extension.Id);
        var assembly = typeof(OpenApiOptions).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        Assert.AreEqual("0.1.0", version);
        Assert.AreEqual(version, manifest.Extension.Version);
        Assert.AreEqual(new Version(0, 1, 0, 0), assembly.GetName().Version);
        Assert.AreEqual("agentstration.io/v1", manifest.ProtocolVersion);
        Assert.AreEqual("1.0.0", manifest.Contributions.SchemaFormats?.Single().Version);
        Assert.AreEqual("1.0.0", manifest.Contributions.ConnectedServiceTypes?.Single().PreferredVersion);
        Assert.AreEqual("openapi", manifest.Contributions.SchemaFormats?.Single().Format);
        CollectionAssert.AreEquivalent(new[] { "openapi.contract.discover", "openapi.operation.invoke" },
            manifest.Contributions.Tools?.Select(value => value.Id).ToArray());
        using var descriptor = await http.GetAsync(AepProtocol.DiscoveryPath);
        descriptor.EnsureSuccessStatusCode();
        using var wire = JsonDocument.Parse(await descriptor.Content.ReadAsStreamAsync());
        Assert.IsFalse(wire.RootElement.GetProperty("contributions").TryGetProperty("dataSourceProfileBundles", out _));
        Assert.IsTrue(manifest.Capabilities.ContainsKey(AepDeclarativeCatalogueProtocol.DataSourceProfilesCapability));
        Assert.AreEqual("openapi", manifest.Contributions.ConnectedServiceTypes!.Single().Id);
        Assert.AreEqual("openapi-operation", manifest.Contributions.ConnectedServiceOperationTypes!.Single().Id);
        Assert.IsEmpty(AepDescriptorValidator.Validate(manifest));
        var inventory = await client.GetDeclarativeCataloguesAsync();
        Assert.IsNotNull(inventory);
        var release = inventory.Catalogues.Single(value => value.Version == "1.1.0");
        var profile = release.Profiles.Single(value => value.Name == "openapi-governed-flows");
        var discoveryFlow = Encoding.UTF8.GetString(await client.ReadDeclarativeProfileFileAsync(release, profile,
            profile.Files.Single(value => value.Path == "10-discovery-flow.yaml")));
        var acquisitionFlow = Encoding.UTF8.GetString(await client.ReadDeclarativeProfileFileAsync(release, profile,
            profile.Files.Single(value => value.Path == "20-acquisition-flow.yaml")));
        Assert.Contains("flow.contract: datasource.discovery/v1", discoveryFlow);
        Assert.Contains("flow.contract: datasource.acquisition/v1", acquisitionFlow);
        Assert.IsTrue(new[] { discoveryFlow, acquisitionFlow }.All(value => value.Contains("flowKind: workflow", StringComparison.Ordinal)));
        Assert.Contains("version: 1.0.2", discoveryFlow);
        Assert.Contains("includeContracts: false", discoveryFlow);
        Assert.Contains("structuredContent.diagnostics", discoveryFlow);
        Assert.Contains("diagnostics: { type: array", discoveryFlow);
        Assert.IsFalse(new[] { discoveryFlow, acquisitionFlow }.Any(value => value.Contains("unused-graph-target", StringComparison.Ordinal)));
        var scoped = inventory.Catalogues.Single(value => value.Version == "1.4.0");
        CollectionAssert.AreEquivalent(new[] { "openapi-governed-flows-tenant", "openapi-governed-flows-workspace" },
            scoped.Profiles.Select(value => value.Name).ToArray());
        using var dataSourceProfile = JsonDocument.Parse(await client.ReadDeclarativeManifestFileAsync(scoped,
            scoped.ManifestFiles.Single(value => value.Path == "manifests/openapi-governed.json")));
        Assert.AreEqual("DataSourceProfile", dataSourceProfile.RootElement.GetProperty("kind").GetString());
        Assert.IsFalse(manifest.Contributions.Tools!.Any(value => value.Id == "getOrder"));
    }
}
