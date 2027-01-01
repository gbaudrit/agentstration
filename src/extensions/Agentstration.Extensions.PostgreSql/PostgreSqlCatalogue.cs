using Agentstration.Aep.AspNetCore;

namespace Agentstration.Extensions.PostgreSql;

internal static class PostgreSqlCatalogue
{
    private const string Release = "1.0.0";

    internal static AepDeclarativeCataloguePublication Types() => new("postgresql", Release, "catalogue.json",
        new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["catalogue.json"] = Read("catalogue.json"),
            ["manifests/connected-service-type.json"] = Read("connected-service-type.json"),
            ["manifests/storage-type.json"] = Read("storage-type.json")
        },
        [new("postgresql-types", "1.0.0", "neutral", new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["profile.yaml"] = Read("profile.yaml")
        })]);

    private static byte[] Read(string file)
    {
        using var resource = typeof(PostgreSqlCatalogue).Assembly
            .GetManifestResourceStream($"Agentstration.Extensions.PostgreSql.Catalogue.{Release}.{file}")
            ?? throw new InvalidOperationException($"Missing embedded PostgreSQL catalogue file '{Release}/{file}'.");
        using var content = new MemoryStream();
        resource.CopyTo(content);
        return content.ToArray();
    }
}
