using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Tools.Mcp;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class AepOptionSetVersionRegistry(IResourceStore resources, IResourceLifecycleStore lifecycle,
    IResourceScopeOperations scopes, IRequestContextScopeFactory requests,
    IHttpClientFactory clients, ISecretResolver secrets, AepTransportSecurityOptions transport)
    : IAepOptionSetVersionRegistry, IAepOptionSetLifecycle
{
    private const int MaximumVersions = 512;
    private const string Kind = ResourceLifecycleKinds.AepOptionSetVersion;
    private static readonly ResourceScopeRef Instance = ResourceScopeRef.Instance;

    public Task<IReadOnlyList<AepObservedOptionSetVersion>> ListAsync(ScopedResourceAddress registration, string extensionId, Guid instanceId,
        CancellationToken cancellationToken) => InOwnerAsync(registration.ScopeRef, async token =>
        {
            var (owner, enrollment) = await ResolveAsync(registration, extensionId, instanceId, token);
            return await ListCoreAsync(Stamp(owner, enrollment), token);
        }, cancellationToken);

    public Task<IReadOnlyList<AepObservedOptionSetVersion>> ObserveAsync(ScopedResourceAddress registration, string extensionId, Guid instanceId,
        CancellationToken cancellationToken) => InOwnerAsync(registration.ScopeRef, async token =>
        {
            var (owner, enrollment) = await ResolveAsync(registration, extensionId, instanceId, token);
            return await ObserveCoreAsync(owner.Value, Stamp(owner, enrollment), token);
        }, cancellationToken);

    private async Task<IReadOnlyList<AepObservedOptionSetVersion>> ListCoreAsync(InstallationStamp stamp, CancellationToken token)
    {
        var rows = await ReadRowsAsync(stamp, token);
        foreach (var row in rows)
            if (!SameRevision(row.Value.Definition.Installation, stamp)) throw Changed();
        return await PresentAsync(rows.Where(row => row.Value.Definition.Available), token);
    }

    private async Task<IReadOnlyList<AepObservedOptionSetVersion>> ObserveCoreAsync(ExtensionRegistrationResource registration,
        InstallationStamp stamp, CancellationToken token)
    {
        Dictionary<string, OptionVersion> observed;
        try { observed = await ObservePublisherAsync(registration, stamp, token); }
        catch (Exception exception) when (exception is HttpRequestException or AepProtocolException or ToolResolutionException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            throw new ResourceLifecycleException("aep_option_set_observation_unavailable", "The authenticated AEP option catalogue is unavailable.");
        }
        var retained = (await ReadRowsAsync(stamp, token)).ToDictionary(row => row.Value.Name, StringComparer.Ordinal);
        if (retained.Keys.Union(observed.Keys, StringComparer.Ordinal).Count() > MaximumVersions) throw Limit();
        foreach (var (name, row) in retained)
        {
            if (!SamePeer(row.Value.Definition.Installation, stamp)) throw Changed();
            if (observed.TryGetValue(name, out var item)
                && (row.Value.Definition.Identity with { ExtensionVersion = item.Identity.ExtensionVersion }) != item.Identity) throw Changed();
        }
        await RequireCurrentInstallationAsync(stamp, token);
        foreach (var (name, row) in retained)
        {
            var previous = row.Value.Definition;
            var next = observed.Remove(name, out var current) ? current : previous with { Available = false, Installation = stamp };
            if (previous != next)
                _ = await resources.PutExactAsync(stamp.Owner, row.Value with { Generation = checked(row.Value.Generation + 1), Definition = next },
                    row.ETag, false, token);
        }
        foreach (var (name, item) in observed)
            _ = await resources.PutExactAsync(stamp.Owner, new AepOptionSetVersionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = Kind,
                ScopeRef = stamp.Owner,
                Metadata = new() { Namespace = NamespaceOf(stamp.RegistrationUid), Name = name },
                Generation = 1,
                Definition = item
            }, null, true, token);
        await RequireCurrentInstallationAsync(stamp, token);
        return await ListCoreAsync(stamp, token);
    }

    public async Task<ResourceLifecycleSnapshot?> FindAsync(Guid registrationUid, string contributionKind, string contributionId,
        string optionScope, string optionSet, string version, string schemaDigest, CancellationToken cancellationToken)
    {
        if (registrationUid == Guid.Empty) return null;
        // The native consumer authorized this exact registration before requesting its adoption overlay.
        using var system = requests.PushSystem();
        var registration = await resources.GetByUidAsync<ExtensionRegistrationResource>(registrationUid, cancellationToken);
        if (registration?.Value is not { Kind: ExtensionKinds.ExtensionRegistration, ScopeRef: { } owner }) return null;
        var address = new ScopedResourceAddress(owner, NamespaceOf(registrationUid), Kind,
            NameOf(contributionKind, contributionId, optionScope, optionSet, version));
        var stored = await resources.GetExactAsync<AepOptionSetVersionResource>(address, cancellationToken);
        if (stored is null) return null;
        var definition = stored.Value.Definition;
        if (!definition.Available || definition.Identity.RegistrationUid != registrationUid || definition.Installation.Owner != owner
            || definition.Identity.SchemaDigest != schemaDigest) throw Changed();
        await RequireCurrentInstallationAsync(definition.Installation, cancellationToken);
        return await ReadStateAsync(stored.Value, cancellationToken);
    }

    public sealed class IdentityContributor(IResourceStore resources, IResourceScopeOperations scopes, IRequestContextScopeFactory requests)
        : IResourceIdentityContributor
    {
        public Task<ResourceIdentitySnapshot?> GetIdentityByUidAsync(Guid uid, CancellationToken cancellationToken) =>
            Task.FromResult<ResourceIdentitySnapshot?>(null);

        public Task<IReadOnlyList<ResourceInventoryEntry>> ListExactInventoryAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ResourceInventoryEntry>>([]);

        public async Task<ResourceLifecycleIdentity?> GetLifecycleIdentityAsync(Guid uid, string? version, CancellationToken cancellationToken)
        {
            if (uid == Guid.Empty) return null;
            var identity = await resources.GetIdentityByUidAsync(uid, cancellationToken);
            if (identity is not { Kind: Kind } || (!scopes.IsSystemContext && scopes.CurrentScopeRef != identity.ScopeRef)) return null;
            var stored = await resources.GetExactAsync<AepOptionSetVersionResource>(new(identity.ScopeRef, identity.Namespace, Kind, identity.Name), cancellationToken);
            if (stored?.Value.Uid != uid || stored.ETag != identity.ETag || !stored.Value.Definition.Available) return null;
            var definition = stored.Value.Definition;
            if (version != definition.Identity.Version || definition.Installation.Owner != identity.ScopeRef
                || !await IsCurrentInstallationAsync(resources, requests, definition.Installation, cancellationToken)) return null;
            return new(identity with { Version = version }, stored.Value.Governance, version, definition.PublisherDeprecated);
        }
    }

    private async Task<Dictionary<string, OptionVersion>> ObservePublisherAsync(ExtensionRegistrationResource registration,
        InstallationStamp stamp, CancellationToken cancellationToken)
    {
        using var http = clients.CreateClient(AepDeclarativeCatalogueReader.HttpClientName);
        http.BaseAddress = registration.Definition.Endpoint;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout);
        var client = new AepClient(http, AepExtensionCredentials.Create(registration, secrets), transport, stamp.ExtensionId);
        var manifest = await client.DiscoverAsync(deadline.Token);
        if (!Bounded(manifest.Extension.Version, 256)) throw InvalidDescriptor();
        var catalogue = await client.GetConfigurationAsync(deadline.Token);
        if ((await client.DiscoverAsync(deadline.Token)).Extension != manifest.Extension) throw Changed();

        var result = new Dictionary<string, OptionVersion>(StringComparer.Ordinal);
        foreach (var set in catalogue.OptionSets)
        {
            var known = set.ContributionKind switch
            {
                AepContributionKinds.ModelProvider when set.Scope == AepOptionScopes.ModelProfile =>
                    manifest.Contributions.ModelProviders.Any(provider => SameContribution(provider.Id, set.ContributionId)),
                AepContributionKinds.SourceProvider when set.Scope == AepOptionScopes.SourceChannel =>
                    (manifest.Contributions.SourceProviders ?? []).Any(provider => SameContribution(provider.Id, set.ContributionId)),
                _ => false
            };
            if (!known || !Bounded(set.Id, 256) || !Bounded(set.ContributionId, 256)
                || !set.Versions.Any(version => version.Version == set.PreferredVersion)) throw InvalidDescriptor();
            foreach (var version in set.Versions)
            {
                if (!Bounded(version.Version, 128) || version.Schema.ValueKind != JsonValueKind.Object
                    || version.SchemaDigest != AepSchemaDigest.Compute(version.Schema)) throw InvalidDescriptor();
                var identity = new AepOptionSetVersionIdentity(stamp.RegistrationUid, stamp.EnrollmentUid, stamp.InstanceId,
                    stamp.ExtensionId, manifest.Extension.Version, set.ContributionKind, set.ContributionId.ToUpperInvariant(), set.Scope,
                    set.Id, version.Version, version.SchemaDigest);
                if (!result.TryAdd(NameOf(set.ContributionKind, set.ContributionId, set.Scope, set.Id, version.Version),
                    new(identity, stamp, version.Deprecated))) throw InvalidDescriptor();
                if (result.Count > MaximumVersions) throw Limit();
            }
        }
        return result;
    }

    private async Task<(StoredResource<ExtensionRegistrationResource> Registration, StoredResource<AepEnrollmentRequestResource> Enrollment)>
        ResolveAsync(ScopedResourceAddress address, string extensionId, Guid instanceId, CancellationToken cancellationToken)
    {
        if (address.Kind != ExtensionKinds.ExtensionRegistration || instanceId == Guid.Empty || !Bounded(extensionId, 256)) throw Changed();
        var registration = await resources.GetExactAsync<ExtensionRegistrationResource>(address, cancellationToken);
        if (registration is null || registration.Value.ScopeRef != address.ScopeRef || !IsAuthenticated(registration.Value)
            || registration.Value.Definition.ExpectedExtensionId != extensionId) throw Changed();
        var enrollment = await ReadEnrollmentAsync(resources, requests, instanceId, cancellationToken);
        if (enrollment is null || enrollment.Value.Definition.InstanceId != instanceId || enrollment.Value.Definition.ExtensionId != extensionId
            || enrollment.Value.Definition.State != AepEnrollmentState.Available
            || !BootstrapExtensionReferenceResolver.MatchesInstallation(enrollment.Value.Definition, registration.Value)) throw Changed();
        return (registration, enrollment);
    }

    private Task<T> InOwnerAsync<T>(ResourceScopeRef owner, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        if (scopes.CurrentScopeRef != owner) throw new ResourceScopeAccessDeniedException(owner);
        return scopes.WriteAsync(Kind, owner, AuthorizationPermissions.ResourcesWrite, operation, cancellationToken);
    }

    private static InstallationStamp Stamp(StoredResource<ExtensionRegistrationResource> registration, StoredResource<AepEnrollmentRequestResource> enrollment) =>
        new(registration.Value.Uid, registration.ETag, enrollment.Value.Uid, enrollment.ETag, enrollment.Value.Definition.InstanceId,
            enrollment.Value.Definition.ExtensionId, enrollment.Value.Definition.ExtensionVersion,
            registration.Value.ScopeRef == Instance ? null : registration.Value.ScopeRef,
            registration.Value.Definition.Endpoint.AbsoluteUri.TrimEnd('/'));

    private async Task RequireCurrentInstallationAsync(InstallationStamp stamp, CancellationToken cancellationToken)
    {
        if (!await IsCurrentInstallationAsync(resources, requests, stamp, cancellationToken)) throw Changed();
    }

    private static async Task<bool> IsCurrentInstallationAsync(IResourceStore resources, IRequestContextScopeFactory requests,
        InstallationStamp stamp, CancellationToken cancellationToken)
    {
        var registration = await resources.GetByUidAsync<ExtensionRegistrationResource>(stamp.RegistrationUid, cancellationToken);
        if (registration is null || registration.ETag != stamp.RegistrationETag || !IsAuthenticated(registration.Value)
            || registration.Value.ScopeRef != stamp.Owner) return false;
        var enrollment = await ReadEnrollmentAsync(resources, requests, stamp.InstanceId, cancellationToken);
        return enrollment?.Value.Uid == stamp.EnrollmentUid && enrollment.ETag == stamp.EnrollmentETag
            && enrollment.Value.Definition.State == AepEnrollmentState.Available && SameRevision(stamp, Stamp(registration, enrollment))
            && BootstrapExtensionReferenceResolver.MatchesInstallation(enrollment.Value.Definition, registration.Value);
    }

    private static async Task<StoredResource<AepEnrollmentRequestResource>?> ReadEnrollmentAsync(IResourceStore resources,
        IRequestContextScopeFactory requests, Guid instanceId, CancellationToken cancellationToken)
    {
        using var system = requests.PushSystem();
        return await resources.GetExactAsync<AepEnrollmentRequestResource>(new(Instance, ResourceNamespace.Default,
            ExtensionKinds.AepEnrollmentRequest, instanceId.ToString("N")), cancellationToken);
    }

    private async Task<IReadOnlyList<StoredResource<AepOptionSetVersionResource>>> ReadRowsAsync(InstallationStamp stamp, CancellationToken cancellationToken)
    {
        var rows = await resources.ListExactAsync<AepOptionSetVersionResource>(stamp.Owner, NamespaceOf(stamp.RegistrationUid), Kind, 0, MaximumVersions + 1, cancellationToken);
        return rows.Count <= MaximumVersions ? rows : throw Limit();
    }

    private async Task<IReadOnlyList<AepObservedOptionSetVersion>> PresentAsync(IEnumerable<StoredResource<AepOptionSetVersionResource>> rows,
        CancellationToken cancellationToken)
    {
        var result = new List<AepObservedOptionSetVersion>();
        foreach (var row in rows)
        {
            var current = await ReadStateAsync(row.Value, cancellationToken);
            result.Add(new(row.Value.Uid, current.State.Target.Address, row.Value.Definition.Identity, current.PublisherDeprecated,
                current.State.IsListed, current.State.IsDeprecated, current.ETag));
        }
        return result;
    }

    private async Task<ResourceLifecycleSnapshot> ReadStateAsync(AepOptionSetVersionResource resource, CancellationToken cancellationToken)
    {
        var target = new ResourceLifecycleTarget(resource.Uid, new(resource.Definition.Installation.Owner, resource.Namespace, Kind, resource.Name), resource.Definition.Identity.Version);
        var stored = await lifecycle.GetAsync(target, cancellationToken) ?? new(new(target), null);
        return stored with
        {
            PublisherDeprecated = resource.Definition.PublisherDeprecated,
            State = resource.Definition.PublisherDeprecated ? stored.State with { IsDeprecated = true } : stored.State
        };
    }

    private static bool SameRevision(InstallationStamp retained, InstallationStamp current) =>
        retained with { Endpoint = retained.Endpoint ?? current.Endpoint } == current;

    private static bool SamePeer(InstallationStamp retained, InstallationStamp current) => retained.Endpoint is null
        ? SameRevision(retained, current)
        : retained with
        {
            RegistrationETag = current.RegistrationETag,
            EnrollmentETag = current.EnrollmentETag,
            ExtensionVersion = current.ExtensionVersion
        } == current;

    private static bool IsAuthenticated(ExtensionRegistrationResource registration) => registration is
    {
        Kind: ExtensionKinds.ExtensionRegistration, ScopeRef: not null,
        Definition:
        {
            Enabled: true, AuthenticationMode: AepTransportAuthenticationMode.StaticBearer, Credential: not null,
            Endpoint: { IsAbsoluteUri: true } endpoint
        }
    }
        && endpoint.Scheme is "http" or "https" && endpoint.UserInfo.Length == 0 && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0;

    private static bool SameContribution(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static bool Bounded(string value, int limit) => !string.IsNullOrWhiteSpace(value) && value.Length <= limit;
    private static ResourceNamespace NamespaceOf(Guid registrationUid) => new($"aep-{registrationUid:N}");
    private static string NameOf(string kind, string contribution, string scope, string set, string version) => "options-" +
        ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(new[] { kind, contribution.ToUpperInvariant(), scope, set, version }));

    private static ResourceLifecycleException Changed() => new("aep_option_set_attestation_changed", "The exact AEP option contract or installation has changed.");
    private static ResourceLifecycleException Limit() => new("aep_option_set_attestation_limit", "The AEP installation exceeds its retained option version limit.");
    private static ResourceLifecycleException InvalidDescriptor() => new("aep_option_set_descriptor_invalid", "The AEP installation returned invalid option versions.");

    private sealed record InstallationStamp(Guid RegistrationUid, string RegistrationETag, Guid EnrollmentUid, string EnrollmentETag,
        Guid InstanceId, string ExtensionId, string ExtensionVersion, ResourceScopeRef? RegistrationOwner = null, string? Endpoint = null)
    {
        [JsonIgnore]
        public ResourceScopeRef Owner => RegistrationOwner ?? Instance;
    }
    private sealed record OptionVersion(AepOptionSetVersionIdentity Identity, InstallationStamp Installation, bool PublisherDeprecated, bool Available = true);
    private sealed record AepOptionSetVersionResource : Resource
    {
        public OptionVersion Definition { get; init; } = null!;
    }
}
