namespace Agentstration.ResourceManagement.Contracts;

public sealed record ResourceAccessPolicyVersion(ResourceAccessIdentity Resource, string? ETag);
public sealed record ResourceAccessAdministrationCommit(
    IReadOnlyList<ResourceAccessPolicyVersion> ExpectedPolicies,
    IReadOnlyList<ResourceAccessPolicy> Policies,
    ResourceAccessIdentity Parent,
    ResourceCollectionRule? Defaults,
    string? DefaultsETag)
{
    public IReadOnlyList<ResourceAccessIdentity> DeletePolicies { get; init; } = [];
}

/// <summary>Atomically persists a reviewed access draft without changing definitions or activation.</summary>
public interface IResourceAccessAdministrationStore
{
    Task CommitAsync(ResourceAccessAdministrationCommit commit, CancellationToken cancellationToken);
}
