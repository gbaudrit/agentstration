using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<ResourceRelatedAccessMode>))]
public enum ResourceRelatedAccessMode { Inherit, Allow, Deny }

public sealed record ResourceRelatedAccessItem(ResourceAccessIdentity Resource, string Name,
    ResourceAccessPolicyResponse? Policy)
{
    public string? DisplayName { get; init; }
    public IReadOnlyList<Guid> MemberUids { get; init; } = [];
    public IReadOnlyList<Guid> InheritFrom { get; init; } = [];
    public bool CanActivate { get; init; }
    public bool? Enabled { get; init; }
    public bool? Available { get; init; }
    public string? OperationalETag { get; init; }
}
public sealed record ResourceRelatedAccessSnapshot(ResourceAccessIdentity Parent,
    string MembershipToken, IReadOnlyList<ResourceRelatedAccessItem> Resources)
{
    public StoredResourceCollectionRule? Defaults { get; init; }
    public bool CanManage { get; init; }
    public IReadOnlyList<ResourceRelatedAccessItem> Groups { get; init; } = [];
}
public sealed record ResourceRelatedAccessRequest(ResourceScopeRef ConsumerScopeRef,
    ResourceRelatedAccessMode Mode, string MembershipToken, IReadOnlyDictionary<Guid, string?> PolicyETags)
{
    public IReadOnlyList<Guid>? ResourceUids { get; init; }
    public bool Individual { get; init; }
}
public sealed record ResourceRelatedAccessResult(Guid ResourceUid, bool Applied, string? ErrorCode);
public sealed record ResourceRelatedAccessEvaluation(bool Eligible, int Discoverable, int Usable,
    int Total, int Exceptions, IReadOnlyList<string> Reasons)
{
    public int Unavailable { get; init; }
}

public sealed record ResourceRelatedAccessChange(ResourceScopeRef ConsumerScopeRef, ResourceRelatedAccessMode Mode,
    IReadOnlyList<Guid>? ResourceUids = null, bool Individual = false);
public sealed record ResourceRelatedAccessPreviewRequest(string MembershipToken,
    IReadOnlyDictionary<Guid, string?> PolicyETags, IReadOnlyList<ResourceRelatedAccessChange> Changes,
    IReadOnlyList<ResourceScopeRef> ConsumerScopes)
{
    public ResourceAccessPolicy? ParentPolicy { get; init; }
    public string? ParentPolicyETag { get; init; }
    public string? DefaultsETag { get; init; }
    public bool GrantParentAccessToMembers { get; init; }
}
public sealed record ResourceRelatedAccessResourceEvaluation(Guid ResourceUid, bool Discoverable, bool Authorized,
    string ReasonCode, ResourceRelatedAccessMode? ExplicitMode, bool Disabled, bool Unavailable)
{
    public bool HasExplicitRule { get; init; }
}
public sealed record ResourceRelatedAccessScopePreview(ResourceScopeRef ConsumerScopeRef,
    ResourceRelatedAccessEvaluation Evaluation, IReadOnlyList<ResourceRelatedAccessResourceEvaluation> Resources)
{
    public bool HasConfiguredAccess { get; init; }
}

public sealed record ResourceActivationResponse(ResourceAccessIdentity Resource, bool Enabled, string? ETag);
public sealed record ResourceActivationRequest(ResourceAccessIdentity Resource, bool Enabled);
public sealed record ResourceRelatedAccessPreview(IReadOnlyList<ResourceRelatedAccessScopePreview> Scopes,
    IReadOnlyList<ResourceRelatedAccessResult> Results);
public sealed record ResourceRelatedActivationRequest(string MembershipToken, bool Enabled,
    IReadOnlyDictionary<Guid, string?> OperationalETags, IReadOnlyList<Guid> ResourceUids);
