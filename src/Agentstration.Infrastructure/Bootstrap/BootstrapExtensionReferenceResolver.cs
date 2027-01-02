using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Bootstrap;

public interface IBootstrapContributionResourceResolver
{
    string Kind { get; }
    Task<BootstrapResolvedReference> ResolveAsync(
        ExtensionRegistrationResource registration, BootstrapContributionSelector selector, CancellationToken cancellationToken);
}

public sealed class BootstrapExtensionReferenceResolver(
    IResourceStore store,
    IEnumerable<IBootstrapContributionResourceResolver> contributions) : IBootstrapExtensionReferenceResolver
{
    private const int MaximumResolutionRows = 1000;

    public async Task<BootstrapResolvedReference> ResolveExtensionAsync(
        BootstrapExtensionSelector selector, ResourceScopeRef consumerScope, CancellationToken cancellationToken)
    {
        var (registration, enrollment) = await RegistrationAsync(selector, consumerScope, cancellationToken);
        var resolved = Resolved(registration.Value, registration.ETag);
        return enrollment is null ? resolved : resolved with
        {
            Fingerprint = $"{resolved.Fingerprint}:{RevisionFingerprint(enrollment.Value, enrollment.ETag)}"
        };
    }

    public async Task<BootstrapResolvedReference> ResolveContributionAsync(
        BootstrapContributionSelector selector, ResourceScopeRef consumerScope, CancellationToken cancellationToken)
    {
        var (registration, enrollment) = await RegistrationAsync(new() { Id = selector.ExtensionId, InstanceId = selector.InstanceId },
            consumerScope, cancellationToken);
        var resolver = contributions.SingleOrDefault(value => value.Kind == selector.Kind)
            ?? throw new BootstrapDependencyException("contribution_kind_unsupported", $"Bootstrap cannot resolve extension contribution kind '{selector.Kind}'.");
        var resolved = await resolver.ResolveAsync(registration.Value, selector, cancellationToken);
        var installationFingerprint = enrollment is null
            ? $"{registration.Value.Uid:D}:{registration.ETag}"
            : $"{RevisionFingerprint(registration.Value, registration.ETag)}:{RevisionFingerprint(enrollment.Value, enrollment.ETag)}";
        return resolved with { Fingerprint = $"{installationFingerprint}:{resolved.Fingerprint}" };
    }

    internal async Task<(StoredResource<ExtensionRegistrationResource> Registration, StoredResource<AepEnrollmentRequestResource> Enrollment)>
        ResolveInstallationAsync(BootstrapExtensionSelector selector, ResourceScopeRef consumerScope, CancellationToken cancellationToken)
    {
        if (selector.InstanceId is null)
            throw new BootstrapDependencyException("extension_selector_invalid", "Choose an exact enrolled extension installation.");
        var (registration, enrollment) = await RegistrationAsync(selector, consumerScope, cancellationToken);
        return (registration, enrollment!);
    }

    private async Task<(StoredResource<ExtensionRegistrationResource> Registration, StoredResource<AepEnrollmentRequestResource>? Enrollment)> RegistrationAsync(
        BootstrapExtensionSelector selector, ResourceScopeRef consumerScope, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(selector.Id) || selector.Id.Length > 256 || selector.InstanceId == Guid.Empty)
            throw new BootstrapDependencyException("extension_selector_invalid", "A public extension selector requires a bounded ID and a valid optional installation ID.");
        var visible = await ReadResolutionWindowAsync((skip, take) =>
            store.ListVisibleAsync<ExtensionRegistrationResource>(consumerScope,
                ExtensionKinds.ExtensionRegistration, skip, take, cancellationToken));
        var candidates = visible
            .Where(value => value.Value.Definition.Enabled
                && value.Value.Definition.ExpectedExtensionId == selector.Id).ToArray();
        var requests = await ReadResolutionWindowAsync((skip, take) =>
            store.ListExactAsync<AepEnrollmentRequestResource>(ResourceScopeRef.Instance,
                ExtensionKinds.AepEnrollmentRequest, skip, take, cancellationToken));
        StoredResource<AepEnrollmentRequestResource>? enrollment = null;
        if (selector.InstanceId is { } instanceId)
        {
            // Both AEP enrollment modes persist the request at this instance-owned address.
            var requestName = instanceId.ToString("N");
            enrollment = requests.SingleOrDefault(value => value.Value.Namespace.IsDefault && value.Value.Name == requestName);
            if (enrollment is not { Value.Definition: { } definition }
                || definition.InstanceId != instanceId || definition.ExtensionId != selector.Id
                || definition.State != AepEnrollmentState.Available)
                candidates = [];
            else
                candidates = candidates.Where(candidate => MatchesInstallation(definition, candidate.Value)).ToArray();
        }
        else
        {
            if (candidates.Length > 1)
                throw new BootstrapDependencyException("extension_ambiguous", $"Extension '{selector.Id}' has several visible installations; select instanceId explicitly.");
            candidates = candidates.Where(candidate =>
            {
                var enrolled = requests.Where(value => MatchesRegistration(value.Value.Definition, candidate.Value)
                    && value.Value.Definition.ExtensionId == selector.Id).ToArray();
                return enrolled.Length == 0 || enrolled.Any(value => value.Value.Definition.State == AepEnrollmentState.Available);
            }).ToArray();
        }
        return candidates.Length switch
        {
            1 => (candidates[0], enrollment),
            0 => throw new BootstrapDependencyException("extension_unavailable", $"Required extension '{selector.Id}' installation '{selector.InstanceId}' is not available from '{consumerScope}'."),
            _ => throw new BootstrapDependencyException("extension_ambiguous", $"Extension '{selector.Id}' has several visible installations; select instanceId explicitly.")
        };
    }

    private static bool MatchesRegistration(AepEnrollmentRequestProperties enrollment, ExtensionRegistrationResource registration) =>
        enrollment.RegistrationName == registration.Name && enrollment.TargetScopeRef == registration.ScopeRef;

    internal static bool MatchesInstallation(AepEnrollmentRequestProperties enrollment, ExtensionRegistrationResource registration) =>
        registration.Namespace.IsDefault && enrollment.TargetScopeRef is not null && MatchesRegistration(enrollment, registration)
        && enrollment.EnrollmentMode is AepEnrollmentMode.PairingCode or AepEnrollmentMode.SharedKeyFile
        && enrollment.EnrollmentMode == registration.Definition.EnrollmentMode
        // AEP registration and request writers can differ in their use of a trailing slash.
        && enrollment.Endpoint is { IsAbsoluteUri: true } endpoint
        && registration.Definition.Endpoint is { IsAbsoluteUri: true } registeredEndpoint
        && string.Equals(endpoint.AbsoluteUri.TrimEnd('/'), registeredEndpoint.AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal);

    private static async Task<IReadOnlyList<StoredResource<T>>> ReadResolutionWindowAsync<T>(
        Func<int, int, Task<IReadOnlyList<StoredResource<T>>>> readPage) where T : Resource
    {
        var rows = await readPage(0, MaximumResolutionRows);
        if (rows.Count < MaximumResolutionRows) return rows;
        if (rows.Count > MaximumResolutionRows)
            throw new BootstrapDependencyException("extension_resolution_limit", "Bootstrap extension resolution exceeds its bounded candidate window.");

        // Both stores cap page sizes at one thousand. Overlap the last row to
        // detect overflow and reject an inconsistent boundary between reads.
        var boundary = await readPage(MaximumResolutionRows - 1, 2);
        if (boundary.Count > 1)
            throw new BootstrapDependencyException("extension_resolution_limit", "Bootstrap extension resolution exceeds its bounded candidate window.");
        if (boundary.Count != 1 || boundary[0].Value.Uid != rows[^1].Value.Uid
            || !string.Equals(boundary[0].ETag, rows[^1].ETag, StringComparison.Ordinal))
            throw new BootstrapDependencyException("extension_resolution_limit", "Bootstrap extension resolution could not confirm a complete candidate window.");
        return rows;
    }

    internal static BootstrapResolvedReference Resolved(Resource resource, string revision) => new(
        new(resource.Name, resource.ScopeRef, resource.Namespace), RevisionFingerprint(resource, revision));

    private static string RevisionFingerprint(Resource resource, string revision) =>
        $"{resource.Uid:D}:{resource.Generation}:{revision}";

    internal sealed class VerifiedCatalogInstallation
    {
        private VerifiedCatalogInstallation(Guid instanceId, ResourceScopeRef target,
            ResourceGovernance authority, string fingerprint)
        {
            InstanceId = instanceId;
            Target = target;
            Authority = authority;
            Fingerprint = fingerprint;
        }

        internal Guid InstanceId { get; }
        internal ResourceScopeRef Target { get; }
        internal ResourceGovernance Authority { get; }
        internal string Fingerprint { get; }

        internal static async Task<VerifiedCatalogInstallation> ResolveAsync(
            BootstrapExtensionReferenceResolver resolver, BootstrapExtensionSelector selector,
            ResourceScopeRef target, CancellationToken cancellationToken)
        {
            if (selector.InstanceId is not { } instanceId || instanceId == Guid.Empty)
                throw new BootstrapDependencyException("extension_selector_invalid", "Catalogue management requires an explicit extension installation ID.");

            var (registration, enrollment) = await resolver.RegistrationAsync(selector, target, cancellationToken);
            if (registration.Value.ScopeRef != target || registration.Value.Uid == Guid.Empty || enrollment is null
                || enrollment.Value.Uid == Guid.Empty)
                throw new BootstrapDependencyException("extension_unavailable", "The verified extension installation is unavailable at the approved target.");

            // Enrollment proves the installation identity. Catalogue version admission needs its own verified evidence.
            var authority = ResourceGovernance.Extension(InstallationReference(registration.Value),
                enrollment.Value.Definition.ExtensionId, version: null);
            var fingerprint = $"{RevisionFingerprint(registration.Value, registration.ETag)}:{RevisionFingerprint(enrollment.Value, enrollment.ETag)}";
            return new(instanceId, target, authority, fingerprint);
        }
    }

    internal static bool IsOwnedBy(Resource resource, ExtensionRegistrationResource registration) =>
        resource.Governance.Origin.Kind == ResourceOriginKind.Extension
        && resource.Governance.Origin.Reference == registration.Definition.ExpectedExtensionId
        && resource.Governance.ManagedBy?.Reference == InstallationReference(registration);

    internal static string InstallationReference(ExtensionRegistrationResource registration) =>
        $"{registration.ScopeRef!.Value.Value}/{registration.Kind}/{registration.Namespace}/{registration.Name}";

    internal static BootstrapDependencyException Missing(BootstrapContributionSelector selector) => new(
        "contribution_unavailable", $"Required {selector.Kind} contribution '{selector.ContributionId}' from extension '{selector.ExtensionId}' is not available with version '{selector.Version}'.");
}
