using Agentstration.Resources;

namespace Agentstration.Identity.Contracts;

public sealed record PersonalAccessToken(
    Guid Id,
    Guid PrincipalId,
    Guid WorkspaceId,
    string Name,
    string TokenPrefix,
    IReadOnlyCollection<string> Permissions,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt)
{
    public ResourceScopeRef? LogicalScope { get; init; }
    public Guid? ParentTokenId { get; init; }
    public bool BootstrapManaged { get; init; }
    public ResourceScopeRef Scope => LogicalScope ?? ResourceScopeRef.Workspace(WorkspaceId);
}

public sealed record PersonalAccessTokenGrants(ResourceScopeRef? LogicalScope, IReadOnlyCollection<string> Permissions, Guid? ParentTokenId = null, bool BootstrapManaged = false);

public sealed record PersonalAccessTokenCredential(
    PersonalAccessToken Token,
    byte[] SecretHash);

public sealed record CreatedPersonalAccessToken(
    PersonalAccessToken Metadata,
    string Token);

public interface IPersonalAccessTokenStore
{
    Task<PersonalAccessTokenCredential?> GetCredentialAsync(Guid tokenId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PersonalAccessToken>> ListAsync(Guid principalId, CancellationToken cancellationToken, Guid? workspaceId = null);
    Task AddAsync(PersonalAccessTokenCredential credential, CancellationToken cancellationToken);
    Task<bool> ReplaceAsync(Guid tokenId, PersonalAccessTokenCredential replacement, CancellationToken cancellationToken);
    Task<bool> RevokeAsync(Guid tokenId, Guid principalId, DateTimeOffset revokedAt, CancellationToken cancellationToken);
    Task<int> RevokeAllAsync(Guid principalId, DateTimeOffset revokedAt, CancellationToken cancellationToken, Guid? workspaceId = null);
    Task RecordUseAsync(Guid tokenId, DateTimeOffset usedAt, TimeSpan minimumInterval, CancellationToken cancellationToken);
}

public interface IPersonalAccessTokenExecutionAuthorizer
{
    Task<AuthorizationRestriction> RestoreAsync(Guid credentialId, RequestContext caller, ResourceScopeRef scope,
        string permission, CancellationToken cancellationToken);
}

public sealed record AuthorizationRestriction(
    Guid PersonalAccessTokenId,
    Guid WorkspaceId,
    IReadOnlySet<string> Permissions)
{
    public ResourceScopeRef? LogicalScope { get; init; }
    public ResourceScopeRef Scope => LogicalScope ?? ResourceScopeRef.Workspace(WorkspaceId);
}
