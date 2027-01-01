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

    private static byte[] Read(string name)
    {
        using var source = typeof(Crawl4AiDataSourceCatalogue).Assembly
            .GetManifestResourceStream($"Agentstration.Extensions.Crawl4AI.Catalogue.{Release}.{name}")
            ?? throw new InvalidOperationException($"Missing Crawl4AI Data Source catalogue file '{name}'.");
        using var content = new MemoryStream();
        source.CopyTo(content);
        return content.ToArray();
    }
}
