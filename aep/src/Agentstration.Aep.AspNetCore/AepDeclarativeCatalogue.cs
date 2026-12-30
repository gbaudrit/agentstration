using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Agentstration.Aep.AspNetCore;

public sealed record AepBootstrapProfilePublication(string Name, string Version, string Locale,
    IReadOnlyDictionary<string, ReadOnlyMemory<byte>> Files);

/// <summary>Frozen publication bytes computed before the extension serves catalogue requests.</summary>
public sealed record AepDeclarativeCataloguePublication(string Namespace, string Version, string? ManifestIndexPath = null,
    IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? ManifestFiles = null,
    IReadOnlyList<AepBootstrapProfilePublication>? Profiles = null);

public static partial class AepServerExtensions
{
    public static IServiceCollection AddDeclarativeCatalogue(this IServiceCollection services, AepDeclarativeCataloguePublication publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        services.AddSingleton(new FrozenCatalogue(publication));
        return services;
    }

    private static bool MapDeclarativeCatalogue(IEndpointRouteBuilder endpoints, List<IEndpointConventionBuilder> protocolEndpoints)
    {
        var catalogues = endpoints.ServiceProvider.GetServices<FrozenCatalogue>().ToArray();
        if (catalogues.Length == 0) return false;
        if (endpoints.ServiceProvider.GetService<AepAuthenticationMarker>() is null)
        {
            endpoints.MapGet(AepDeclarativeCatalogueProtocol.Path, () => Results.Unauthorized());
            endpoints.MapGet(AepDeclarativeCatalogueProtocol.ContentPath, () => Results.Unauthorized());
            return false;
        }
        var extension = endpoints.ServiceProvider.GetRequiredService<IOptions<AepExtensionOptions>>().Value.Extension;
        var inventory = new AepDeclarativeCatalogueInventory(extension.Id, extension.Version,
            catalogues.Select(catalogue => catalogue.Release).ToArray());
        if (!AepDeclarativeCatalogueProtocol.IsValid(inventory))
            throw new InvalidOperationException("The frozen AEP catalogue publications have invalid, ambiguous or divergent pins.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(inventory, AepProtocol.JsonOptions);
        if (payload.Length > AepDeclarativeCatalogueProtocol.MaximumMetadataBytes)
            throw new InvalidOperationException("The AEP catalogue inventory exceeds its byte limit.");
        var releases = catalogues.ToDictionary(catalogue => (catalogue.Release.Namespace, catalogue.Release.Version));
        protocolEndpoints.Add(endpoints.MapGet(AepDeclarativeCatalogueProtocol.Path, (HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Bytes(payload, "application/json");
        }));
        protocolEndpoints.Add(endpoints.MapGet(AepDeclarativeCatalogueProtocol.ContentPath,
            (string catalogue, string version, string path, string digest, HttpResponse response) =>
            {
                response.Headers.CacheControl = "no-store";
                return releases.TryGetValue((catalogue, version), out var release)
                    && release.Files.TryGetValue(path, out var file) && file.Pin.Digest == digest
                    ? Results.Bytes(file.Bytes, "application/octet-stream") : Results.NotFound();
            }));
        return true;
    }

    private sealed class FrozenCatalogue
    {
        public AepDeclarativeCatalogueRelease Release { get; }
        public Dictionary<string, FrozenFile> Files { get; } = new(StringComparer.Ordinal);
        private long totalBytes;

        public FrozenCatalogue(AepDeclarativeCataloguePublication publication)
        {
            var manifestFiles = CopyFiles(publication.ManifestFiles, null);
            var index = publication.ManifestIndexPath is null ? null : manifestFiles.SingleOrDefault(file => file.Path == publication.ManifestIndexPath)
                ?? throw new ArgumentException("The selected manifest index file is unavailable.", nameof(publication));
            var profiles = new List<AepCatalogueProfilePin>();
            if (publication.Profiles is { Count: > AepDeclarativeCatalogueProtocol.MaximumProfiles })
                throw new ArgumentException("The catalogue publication contains too many profiles.", nameof(publication));
            foreach (var profile in publication.Profiles ?? [])
            {
                var root = $"profiles/{profile.Name}/{profile.Version}/{profile.Locale}";
                var files = CopyFiles(profile.Files, root);
                profiles.Add(new(profile.Name, profile.Version, profile.Locale, root, AepDeclarativeCatalogueProtocol.ProfileDigest(files), files));
            }
            Release = new(publication.Namespace, publication.Version, index, manifestFiles, profiles.AsReadOnly());
        }

        private AepCatalogueFilePin[] CopyFiles(IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? input, string? root)
        {
            if (input is null) return [];
            if (input.Count > AepDeclarativeCatalogueProtocol.MaximumFiles - Files.Count)
                throw new ArgumentException("The catalogue publication contains too many files.", nameof(input));
            var pins = new List<AepCatalogueFilePin>(input.Count);
            foreach (var (path, content) in input.OrderBy(file => file.Key, StringComparer.Ordinal))
            {
                totalBytes += content.Length;
                if (content.Length > AepDeclarativeCatalogueProtocol.MaximumFileBytes || totalBytes > AepDeclarativeCatalogueProtocol.MaximumPublicationBytes)
                    throw new ArgumentException("The catalogue publication exceeds its byte limit.", nameof(input));
                var bytes = content.ToArray();
                var pin = new AepCatalogueFilePin(path, bytes.Length, AepDeclarativeCatalogueProtocol.Digest(bytes));
                if (!Files.TryAdd(root is null ? path : $"{root}/{path}", new(pin, bytes)))
                    throw new ArgumentException("The catalogue publication contains duplicate file paths.", nameof(input));
                pins.Add(pin);
            }
            return pins.ToArray();
        }
    }

    private sealed record FrozenFile(AepCatalogueFilePin Pin, byte[] Bytes);
}
