using System.Text;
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

    internal static AepDeclarativeCataloguePublication ScopedTypes()
    {
        var instance = Types();
        var template = instance.Profiles!.Single();
        return instance with { Version = "1.1.0", Profiles = [ForScope("tenant"), ForScope("workspace")] };

        AepBootstrapProfilePublication ForScope(string scope)
        {
            var name = $"{template.Name}-{scope}";
            var profile = Encoding.UTF8.GetString(template.Files["profile.yaml"].Span)
                .Replace($"name: {template.Name}", $"name: {name}", StringComparison.Ordinal)
                .Replace("targetScope: instance", $"targetScope: {scope}", StringComparison.Ordinal);
            return new(name, template.Version, template.Locale, new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            { ["profile.yaml"] = Encoding.UTF8.GetBytes(profile) });
        }
    }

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
