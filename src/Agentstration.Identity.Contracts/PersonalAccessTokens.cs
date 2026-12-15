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
    DateTimeOffset? RevokedAt);

public sealed record PersonalAccessTokenCredential(
    PersonalAccessToken Token,
    byte[] SecretHash);

public sealed record CreatedPersonalAccessToken(
    PersonalAccessToken Metadata,
    string Token);

public interface IPersonalAccessTokenStore
{
    Task<PersonalAccessTokenCredential?> GetCredentialAsync(Guid tokenId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PersonalAccessToken>> ListAsync(Guid principalId, CancellationToken cancellationToken);
    Task AddAsync(PersonalAccessTokenCredential credential, CancellationToken cancellationToken);
    Task<bool> RevokeAsync(Guid tokenId, Guid principalId, DateTimeOffset revokedAt, CancellationToken cancellationToken);
    Task<int> RevokeAllAsync(Guid principalId, DateTimeOffset revokedAt, CancellationToken cancellationToken);
    Task RecordUseAsync(Guid tokenId, DateTimeOffset usedAt, TimeSpan minimumInterval, CancellationToken cancellationToken);
}

public sealed record AuthorizationRestriction(
    Guid PersonalAccessTokenId,
    Guid WorkspaceId,
    IReadOnlySet<string> Permissions)
{
    public static AuthorizationRestriction? FromEvidence(ExecutionDelegationEvidence? evidence) =>
        evidence is null ? null : new(evidence.TokenUid, evidence.WorkspaceUid, evidence.PermissionCeiling.ToHashSet(StringComparer.Ordinal));

    public static bool IsCurrent(ExecutionDelegationEvidence evidence, PersonalAccessToken? current, Guid principal,
        Guid workspaceId, DateTimeOffset now) =>
        principal != Guid.Empty && evidence.TokenUid != Guid.Empty && evidence.WorkspaceUid == workspaceId
        && evidence.PermissionCeiling.Count > 0 && current is { RevokedAt: null } && current.Id == evidence.TokenUid
        && current.PrincipalId == principal && current.WorkspaceId == workspaceId && current.ExpiresAt > now
        && evidence.PermissionCeiling.All(current.Permissions.Contains);

    public ExecutionDelegationEvidence ToExecutionEvidence() =>
        new(PersonalAccessTokenId, WorkspaceId, Permissions.Order(StringComparer.Ordinal).ToArray());
}
