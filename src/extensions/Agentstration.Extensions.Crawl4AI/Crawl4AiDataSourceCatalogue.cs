using System.Text;
using Agentstration.Aep.AspNetCore;

namespace Agentstration.Extensions.Crawl4AI;

internal static class Crawl4AiDataSourceCatalogue
{
    private const string Release = "1.2.0";

    internal static AepDeclarativeCataloguePublication Create() => new("crawl4ai", Release, "catalogue.json",
        new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["catalogue.json"] = Read("catalogue.json"),
            ["manifests/crawl4ai-web.json"] = Read("crawl4ai-web.json")
        });

    internal static AepDeclarativeCataloguePublication CreateToolSet()
    {
        const string release = "1.3.0";
        return new("crawl4ai", release, "catalogue.json",
            new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                ["catalogue.json"] = Read("catalogue.json", release),
                ["manifests/crawl4ai-web-acquisition.json"] = Read("crawl4ai-web-acquisition.json", release)
            });
    }

    internal static AepDeclarativeCataloguePublication CreateScoped() => new("crawl4ai", "1.4.0", "catalogue.json",
        new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["catalogue.json"] = Read("catalogue.json", "1.4.0"),
            ["manifests/crawl4ai-web.json"] = Read("crawl4ai-web.json", "1.4.0")
        }, [ScopedFlows("tenant"), ScopedFlows("workspace")]);

    private static AepBootstrapProfilePublication ScopedFlows(string scope)
    {
        var name = $"crawl4ai-flows-{scope}";
        return new(name, "1.0.0", "neutral", new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["profile.yaml"] = Encode($$"""
                apiVersion: agentstration.io/v1
                kind: BootstrapProfile
                metadata: { name: {{name}} }
                definition:
                  version: "1.0.0"
                  displayName: Crawl4AI Flows
                  targetScope: {{scope}}
                """),
            ["10-transfer-flow.yaml"] = Encode(Crawl4AiDataSourceProfileBundle.TransferFlow()),
            ["20-acquisition-flow.yaml"] = Encode(Crawl4AiDataSourceProfileBundle.AcquisitionFlow(
                dependencyOwner: ", namespace: default", artifactNamespace: ", namespace: default"))
        });
    }

    private static byte[] Encode(string manifest) => Encoding.UTF8.GetBytes(manifest.ReplaceLineEndings("\n"));

    private static byte[] Read(string name, string release = Release)
    {
        using var source = typeof(Crawl4AiDataSourceCatalogue).Assembly
            .GetManifestResourceStream($"Agentstration.Extensions.Crawl4AI.Catalogue.{release}.{name}")
            ?? throw new InvalidOperationException($"Missing Crawl4AI Data Source catalogue file '{name}'.");
        using var content = new MemoryStream();
        source.CopyTo(content);
        return content.ToArray();
    }
}
