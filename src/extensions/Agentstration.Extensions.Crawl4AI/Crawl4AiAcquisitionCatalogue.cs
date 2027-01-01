using System.Text;
using Agentstration.Aep.AspNetCore;

namespace Agentstration.Extensions.Crawl4AI;

internal static class Crawl4AiAcquisitionCatalogue
{
    internal static AepDeclarativeCataloguePublication Create() => new("crawl4ai", "1.1.0", Profiles:
    [
        new("crawl4ai-acquisition", "1.0.0", "neutral", new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["profile.yaml"] = Encode(Profile),
            ["10-acquisition-flow.yaml"] = Encode(Crawl4AiDataSourceProfileBundle.InstanceAcquisitionFlow())
        })
    ]);

    private static byte[] Encode(string manifest) => Encoding.UTF8.GetBytes(manifest.ReplaceLineEndings("\n"));

    private const string Profile = """
        apiVersion: agentstration.io/v1
        kind: BootstrapProfile
        metadata: { name: crawl4ai-acquisition }
        definition:
          version: "1.0.0"
          displayName: Crawl4AI Web acquisition
          description: Publishes the acquisition Flow for a configured Web origin using the published chunk transfer and Artifact persistence Flows.
          targetScope: instance
        """;
}
