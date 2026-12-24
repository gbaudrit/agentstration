namespace Agentstration.ResourceManagement.Contracts;

/// <summary>Local administrative defaults bound to one exact verified collection.</summary>
public sealed record ResourceCollectionRule(ResourceAccessIdentity Parent)
{
    public ResourceAccessPolicy? Access { get; init; }
    public bool? Enabled { get; init; }
    public IReadOnlyList<Guid>? AccessMembers { get; init; }
    public IReadOnlyList<Guid>? ActivationMembers { get; init; }
}

public sealed record StoredResourceCollectionRule(ResourceCollectionRule Rule, string ETag, DateTimeOffset UpdatedAt);

public sealed record ResourceCollectionRuleRequest(ResourceCollectionRule Rule, string MembershipToken);
