using System.Text;
using Agentstration.Aep.AspNetCore;

namespace Agentstration.Extensions.Crawl4AI;

internal static class Crawl4AiTransferCatalogue
{
    internal static AepDeclarativeCataloguePublication Create() => new("crawl4ai", "1.0.0", Profiles:
    [
        new("crawl4ai-transfer", "1.0.0", "neutral", new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["profile.yaml"] = Encode(Profile),
            ["10-transfer-flow.yaml"] = Encode(Crawl4AiDataSourceProfileBundle.InstanceTransferFlow())
        })
    ]);

    private static byte[] Encode(string manifest) => Encoding.UTF8.GetBytes(manifest.ReplaceLineEndings("\n"));

    private const string Profile = """
        apiVersion: agentstration.io/v1
        kind: BootstrapProfile
        metadata: { name: crawl4ai-transfer }
        definition:
          version: "1.0.0"
          displayName: Crawl4AI chunk transfer
          description: Publishes the Flow that reads one bounded Crawl4AI chunk and writes it to a staged Artifact.
          targetScope: instance
        """;
}
