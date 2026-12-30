using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Tools.Mcp;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed record AepCatalogueInstallationPin(ResourceScopeRef ConsumerScope, string ExtensionId, string ExtensionVersion,
    Guid InstanceId, Guid RegistrationUid, long RegistrationGeneration, string RegistrationETag,
    Guid EnrollmentUid, long EnrollmentGeneration, string EnrollmentETag);

public sealed record AepCatalogueSelection(AepCatalogueInstallationPin Installation, string Namespace, string Version, string Digest);

public sealed record AepCatalogueOverview(AepCatalogueInstallationPin Installation, AepDeclarativeCatalogueInventory Catalogues);

public sealed record AepCatalogueProfileIdentity(string Name, string Version, string Locale, string Digest);

public sealed record AepCatalogueProfileFile(AepCatalogueFilePin Pin, ReadOnlyMemory<byte> Content);

public sealed record AepCatalogueProfile(AepCatalogueSelection Catalogue, AepCatalogueProfilePin Pin,
    BootstrapProfileSummary Profile, IReadOnlyList<BootstrapResourceDocument> Resources, IReadOnlyList<AepCatalogueProfileFile> Files);

/// <summary>Reads publications through the exact enrolled installation and the existing scoped credential transport.</summary>
public sealed class AepDeclarativeCatalogueReader(
    BootstrapExtensionReferenceResolver extensions, IResourceScopeOperations scopes, IHttpClientFactory clients,
    ISecretResolver secrets, AepTransportSecurityOptions transport, ResourceManifestCatalogReader manifests)
{
    internal const string HttpClientName = "agentstration-aep-catalogue";

    public Task<AepCatalogueOverview?> BrowseAsync(
        BootstrapExtensionSelector installation, ResourceScopeRef consumer, CancellationToken cancellationToken) =>
        ReadAsync<AepCatalogueOverview?>(installation, consumer, null,
            (_, pin, inventory, _) => Task.FromResult(inventory is null ? null : new AepCatalogueOverview(pin, inventory)), cancellationToken);

    public IResourceManifestCatalog OpenManifestCatalogue(AepCatalogueSelection selection) => new ManifestCatalogue(this, selection);

    public async Task<AepCatalogueProfile> ReadProfileAsync(AepCatalogueSelection selection, AepCatalogueProfileIdentity profile,
        CancellationToken cancellationToken) =>
        (await ReadProfileSnapshotAsync(selection, profile, AepDeclarativeCatalogueProtocol.MaximumPublicationBytes, cancellationToken)).Publication;

    internal Task<(AepCatalogueProfile Publication, LoadedBootstrapProfile Native, string? ManifestIndexDigest)> ReadProfileSnapshotAsync(
        AepCatalogueSelection selection, AepCatalogueProfileIdentity profile, long remainingBytes,
        CancellationToken cancellationToken) => ReadSelectionAsync(selection, async (client, catalogue, token) =>
        {
            var pin = catalogue.Profiles.SingleOrDefault(value => value.Name == profile.Name && value.Version == profile.Version
                && value.Locale == profile.Locale && value.Digest == profile.Digest)
                ?? throw Failure("aep_profile_unavailable", "The exact Bootstrap profile is unavailable in the pinned AEP catalogue.");
            if (pin.Files.Sum(file => (long)file.Length) > remainingBytes)
                throw Failure("aep_profile_budget_exceeded", "The selected AEP Bootstrap profile exceeds the remaining content budget.");
            var files = new List<AepCatalogueProfileFile>(pin.Files.Count);
            var contentByPath = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var file in pin.Files.OrderBy(file => file.Path, StringComparer.Ordinal))
            {
                var content = await client.ReadDeclarativeProfileFileAsync(catalogue, pin, file, token);
                contentByPath.Add(file.Path, content);
                files.Add(new(file, content));
            }
            var loaded = BootstrapProfileCatalog.ReadPinnedFiles(pin.Name, contentByPath, token);
            if (loaded.Summary.Version != pin.Version)
                throw Failure("aep_profile_version_mismatch", "The native Bootstrap descriptor has a different profile version.");
            return (new AepCatalogueProfile(selection, pin, loaded.Summary,
                loaded.Resources.Select(value => value.Resource).ToArray(), files.AsReadOnly()), loaded, catalogue.ManifestIndex?.Digest);
        }, cancellationToken);

    private Task<T> ReadSelectionAsync<T>(AepCatalogueSelection selection,
        Func<AepClient, AepDeclarativeCatalogueRelease, CancellationToken, Task<T>> read, CancellationToken cancellationToken) =>
        ReadAsync(new() { Id = selection.Installation.ExtensionId, InstanceId = selection.Installation.InstanceId },
            selection.Installation.ConsumerScope, selection.Installation, (client, _, inventory, token) =>
            {
                var release = inventory?.Catalogues.SingleOrDefault(value => value.Namespace == selection.Namespace && value.Version == selection.Version
                    && AepDeclarativeCatalogueProtocol.ReleaseDigest(value) == selection.Digest)
                    ?? throw Failure("aep_catalogue_unavailable", "The selected AEP catalogue release is unavailable.");
                return read(client, release, token);
            }, cancellationToken);

    private Task<T> ReadAsync<T>(BootstrapExtensionSelector selection, ResourceScopeRef consumer, AepCatalogueInstallationPin? expected,
        Func<AepClient, AepCatalogueInstallationPin, AepDeclarativeCatalogueInventory?, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken) => scopes.WriteAsync(ExtensionKinds.ExtensionRegistration, consumer,
            AuthorizationPermissions.ResourcesRead, async token =>
            {
                var (registration, enrollment) = await extensions.ResolveInstallationAsync(selection, consumer, token);
                var stored = registration.Value;
                if (stored.Definition.AuthenticationMode != AepTransportAuthenticationMode.StaticBearer
                    || stored.Definition.Credential is null || stored.Uid == Guid.Empty || enrollment.Value.Uid == Guid.Empty)
                    throw Failure("aep_catalogue_authentication_required", "An enrolled installation with an authorized credential is required.");
                if (expected is not null && (stored.Uid != expected.RegistrationUid || stored.Generation != expected.RegistrationGeneration
                    || registration.ETag != expected.RegistrationETag || enrollment.Value.Uid != expected.EnrollmentUid
                    || enrollment.Value.Generation != expected.EnrollmentGeneration || enrollment.ETag != expected.EnrollmentETag))
                    throw Failure("aep_catalogue_installation_changed", "The enrolled installation differs from its pinned AEP revision.");
                using var http = clients.CreateClient(HttpClientName);
                http.BaseAddress = stored.Definition.Endpoint;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(http.Timeout);
                var client = new AepClient(http, AepExtensionCredentials.Create(stored, secrets), transport, selection.Id);
                var inventory = await client.GetDeclarativeCataloguesAsync(deadline.Token);
                var actual = new AepCatalogueInstallationPin(consumer, selection.Id,
                    inventory?.ExtensionVersion ?? enrollment.Value.Definition.ExtensionVersion, selection.InstanceId!.Value,
                    stored.Uid, stored.Generation, registration.ETag, enrollment.Value.Uid, enrollment.Value.Generation, enrollment.ETag);
                if (expected is not null && actual != expected)
                    throw Failure("aep_catalogue_installation_changed", "The enrolled installation differs from its pinned AEP revision.");
                return await read(client, actual, inventory, deadline.Token);
            }, cancellationToken);

    private ResourceManifestCatalog Catalogue(AepCatalogueSelection selection, AepClient client, AepDeclarativeCatalogueRelease release)
    {
        var index = release.ManifestIndex
            ?? throw Failure("aep_catalogue_manifest_index_unavailable", "The pinned AEP catalogue release has no native manifest index.");
        return new(manifests, $"aep.{selection.Installation.ExtensionId}", index.Path, (path, limit, token) =>
        {
            var file = release.ManifestFiles.SingleOrDefault(value => value.Path == path && value.Length <= limit)
                ?? throw Failure("aep_catalogue_manifest_file_unavailable", "A pinned native manifest file is unavailable within its limit.");
            return client.ReadDeclarativeManifestFileAsync(release, file, token);
        });
    }

    private static AepProtocolException Failure(string code, string message) => new(code, message);

    private sealed class ManifestCatalogue(AepDeclarativeCatalogueReader owner, AepCatalogueSelection selection) : IResourceManifestCatalog
    {
        public Task<ResourceManifestCatalogIndex> BrowseAsync(CancellationToken cancellationToken) =>
            owner.ReadSelectionAsync(selection, (client, release, token) =>
                owner.Catalogue(selection, client, release).BrowseAsync(token), cancellationToken);

        public Task<CatalogResourceManifest> GetAsync(ResourceManifestCatalogPin catalogue, ResourceManifestIdentity identity,
            CancellationToken cancellationToken) => owner.ReadSelectionAsync(selection, (client, release, token) =>
                owner.Catalogue(selection, client, release).GetAsync(catalogue, identity, token), cancellationToken);
    }
}
