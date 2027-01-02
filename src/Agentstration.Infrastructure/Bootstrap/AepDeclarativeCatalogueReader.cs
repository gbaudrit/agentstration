using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.Aep;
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
public sealed record AepProvisionalCatalogueSelection(AepProvisionalInstallationPin Installation, string Namespace, string Version, string Digest);

/// <summary>Reads publications through the exact enrolled installation and the existing scoped credential transport.</summary>
public sealed class AepDeclarativeCatalogueReader(
    BootstrapExtensionReferenceResolver extensions, IResourceScopeOperations scopes, IHttpClientFactory clients,
    ISecretResolver secrets, AepTransportSecurityOptions transport, ResourceManifestCatalogReader manifests,
    AepEnrollmentService? provisionalEnrollments = null, IResourceLifecycleStore? lifecycle = null)
{
    internal const string HttpClientName = "agentstration-aep-catalogue";

    public Task<AepCatalogueOverview?> BrowseAsync(
        BootstrapExtensionSelector installation, ResourceScopeRef consumer, CancellationToken cancellationToken) =>
        ReadAsync<AepCatalogueOverview?>(installation, consumer, null,
            (_, _, pin, inventory, _) => Task.FromResult(inventory is null ? null : new AepCatalogueOverview(pin, inventory)), cancellationToken);

    internal Task<BootstrapAepSelectionCatalogue> BrowseSelectionAsync(BootstrapAepCatalogueBrowseRequest request,
        ResourceScopeRef consumer, RequestContext context, CancellationToken cancellationToken)
    {
        if (request.StageId is { } stageId)
        {
            return ProvisionalEnrollments().ReadProvisionalCatalogueAsync(context, stageId, null, async (stage, client, token) =>
            {
                if (stage.ExtensionId != request.ExtensionId)
                    throw Failure("aep_catalogue_installation_changed", "The staged installation belongs to a different extension.");
                var inventory = await AepEnrollmentService.GetProvisionalInventoryAsync(stage, client, token);
                return await BrowseSelectionAsync(request.Target, inventory, null, stage, client.ReadManifestFileAsync, token);
            }, cancellationToken);
        }
        return ReadAsync(new() { Id = request.ExtensionId, InstanceId = request.InstanceId }, consumer, null,
            (client, _, installation, inventory, token) => BrowseSelectionAsync(request.Target, inventory, installation, null,
                client.ReadDeclarativeManifestFileAsync, token), cancellationToken, listedOnly: true);
    }

    private async Task<BootstrapAepSelectionCatalogue> BrowseSelectionAsync(BootstrapApplicationTarget? target,
        AepDeclarativeCatalogueInventory? inventory, AepCatalogueInstallationPin? installation, AepProvisionalInstallationPin? stage,
        Func<AepDeclarativeCatalogueRelease, AepCatalogueFilePin, CancellationToken, Task<byte[]>> read, CancellationToken cancellationToken)
    {
        if (inventory is null) return new([], []);
        BootstrapAepInstallationPin? enrolled = installation is null ? null : new(installation.ExtensionId, installation.ExtensionVersion,
            installation.InstanceId, new(installation.RegistrationUid, installation.RegistrationGeneration, installation.RegistrationETag),
            new(installation.EnrollmentUid, installation.EnrollmentGeneration, installation.EnrollmentETag));
        var units = new List<BootstrapCatalogUnitPin>();
        var profiles = new List<BootstrapAepProfilePreviewRequest>();
        foreach (var release in inventory.Catalogues.OrderBy(value => value.Namespace, StringComparer.Ordinal)
            .ThenBy(value => value.Version, StringComparer.Ordinal))
        {
            var digest = AepDeclarativeCatalogueProtocol.ReleaseDigest(release);
            BootstrapAepCataloguePin? installedPin = enrolled is null ? null : new(enrolled, release.Namespace, release.Version, digest);
            BootstrapProvisionalAepCataloguePin? stagedPin = stage is null ? null : new(stage, release.Namespace, release.Version, digest);
            foreach (var profile in release.Profiles.OrderBy(value => value.Name, StringComparer.Ordinal)
                .ThenBy(value => value.Version, StringComparer.Ordinal).ThenBy(value => value.Locale, StringComparer.Ordinal))
            {
                profiles.Add(new(target, installedPin is null ? null : new(installedPin, profile.Name, profile.Version, profile.Locale, profile.Digest),
                    stagedPin is null ? null : new(stagedPin, profile.Name, profile.Version, profile.Locale, profile.Digest)));
            }
            if (release.ManifestIndex is null) continue;
            var index = await Catalogue(inventory.ExtensionId, release, read).BrowseAsync(cancellationToken);
            units.AddRange(index.Entries.Select(entry => new BootstrapCatalogUnitPin(new(index.Pin.Identity, entry.Identity),
                index.Pin.IndexDigest, entry.ContentDigest, entry.CanonicalDigest)
            { Aep = installedPin, ProvisionalAep = stagedPin }));
        }
        return new(units.AsReadOnly(), profiles.AsReadOnly());
    }

    public IResourceManifestCatalog OpenManifestCatalogue(AepCatalogueSelection selection) => new ManifestCatalogue(this, selection);

    public Task<AepProvisionalCatalogueOverview> BrowseProvisionalAsync(RequestContext context, Guid stageId, CancellationToken cancellationToken) =>
        ProvisionalEnrollments().BrowseProvisionalAsync(context, stageId, cancellationToken);

    public IResourceManifestCatalog OpenProvisionalManifestCatalogue(RequestContext context, AepProvisionalCatalogueSelection selection) =>
        new ProvisionalManifestCatalogue(this, context, selection);

    public Task<AepDeclarativeCatalogueRelease> VerifyProvisionalAsync(RequestContext context, AepProvisionalCatalogueSelection selection,
        CancellationToken cancellationToken) => ReadProvisionalSelectionAsync(context, selection, (_, release, _) => Task.FromResult(release), cancellationToken);

    internal Task<(AepCatalogueProfilePin Pin, LoadedBootstrapProfile Native, IReadOnlyList<AepCatalogueProfileFile> Files, string? ManifestIndexDigest)>
        ReadProvisionalProfileSnapshotAsync(RequestContext context, AepProvisionalCatalogueSelection selection, AepCatalogueProfileIdentity profile,
            long remainingBytes, CancellationToken cancellationToken) => ReadProvisionalSelectionAsync(context, selection,
            (client, catalogue, token) => ReadProfileSnapshotAsync(catalogue, profile, remainingBytes, client.ReadProfileFileAsync, token), cancellationToken);

    public async Task<AepCatalogueProfile> ReadProfileAsync(AepCatalogueSelection selection, AepCatalogueProfileIdentity profile,
        CancellationToken cancellationToken) =>
        (await ReadProfileSnapshotAsync(selection, profile, AepDeclarativeCatalogueProtocol.MaximumPublicationBytes, cancellationToken)).Publication;

    internal Task<(AepCatalogueProfile Publication, LoadedBootstrapProfile Native, string? ManifestIndexDigest)> ReadProfileSnapshotAsync(
        AepCatalogueSelection selection, AepCatalogueProfileIdentity profile, long remainingBytes,
        CancellationToken cancellationToken) => ReadSelectionAsync(selection, async (client, catalogue, token) =>
        {
            var (pin, loaded, files, manifestIndexDigest) = await ReadProfileSnapshotAsync(catalogue, profile, remainingBytes,
                client.ReadDeclarativeProfileFileAsync, token);
            return (new AepCatalogueProfile(selection, pin, loaded.Summary,
                loaded.Resources.Select(value => value.Resource).ToArray(), files), loaded, manifestIndexDigest);
        }, cancellationToken);

    private static async Task<(AepCatalogueProfilePin Pin, LoadedBootstrapProfile Native, IReadOnlyList<AepCatalogueProfileFile> Files, string? ManifestIndexDigest)>
        ReadProfileSnapshotAsync(AepDeclarativeCatalogueRelease catalogue, AepCatalogueProfileIdentity profile, long remainingBytes,
            Func<AepDeclarativeCatalogueRelease, AepCatalogueProfilePin, AepCatalogueFilePin, CancellationToken, Task<byte[]>> read,
            CancellationToken cancellationToken)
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
            var content = await read(catalogue, pin, file, cancellationToken);
            contentByPath.Add(file.Path, content);
            files.Add(new(file, content));
        }
        var loaded = BootstrapProfileCatalog.ReadPinnedFiles(pin.Name, contentByPath, cancellationToken);
        if (loaded.Summary.Version != pin.Version)
            throw Failure("aep_profile_version_mismatch", "The native Bootstrap descriptor has a different profile version.");
        foreach (var resource in loaded.Resources)
            RequireEligibleKind(resource.Resource.Kind);
        return (pin, loaded, files.AsReadOnly(), catalogue.ManifestIndex?.Digest);
    }

    private Task<T> ReadProvisionalSelectionAsync<T>(RequestContext context, AepProvisionalCatalogueSelection selection,
        Func<AepProvisionalCatalogueClient, AepDeclarativeCatalogueRelease, CancellationToken, Task<T>> read, CancellationToken cancellationToken) =>
        ProvisionalEnrollments().ReadProvisionalCatalogueAsync(context, selection.Installation.StageId, selection.Installation,
            async (pin, client, token) =>
            {
                var inventory = await AepEnrollmentService.GetProvisionalInventoryAsync(pin, client, token);
                return await read(client, ExactRelease(inventory, selection.Namespace, selection.Version, selection.Digest), token);
            }, cancellationToken);

    private AepEnrollmentService ProvisionalEnrollments() => provisionalEnrollments
        ?? throw Failure("provisional_catalogue_unsupported", "Provisional AEP enrollment is unavailable.");

    private Task<T> ReadSelectionAsync<T>(AepCatalogueSelection selection,
        Func<AepClient, AepDeclarativeCatalogueRelease, CancellationToken, Task<T>> read, CancellationToken cancellationToken) =>
        ReadAsync(new() { Id = selection.Installation.ExtensionId, InstanceId = selection.Installation.InstanceId },
            selection.Installation.ConsumerScope, selection.Installation, (client, _, _, inventory, token) =>
            {
                return read(client, ExactRelease(inventory, selection.Namespace, selection.Version, selection.Digest), token);
            }, cancellationToken);

    internal Task<(ExtensionRegistrationResource Registration, AepManifest? Runtime)> ReadManagementAuthorityAsync(
        AepCatalogueSelection selection, bool readRuntime, CancellationToken cancellationToken) =>
        ReadAsync(new() { Id = selection.Installation.ExtensionId, InstanceId = selection.Installation.InstanceId },
            selection.Installation.ConsumerScope, selection.Installation, async (client, registration, installed, inventory, token) =>
            {
                _ = ExactRelease(inventory, selection.Namespace, selection.Version, selection.Digest);
                if (registration.ScopeRef != installed.ConsumerScope)
                    throw Failure("aep_catalogue_installation_changed", "The managing installation must own the exact target scope.");
                var runtime = readRuntime ? await client.GetManifestAsync(token) : null;
                if (runtime is not null && runtime.Extension.Version != installed.ExtensionVersion)
                    throw Failure("aep_catalogue_installation_changed", "The runtime descriptor differs from the pinned extension release.");
                return (registration, runtime);
            }, cancellationToken);

    private static AepDeclarativeCatalogueRelease ExactRelease(AepDeclarativeCatalogueInventory? inventory, string ns, string version, string digest) =>
        inventory?.Catalogues.SingleOrDefault(value => value.Namespace == ns && value.Version == version
            && AepDeclarativeCatalogueProtocol.ReleaseDigest(value) == digest)
        ?? throw Failure("aep_catalogue_unavailable", "The selected AEP catalogue release is unavailable.");

    private Task<T> ReadAsync<T>(BootstrapExtensionSelector selection, ResourceScopeRef consumer, AepCatalogueInstallationPin? expected,
        Func<AepClient, ExtensionRegistrationResource, AepCatalogueInstallationPin, AepDeclarativeCatalogueInventory?, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken, bool listedOnly = false) => scopes.WriteAsync(ExtensionKinds.ExtensionRegistration, consumer,
            AuthorizationPermissions.ResourcesRead, async token =>
            {
                var (registration, enrollment) = await extensions.ResolveInstallationAsync(selection, consumer, token);
                var stored = registration.Value;
                if (stored.Definition.AuthenticationMode != AepTransportAuthenticationMode.StaticBearer
                    || stored.Definition.Credential is null || stored.Uid == Guid.Empty || enrollment.Value.Uid == Guid.Empty)
                    throw Failure("aep_catalogue_authentication_required", "An enrolled installation with an authorized credential is required.");
                if (listedOnly && lifecycle is not null
                    && (await lifecycle.FindUnlistedAsync([stored.Uid, enrollment.Value.Uid], token)).Count != 0)
                    throw Failure("aep_catalogue_installation_unavailable", "The enrolled installation is unavailable for new catalogue selection.");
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
                return await read(client, stored, actual, inventory, deadline.Token);
            }, cancellationToken);

    private ResourceManifestCatalog Catalogue(string extensionId, AepDeclarativeCatalogueRelease release,
        Func<AepDeclarativeCatalogueRelease, AepCatalogueFilePin, CancellationToken, Task<byte[]>> read)
    {
        var index = release.ManifestIndex
            ?? throw Failure("aep_catalogue_manifest_index_unavailable", "The pinned AEP catalogue release has no native manifest index.");
        return new(manifests, $"aep.{extensionId}", index.Path, (path, limit, token) =>
        {
            var file = release.ManifestFiles.SingleOrDefault(value => value.Path == path && value.Length <= limit)
                ?? throw Failure("aep_catalogue_manifest_file_unavailable", "A pinned native manifest file is unavailable within its limit.");
            return read(release, file, token);
        });
    }

    private static AepProtocolException Failure(string code, string message) => new(code, message);

    private static void RequireEligibleKind(string kind)
    {
        if (kind == ExtensionKinds.ExtensionEnrollmentPolicy)
            throw Failure("aep_catalogue_administrator_policy_required", "An administrator must supply extension enrollment policies outside the AEP catalogue.");
    }

    private sealed class ManifestCatalogue(AepDeclarativeCatalogueReader owner, AepCatalogueSelection selection) : IResourceManifestCatalog
    {
        public Task<ResourceManifestCatalogIndex> BrowseAsync(CancellationToken cancellationToken) =>
            owner.ReadSelectionAsync(selection, (client, release, token) =>
                owner.Catalogue(selection.Installation.ExtensionId, release, client.ReadDeclarativeManifestFileAsync).BrowseAsync(token), cancellationToken);

        public Task<CatalogResourceManifest> GetAsync(ResourceManifestCatalogPin catalogue, ResourceManifestIdentity identity,
            CancellationToken cancellationToken)
        {
            RequireEligibleKind(identity.Kind);
            return owner.ReadSelectionAsync(selection, (client, release, token) =>
                owner.Catalogue(selection.Installation.ExtensionId, release, client.ReadDeclarativeManifestFileAsync).GetAsync(catalogue, identity, token), cancellationToken);
        }
    }

    private sealed class ProvisionalManifestCatalogue(AepDeclarativeCatalogueReader owner, RequestContext context, AepProvisionalCatalogueSelection selection)
        : IResourceManifestCatalog
    {
        public Task<ResourceManifestCatalogIndex> BrowseAsync(CancellationToken cancellationToken) =>
            owner.ReadProvisionalSelectionAsync(context, selection, (client, release, token) =>
                owner.Catalogue(selection.Installation.ExtensionId, release, client.ReadManifestFileAsync).BrowseAsync(token), cancellationToken);

        public Task<CatalogResourceManifest> GetAsync(ResourceManifestCatalogPin catalogue, ResourceManifestIdentity identity,
            CancellationToken cancellationToken)
        {
            RequireEligibleKind(identity.Kind);
            return owner.ReadProvisionalSelectionAsync(context, selection, (client, release, token) =>
                owner.Catalogue(selection.Installation.ExtensionId, release, client.ReadManifestFileAsync).GetAsync(catalogue, identity, token), cancellationToken);
        }
    }
}
