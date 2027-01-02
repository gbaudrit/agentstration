using System.Text;
using Agentstration.Aep.AspNetCore;

namespace Agentstration.Extensions.OpenApi;

internal static class OpenApiGovernedCatalogue
{
    private const string Release = "1.1.0";

    internal static AepDeclarativeCataloguePublication Create() => new("openapi", Release, "catalogue.json",
        new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["catalogue.json"] = Read("catalogue.json"),
            ["manifests/openapi-governed.json"] = Read("openapi-governed.json")
        },
        Profiles:
        [
            new("openapi-governed-flows", "1.0.0", "neutral", new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                ["profile.yaml"] = Encode(Profile),
                ["10-discovery-flow.yaml"] = Encode(InstanceFlow(OpenApiDataSourceProfileBundle.DiscoveryFlow)),
                ["20-acquisition-flow.yaml"] = Encode(InstanceFlow(OpenApiDataSourceProfileBundle.AcquisitionFlow).Replace(
                    "resourceId: artifact-storage-filesystem-write-builtin, versionStrategy: active, scopeRef: /instance",
                    "resourceId: artifact-storage-filesystem-write-builtin, versionStrategy: exact, version: 1.0.0, scopeRef: /instance, namespace: default",
                    StringComparison.Ordinal))
            })
        ]);

    private static string InstanceFlow(string flow) => flow.Replace(
        "resourceId: openapi-governed, version: 1.0.0",
        "resourceId: openapi-governed, version: 1.0.0, scopeRef: /instance, namespace: default",
        StringComparison.Ordinal);

    private static byte[] Encode(string manifest) => Encoding.UTF8.GetBytes(manifest.ReplaceLineEndings("\n"));

    internal static AepDeclarativeCataloguePublication CreateToolSet()
    {
        const string release = "1.2.0";
        return new("openapi", release, "catalogue.json",
            new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                ["catalogue.json"] = Read("catalogue.json", release),
                ["manifests/openapi-governed.json"] = Read("openapi-governed.json", release)
            });
    }

    internal static AepDeclarativeCataloguePublication CreateScoped() => new("openapi", "1.4.0", "catalogue.json",
        new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["catalogue.json"] = Read("catalogue.json", "1.4.0"),
            ["manifests/openapi-governed.json"] = Read("openapi-governed.json", "1.4.0")
        }, [ScopedFlows("tenant"), ScopedFlows("workspace")]);

    private static AepBootstrapProfilePublication ScopedFlows(string scope)
    {
        var name = $"openapi-governed-flows-{scope}";
        return new(name, "1.0.0", "neutral", new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["profile.yaml"] = Encode(Profile.Replace("name: openapi-governed-flows", $"name: {name}", StringComparison.Ordinal)
                .Replace("targetScope: instance", $"targetScope: {scope}", StringComparison.Ordinal)),
            ["10-discovery-flow.yaml"] = Encode(OpenApiDataSourceProfileBundle.DiscoveryFlow),
            ["20-acquisition-flow.yaml"] = Encode(OpenApiDataSourceProfileBundle.AcquisitionFlow.Replace(
                "resourceId: artifact-storage-filesystem-write-builtin, versionStrategy: active, scopeRef: /instance",
                "resourceId: artifact-storage-filesystem-write-builtin, versionStrategy: exact, version: 1.0.0, scopeRef: /instance, namespace: default",
                StringComparison.Ordinal))
        });
    }

    private static byte[] Read(string name, string release = Release)
    {
        using var source = typeof(OpenApiGovernedCatalogue).Assembly
            .GetManifestResourceStream($"Agentstration.Extensions.OpenApi.Catalogue.{release}.{name}")
            ?? throw new InvalidOperationException($"Missing governed OpenAPI catalogue file '{name}'.");
        using var content = new MemoryStream();
        source.CopyTo(content);
        return content.ToArray();
    }

    private const string Profile = """
        apiVersion: agentstration.io/v1
        kind: BootstrapProfile
        metadata: { name: openapi-governed-flows }
        definition:
          version: "1.0.0"
          displayName: Governed OpenAPI Flows
          description: Publishes the discovery and acquisition Flows for explicitly selected OpenAPI operations.
          targetScope: instance
        """;
}
