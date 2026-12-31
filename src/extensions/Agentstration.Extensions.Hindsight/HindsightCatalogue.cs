using Agentstration.Aep.AspNetCore;

namespace Agentstration.Extensions.Hindsight;

internal static class HindsightCatalogue
{
    private const string TypeRelease = "1.0.0";
    private const string ConnectionRelease = "1.1.0";
    private const string MemoryRelease = "1.2.0";
    private const string Prefix = "Agentstration.Extensions.Hindsight.Catalogue.";
    private static readonly (string Release, string File)[] ConnectionUnits =
        [(ConnectionRelease, "connected-service.json"), (ConnectionRelease, "storage.json")];

    internal static AepDeclarativeCataloguePublication Types() => Publication(TypeRelease, "hindsight-types", []);
    internal static AepDeclarativeCataloguePublication Connection() => Publication(ConnectionRelease, "hindsight-connection", ConnectionUnits);
    internal static AepDeclarativeCataloguePublication Memory() => StoreDraft(MemoryRelease, "hindsight-memory");
    internal static AepDeclarativeCataloguePublication Recall() => StoreDraft("1.3.0", "hindsight-recall");
    internal static AepDeclarativeCataloguePublication Reflect() => StoreDraft("1.4.0", "hindsight-reflect");

    private static AepDeclarativeCataloguePublication StoreDraft(string release, string profile) => Publication(release, profile,
        [.. ConnectionUnits, (release, "store-profile.json")]);

    private static AepDeclarativeCataloguePublication Publication(string release, string profile, IReadOnlyList<(string Release, string File)> units)
    {
        var files = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["catalogue.json"] = Read(release, "catalogue.json"),
            ["manifests/connected-service-type.json"] = Read(TypeRelease, "connected-service-type.json"),
            ["manifests/storage-type.json"] = Read(TypeRelease, "storage-type.json")
        };
        foreach (var (source, file) in units)
            files.Add($"manifests/{file}", Read(source, file));
        return new("hindsight", release, "catalogue.json", files,
            [new(profile, "1.0.0", "neutral", new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                ["profile.yaml"] = Read(release, "profile.yaml")
            })]);
    }

    private static byte[] Read(string release, string file)
    {
        using var resource = typeof(HindsightCatalogue).Assembly.GetManifestResourceStream($"{Prefix}{release}.{file}")
            ?? throw new InvalidOperationException($"Missing embedded Hindsight catalogue file '{release}/{file}'.");
        using var content = new MemoryStream();
        resource.CopyTo(content);
        return content.ToArray();
    }
}
