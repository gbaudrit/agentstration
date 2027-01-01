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
