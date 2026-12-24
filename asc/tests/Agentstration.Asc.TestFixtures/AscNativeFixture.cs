using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Asc.Server;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.TestFixtures;

public static class AscNativeFixture
{
    public const string Media = "application/rss+xml";
    public const string RssXml = "<rss><channel><item><title>Aé</title></item><item><title>B</title></item></channel></rss>";
    public const string Empty = "<rss><channel/></rss>";
    public const string LogicalJson = """{"items":[{"title":"Aé"},{"title":"B"}]}""";
    public const string Schema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
          <xs:element name="rss"><xs:complexType><xs:sequence>
            <xs:element name="channel"><xs:complexType><xs:sequence>
              <xs:element name="item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                <xs:element name="title" type="xs:string"/>
              </xs:sequence></xs:complexType></xs:element>
            </xs:sequence></xs:complexType></xs:element>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;
    public static JsonElement Rules => JsonElement.Parse("""
        {"root":{"path":"/rss/channel","type":"object","fields":{
          "items":{"path":"item","type":"array","fields":{"title":{"path":"title","type":"string"}}}
        }}}
        """);

    public static AscNativeAdapter Adapter(string version = "1") =>
        AscNativeAdapter.Xml(Media, "feed", version, Schema, Rules);

    public static AscNativeIngest Request(AscNativeProfile profile, string publication, DateTimeOffset deadline, string value = RssXml)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bytes = Encoding.UTF8.GetBytes(value);
        return new("input-" + publication, deadline, publication, profile, bytes.Length, AscValidation.Digest(bytes), Convert.ToBase64String(bytes));
    }

    public static AscStoreRef ContentStore { get; } = new("source", "content", "rev");
    public static AscAccessPolicy ContentPolicy { get; } = new(true, true, true, true, "sources/", 7, 1024, 10);

    public static async Task<AscRetainedInput> SeedAsync(McpClient peer, DateTimeOffset deadline)
    {
        var client = await AscClient.ConnectAsync(peer, "asc", ContentStore);
        var write = await client.WriteBlobAsync(new("seed", 0, true, Convert.ToBase64String(Encoding.UTF8.GetBytes(RssXml)),
            Options: new("sources/feed.xml"), NotAfter: deadline));
        var item = write.Receipt!.Item;
        return new(ContentStore, item.Key, item.Version!, item.Reference);
    }

    public static async Task WithPeerAsync(AscDocumentServer server, Func<McpClient, Task> scenario,
        AscMcpServer? content = null, Action<AscNativeReceipt>? loseAcknowledgement = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(scenario);
        var requests = new Pipe();
        var responses = new Pipe();
        await using var serverInput = requests.Reader.AsStream();
        await using var serverOutput = responses.Writer.AsStream();
        await using var clientInput = responses.Reader.AsStream();
        await using var clientOutput = requests.Writer.AsStream();
        await using var peer = McpServer.Create(new StreamServerTransport(serverInput, serverOutput), new()
        {
            ProtocolVersion = AscContract.McpProtocolVersion,
            Handlers = new()
            {
                ListToolsHandler = async (call, ct) =>
                {
                    var docs = await server.ListToolsAsync(call, ct);
                    if (content is null) return docs;
                    var storage = await content.ListToolsAsync(call, ct);
                    return new ListToolsResult { Tools = [.. docs.Tools, .. storage.Tools] };
                },
                CallToolHandler = async (call, ct) =>
                {
                    if (content is not null && call.Params!.Name.StartsWith("asc_", StringComparison.Ordinal))
                        return await content.CallToolAsync(call, ct);
                    var reply = await server.CallToolAsync(call, ct);
                    if (loseAcknowledgement is null || call.Params!.Name != "ascdoc_ingest_native" || reply.IsError == true) return reply;
                    loseAcknowledgement(AscValidation.Parse<AscDocumentReply<AscNativeReceipt>>(reply.StructuredContent!.Value).Data!);
                    return new CallToolResult { Content = [] };
                }
            }
        });
        using var stop = new CancellationTokenSource();
        var serve = peer.RunAsync(stop.Token);
        try
        {
            await using var client = await McpClient.CreateAsync(new StreamClientTransport(clientOutput, clientInput),
                new() { ProtocolVersion = AscContract.McpProtocolVersion });
            await scenario(client);
        }
        finally
        {
            await stop.CancelAsync();
            await serve;
        }
    }
}
