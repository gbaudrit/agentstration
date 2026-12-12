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
    public async Task ExtensionPublishesSchemaFormatToolsAndDataSourceBundleWithoutOperationTools()
    {
        await using var factory = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("OpenApi:AllowedDomains:0", "example.test"));
        var manifest = await new AepClient(factory.CreateClient()).GetManifestAsync();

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
        var bundle = manifest.Contributions.DataSourceProfileBundles?.Single(value => value.Id == "openapi-governed");
        Assert.AreEqual("openapi-governed", bundle?.Id);
        Assert.HasCount(4, bundle!.ResourceManifests);
        Assert.HasCount(2, manifest.Contributions.DataSourceProfileBundles!);
        Assert.AreEqual("openapi", manifest.Contributions.ConnectedServiceTypes!.Single().Id);
        Assert.AreEqual("openapi-operation", manifest.Contributions.ConnectedServiceOperationTypes!.Single().Id);
        Assert.IsEmpty(AepDescriptorValidator.Validate(manifest));
        Assert.IsTrue(bundle.ResourceManifests.Any(value => value.Contains("flow.contract: datasource.discovery/v1", StringComparison.Ordinal)));
        Assert.IsTrue(bundle.ResourceManifests.Any(value => value.Contains("flow.contract: datasource.acquisition/v1", StringComparison.Ordinal)));
        Assert.IsTrue(bundle.ResourceManifests.Any(value => value.Contains("kind: DataSourceProfile", StringComparison.Ordinal)));
        Assert.IsTrue(bundle.ResourceManifests
            .Where(value => value.Contains("kind: Flow", StringComparison.Ordinal))
            .All(value => value.Contains("flowKind: workflow", StringComparison.Ordinal)));
        var discoveryFlow = bundle.ResourceManifests.Single(value =>
            value.Contains("flow.contract: datasource.discovery/v1", StringComparison.Ordinal));
        Assert.Contains("version: 1.0.2", discoveryFlow);
        Assert.Contains("includeContracts: false", discoveryFlow);
        Assert.Contains("structuredContent.diagnostics", discoveryFlow);
        Assert.Contains("diagnostics: { type: array", discoveryFlow);
        Assert.IsFalse(bundle.ResourceManifests.Any(value => value.Contains("unused-graph-target", StringComparison.Ordinal)));
        Assert.IsFalse(manifest.Contributions.Tools!.Any(value => value.Id == "getOrder"));
    }
}
