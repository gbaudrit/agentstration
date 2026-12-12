using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Agentstration.Extensions.Utilities.Integration.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class UtilitiesExtensionTests
{
    private const string Draft202012 = "https://json-schema.org/draft/2020-12/schema";

    [TestMethod]
    public async Task ManifestSeparatesAgentToolsFromSchemaOperationsAndPinsTheirMcpMappings()
    {
        await using var host = new WebApplicationFactory<global::Program>();
        using var http = host.CreateClient();
        var manifest = await new AepClient(http).GetManifestAsync();

        Assert.AreEqual("Agentstration.Extensions.Utilities", manifest.Extension.Id);
        Assert.IsEmpty(AepDescriptorValidator.Validate(manifest));
        Assert.AreEqual("utilities", manifest.Mcp!.Servers.Single().Id);
        Assert.AreEqual("/mcp", manifest.Mcp.Servers.Single().Endpoint);
        CollectionAssert.AreEquivalent(new[]
        {
            "hash.compute:utilities:hash_compute",
            "json.compact:utilities:json_compact",
            "text.upper:utilities:text_upper"
        }, manifest.Contributions.Tools!.Select(tool => $"{tool.Id}:{tool.Mcp.Server}:{tool.Mcp.Tool}").ToArray());

        var format = manifest.Contributions.SchemaFormats!.Single();
        Assert.AreEqual("json-schema.validation", format.Id);
        Assert.AreEqual("json-schema", format.Format);
        CollectionAssert.AreEqual(new[] { Draft202012 }, format.Dialects.ToArray());
        Assert.IsFalse(format.IsDefault);
        Assert.AreEqual(new AepMcpToolMapping("utilities", "schema_validate_definition"), format.Operations.ValidateDefinition);
        Assert.AreEqual(new AepMcpToolMapping("utilities", "schema_validate_instance"), format.Operations.ValidateInstance);
    }

    [TestMethod]
    public async Task McpCatalogExposesExactlyTheOperationsMappedByAep()
    {
        await using var host = new WebApplicationFactory<global::Program>();
        using var http = host.CreateClient();
        var manifest = await new AepClient(http).GetManifestAsync();
        await using var mcp = await ConnectAsync(http);
        var tools = await mcp.ListToolsAsync();
        var format = manifest.Contributions.SchemaFormats!.Single();
        var mapped = manifest.Contributions.Tools!.Select(tool => tool.Mcp.Tool)
            .Concat([format.Operations.ValidateDefinition.Tool, format.Operations.ValidateInstance.Tool]).ToArray();

        CollectionAssert.AreEquivalent(mapped, tools.Select(tool => tool.Name).ToArray());
        foreach (var name in new[] { "hash_compute", "json_compact", "text_upper" })
        {
            var schema = tools.Single(tool => tool.Name == name).JsonSchema;
            Assert.IsTrue(schema.GetProperty("properties").TryGetProperty("dryRun", out _));
        }
    }

    [TestMethod]
    [DataRow("hash_compute", "text", "abc")]
    [DataRow("json_compact", "json", """ { "a" : 1, "nested" : [ true, null ] } """)]
    [DataRow("text_upper", "text", "utilities")]
    public async Task AgentToolsBindDryRunOverMcp(string tool, string argument, string value)
    {
        var expected = tool switch
        {
            "hash_compute" => UtilityTools.ComputeHash(value),
            "json_compact" => UtilityTools.CompactJson(value),
            "text_upper" => UtilityTools.Uppercase(value),
            _ => throw new ArgumentOutOfRangeException(nameof(tool))
        };
        await using var host = new WebApplicationFactory<global::Program>();
        using var http = host.CreateClient();
        await using var mcp = await ConnectAsync(http);

        foreach (var dryRun in new[] { false, true })
        {
            var result = await mcp.CallToolAsync(tool, new Dictionary<string, object?> { [argument] = value, ["dryRun"] = dryRun });

            Assert.IsFalse(result.IsError is true, $"{tool}, dryRun={dryRun}");
            Assert.AreEqual(expected, Text(result), $"{tool}, dryRun={dryRun}");
        }
    }

    [TestMethod]
    public async Task InvalidJsonIsAnMcpToolError()
    {
        await using var host = new WebApplicationFactory<global::Program>();
        using var http = host.CreateClient();
        await using var mcp = await ConnectAsync(http);
        var result = await mcp.CallToolAsync("json_compact", new Dictionary<string, object?> { ["json"] = "{" });

        Assert.IsTrue(result.IsError is true);
        StringAssert.Contains(Text(result), "json_compact");
    }

    [TestMethod]
    public async Task SchemaOperationsReturnValidationDataThroughMcp()
    {
        await using var host = new WebApplicationFactory<global::Program>();
        using var http = host.CreateClient();
        await using var mcp = await ConnectAsync(http);
        var definition = JsonSerializer.SerializeToElement(new { type = "string" });
        var arguments = new Dictionary<string, object?> { ["definition"] = definition, ["dialect"] = Draft202012 };
        Assert.IsEmpty(Validation(await mcp.CallToolAsync("schema_validate_definition", arguments)).Issues);
        arguments["instance"] = "value";
        Assert.IsEmpty(Validation(await mcp.CallToolAsync("schema_validate_instance", arguments)).Issues);
        arguments["instance"] = 42;
        var invalid = Validation(await mcp.CallToolAsync("schema_validate_instance", arguments));

        Assert.HasCount(1, invalid.Issues);
        Assert.AreEqual("instance_type", invalid.Issues.Single().Code);
        Assert.AreEqual("$", invalid.Issues.Single().Path);
    }

    [TestMethod]
    public async Task InvalidSchemaArgumentsReturnTheSameStructuredIssueOverMcp()
    {
        await using var host = new WebApplicationFactory<global::Program>();
        using var http = host.CreateClient();
        await using var mcp = await ConnectAsync(http);

        await CheckIssueAsync("[]", null, "definition_type");
        await CheckIssueAsync("""{"type":"object"}""", "https://example.invalid/dialect", "unsupported_dialect");

        async Task CheckIssueAsync(string definition, string? dialect, string code)
        {
            var arguments = new Dictionary<string, object?> { ["definition"] = JsonSerializer.Deserialize<JsonElement>(definition) };
            if (dialect is not null) arguments["dialect"] = dialect;
            var definitionResult = Validation(await mcp.CallToolAsync("schema_validate_definition", arguments));
            arguments["instance"] = 42;
            var instanceResult = Validation(await mcp.CallToolAsync("schema_validate_instance", arguments));

            Assert.HasCount(1, definitionResult.Issues);
            Assert.AreEqual(code, definitionResult.Issues.Single().Code);
            CollectionAssert.AreEqual(definitionResult.Issues.ToArray(), instanceResult.Issues.ToArray());
        }
    }

    private static Task<McpClient> ConnectAsync(HttpClient http) => McpClient.CreateAsync(
        new HttpClientTransport(new() { Endpoint = new Uri(http.BaseAddress!, "mcp"), Name = "utilities-test" },
            http, NullLoggerFactory.Instance, ownsHttpClient: false), loggerFactory: NullLoggerFactory.Instance);

    private static string Text(CallToolResult result) => Assert.IsInstanceOfType<TextContentBlock>(result.Content.Single()).Text;

    private static AepSchemaValidationResult Validation(CallToolResult result)
    {
        Assert.IsFalse(result.IsError is true);
        var value = result.StructuredContent is { } structured
            ? structured.Deserialize<AepSchemaValidationResult>(AepProtocol.JsonOptions)
            : JsonSerializer.Deserialize<AepSchemaValidationResult>(Text(result), AepProtocol.JsonOptions);
        Assert.IsNotNull(value);
        return value;
    }
}
