using Agentstration.Resources;

namespace Agentstration.Extensions.Contracts;

public sealed record AepOptionSetVersionIdentity(Guid RegistrationUid, Guid EnrollmentUid, Guid InstanceId,
    string ExtensionId, string ExtensionVersion, string ContributionKind, string ContributionId, string OptionScope,
    string OptionSet, string Version, string SchemaDigest);

public sealed record AepObservedOptionSetVersion(Guid Uid, ScopedResourceAddress Address, AepOptionSetVersionIdentity Identity,
    bool PublisherDeprecated, bool IsListed, bool IsDeprecated, string? LifecycleETag);

public interface IAepOptionSetVersionRegistry
{
    Task<IReadOnlyList<AepObservedOptionSetVersion>> ListAsync(ScopedResourceAddress registration, string extensionId, Guid instanceId,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<AepObservedOptionSetVersion>> ObserveAsync(ScopedResourceAddress registration, string extensionId, Guid instanceId,
        CancellationToken cancellationToken);
}
