using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Asc.Samples.LocalStorage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class AscMalformedReplyHttpTests
{
    [TestMethod]
    public async Task McpHttpClientRejectsCorruptWriteReceipt()
    {
        await using var application = new WebApplicationFactory<Program>();
        await using var factory = application.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.PostConfigure<McpServerOptions>(options =>
            {
                var call = options.Handlers.CallToolHandler!;
                options.Handlers.CallToolHandler = async (request, ct) =>
                {
                    var result = await call(request, ct);
                    if (request.Params!.Name != "asc_write_blob") return result;

                    var body = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!.AsObject();
                    body["data"]!["receipt"]!["item"]!["key"] = "notes/other";
                    result.StructuredContent = JsonSerializer.SerializeToElement(body);
                    return result;
                };
            })));
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<SampleAccess>().Token);
        await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new("http://localhost/mcp") }, http));
        var client = await AscClient.ConnectAsync(mcp, "asc", SampleAccess.FirstStore);

        var request = new AscWriteBlobRequest("write", 0, true, "YQ==", Options: new("notes/a"),
            NotAfter: DateTimeOffset.UtcNow.AddMinutes(1));

        await AscTestHost.Error("invalid_result", () => client.WriteBlobAsync(request));
    }
}
