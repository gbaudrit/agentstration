using Agentstration.Aep.AspNetCore;

namespace Agentstration.Extensions.OpenDal;

internal static class OpenDalCatalogue
{
    private const string Release = "1.0.0";

    internal static AepDeclarativeCataloguePublication Types() => new("opendal", Release, "catalogue.json",
        new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["catalogue.json"] = Read("catalogue.json"),
            ["manifests/opendal.fs.json"] = Read("opendal.fs.json"),
            ["manifests/opendal.s3.json"] = Read("opendal.s3.json"),
            ["manifests/opendal.azblob.json"] = Read("opendal.azblob.json")
        },
        [new("opendal-types", "1.0.0", "neutral", new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["profile.yaml"] = Read("profile.yaml")
        })]);

    private static byte[] Read(string file)
    {
        using var resource = typeof(OpenDalCatalogue).Assembly.GetManifestResourceStream(
            $"Agentstration.Extensions.OpenDal.Catalogue.{Release}.{file}")
            ?? throw new InvalidOperationException($"Missing embedded OpenDAL catalogue file '{Release}/{file}'.");
        using var content = new MemoryStream();
        resource.CopyTo(content);
        return content.ToArray();
    }
}
