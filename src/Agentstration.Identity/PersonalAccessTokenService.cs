using System.Security.Cryptography;
using System.Text;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Security.Contracts;

namespace Agentstration.Identity;

public sealed record CreatePersonalAccessToken(
    string Name,
    Guid WorkspaceId,
    IReadOnlyCollection<string> Permissions,
    DateTimeOffset ExpiresAt);

public sealed class PersonalAccessTokenService(
    IPersonalAccessTokenStore tokens,
    IIdentityStore identities,
    ICurrentRequestContext requestContext,
    IAuthorizationService authorization,
    IScopedAuthorizationService scopedAuthorization,
    IPlatformAuthorizationService platformAuthorization,
    ISecurityAuditWriter audit,
    TimeProvider timeProvider,
    IEnumerable<ScopedPermissionDefinition> permissionDefinitions)
{
    public const string TokenPrefix = "agt_pat_";
    public static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(365);
    public static readonly IReadOnlySet<string> SupportedPermissions = new HashSet<string>(
        [
            AuthorizationPermissions.WorkspacesRead,
            AuthorizationPermissions.ResourcesRead,
            AuthorizationPermissions.ResourcesWrite,
            AuthorizationPermissions.ResourcesDelete,
            AuthorizationPermissions.RunsRead,
            AuthorizationPermissions.RunsExecute,
            AuthorizationPermissions.RunsDelete,
            AuthorizationPermissions.ArtifactsInspect,
            AuthorizationPermissions.ArtifactsReadContent,
            AuthorizationPermissions.ArtifactsWrite,
            AuthorizationPermissions.ArtifactsManageRetention,
            AuthorizationPermissions.ArtifactsPurge
        ],
        StringComparer.Ordinal);

    public IReadOnlySet<string> WorkspacePermissions { get; } = SupportedPermissions
        .Concat(permissionDefinitions.Where(definition => definition.Scopes.Contains(ResourceScopeKind.Workspace))
            .Select(definition => definition.Name))
        .ToHashSet(StringComparer.Ordinal);

    public async Task<IReadOnlyList<PersonalAccessToken>> ListCurrentAsync(CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        return await tokens.ListAsync(current.PrincipalId, cancellationToken);
    }

    public async Task<IReadOnlyList<PersonalAccessToken>> ListAsPlatformAdministratorAsync(
        Guid principalId,
        CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        if (!await platformAuthorization.IsPlatformAdministratorAsync(current.PrincipalId, cancellationToken))
            throw new AuthorizationDeniedException("platform/admin");
        if (await identities.GetPrincipalAsync(principalId, cancellationToken) is null)
            throw new ArgumentException("The Principal does not exist.", nameof(principalId));
        return await tokens.ListAsync(principalId, cancellationToken);
    }

    public async Task<CreatedPersonalAccessToken> CreateAsync(
        CreatePersonalAccessToken request,
        CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        var (credential, token) = await PrepareCredentialAsync(current, request, cancellationToken);
        await tokens.AddAsync(credential, cancellationToken);
        await AuditCreationAsync(current, credential.Token.WorkspaceId, cancellationToken);
        return new CreatedPersonalAccessToken(credential.Token, token);
    }

    public async Task<CreatedPersonalAccessToken> RotateCurrentAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        var old = (await tokens.GetCredentialAsync(tokenId, cancellationToken))?.Token;
        if (old is null || old.PrincipalId != current.PrincipalId || old.RevokedAt is not null || old.ExpiresAt <= timeProvider.GetUtcNow())
            throw new KeyNotFoundException("An active personal access token owned by the current Principal is required.");

        var request = new CreatePersonalAccessToken(old.Name, old.WorkspaceId, old.Permissions, old.ExpiresAt);
        var (credential, token) = await PrepareCredentialAsync(current, request, cancellationToken);
        if (!await tokens.ReplaceAsync(old.Id, credential, cancellationToken))
            throw new InvalidOperationException("The personal access token changed before it could be replaced.");
        await AuditRevocationAsync(current.PrincipalId, current.TenantId, old.WorkspaceId, cancellationToken);
        await AuditCreationAsync(current, old.WorkspaceId, cancellationToken);
        return new CreatedPersonalAccessToken(credential.Token, token);
    }

    public async Task EnsureProvisionedForSecretAsync(
        CreatePersonalAccessToken request,
        Guid secretId,
        ReadOnlyMemory<byte> credentialMaterial,
        Func<string, CancellationToken, Task> setSecretValue,
        CancellationToken cancellationToken)
    {
        if (secretId == Guid.Empty || credentialMaterial.Length != 32)
            throw new ArgumentException("A stored Secret and 32 bytes of credential material are required.", nameof(secretId));
        var current = RequireInteractiveContext();
        var (credential, token) = await PrepareCredentialAsync(current, request, cancellationToken,
            secretId, Base64Url(credentialMaterial.Span));
        var existing = await tokens.GetCredentialAsync(secretId, cancellationToken);
        if (existing is not null)
        {
            EnsureSameProvisionedCredential(credential, existing);
            await setSecretValue(token, cancellationToken);
            return;
        }

        // A failed or interrupted vault write must leave no active credential.
        await setSecretValue(token, cancellationToken);
        try { await tokens.AddAsync(credential, cancellationToken); }
        catch (ResourceConcurrencyException)
        {
            existing = await tokens.GetCredentialAsync(secretId, cancellationToken);
            if (existing is null) throw;
            EnsureSameProvisionedCredential(credential, existing);
            return;
        }
        await AuditCreationAsync(current, credential.Token.WorkspaceId, cancellationToken);
    }

    private void EnsureSameProvisionedCredential(PersonalAccessTokenCredential expected, PersonalAccessTokenCredential actual)
    {
        if (actual.Token.PrincipalId != expected.Token.PrincipalId || actual.Token.WorkspaceId != expected.Token.WorkspaceId
            || actual.Token.ExpiresAt <= timeProvider.GetUtcNow() || actual.Token.RevokedAt is not null
            || !expected.Token.Permissions.SequenceEqual(actual.Token.Permissions, StringComparer.Ordinal)
            || !CryptographicOperations.FixedTimeEquals(expected.SecretHash, actual.SecretHash))
            throw new InvalidOperationException("bootstrap_pat_conflict");
    }

    private async Task<(PersonalAccessTokenCredential Credential, string Token)> PrepareCredentialAsync(
        RequestContext current,
        CreatePersonalAccessToken request,
        CancellationToken cancellationToken,
        Guid? credentialId = null,
        string? credentialSecret = null)
    {
        var principal = await identities.GetPrincipalAsync(current.PrincipalId, cancellationToken)
            ?? throw new InvalidOperationException("The current Principal does not exist.");
        if (principal.Status != PrincipalStatus.Active || principal.Kind != PrincipalKind.Human)
            throw new InvalidOperationException("Personal access tokens require an active human Principal.");

        var workspace = await identities.GetWorkspaceAsync(current.TenantId, request.WorkspaceId, cancellationToken)
            ?? throw new ArgumentException("The selected Workspace does not exist in the current Tenant.", nameof(request));
        if (workspace.Status != WorkspaceStatus.Active || OperationalTopologyIdentities.IsOperationalWorkspace(workspace))
            throw new ArgumentException("An active business Workspace is required.", nameof(request));

        var name = request.Name.Trim();
        if (name.Length is < 2 or > 80)
            throw new ArgumentException("PAT names must contain 2-80 characters.", nameof(request));
        var permissions = request.Permissions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (permissions.Length == 0 || permissions.Any(permission => !WorkspacePermissions.Contains(permission)))
            throw new ArgumentException("The PAT contains an unsupported permission.", nameof(request));

        var candidateContext = new RequestContext(current.PrincipalId, current.TenantId, workspace.Id);
        var effectivePermissions = await authorization.GetPermissionsAsync(candidateContext, cancellationToken);
        var effectiveActions = await scopedAuthorization.ListEffectiveAsync(ResourceScopeRef.Workspace(workspace.Id), cancellationToken);
        if (permissions.Any(permission => SupportedPermissions.Contains(permission)
                ? !effectivePermissions.Contains(permission)
                : !effectiveActions.Contains(permission, StringComparer.Ordinal)))
            throw new AuthorizationDeniedException("personal-access-token/permissions");

        var now = timeProvider.GetUtcNow();
        if (request.ExpiresAt <= now || request.ExpiresAt > now.Add(MaximumLifetime))
            throw new ArgumentException("PAT expiration must be in the future and no more than 365 days away.", nameof(request));

        var id = credentialId ?? Guid.NewGuid();
        var publicPrefix = $"{TokenPrefix}{id:N}";
        var secret = credentialSecret ?? Base64Url(RandomNumberGenerator.GetBytes(32));
        var metadata = new PersonalAccessToken(
            id,
            current.PrincipalId,
            workspace.Id,
            name,
            publicPrefix,
            permissions,
            now,
            request.ExpiresAt,
            null,
            null);
        return (new PersonalAccessTokenCredential(metadata, HashSecret(secret)), $"{publicPrefix}_{secret}");
    }

    private Task AuditCreationAsync(RequestContext current, Guid workspaceId, CancellationToken cancellationToken) =>
        audit.WriteAsync(new(
            SecurityAuditActions.PersonalAccessTokenCreated,
            TargetPrincipalId: current.PrincipalId,
            TenantId: current.TenantId,
            WorkspaceId: workspaceId), cancellationToken);

    public async Task<bool> RevokeCurrentAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        var revoked = await tokens.RevokeAsync(tokenId, current.PrincipalId, timeProvider.GetUtcNow(), cancellationToken);
        if (revoked)
            await AuditRevocationAsync(current.PrincipalId, current.TenantId, current.WorkspaceId, cancellationToken);
        return revoked;
    }

    public async Task<int> RevokeAllCurrentAsync(CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        var count = await tokens.RevokeAllAsync(current.PrincipalId, timeProvider.GetUtcNow(), cancellationToken);
        if (count > 0)
            await audit.WriteAsync(new(SecurityAuditActions.PersonalAccessTokensRevoked,
                TargetPrincipalId: current.PrincipalId, TenantId: current.TenantId, WorkspaceId: current.WorkspaceId), cancellationToken);
        return count;
    }

    public async Task<bool> RevokeAsPlatformAdministratorAsync(
        Guid principalId,
        Guid tokenId,
        CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        if (!await platformAuthorization.IsPlatformAdministratorAsync(current.PrincipalId, cancellationToken))
            throw new AuthorizationDeniedException("platform/admin");
        var revoked = await tokens.RevokeAsync(tokenId, principalId, timeProvider.GetUtcNow(), cancellationToken);
        if (revoked)
            await AuditRevocationAsync(principalId, current.TenantId, current.WorkspaceId, cancellationToken);
        return revoked;
    }

    public async Task<int> RevokeAllAsPlatformAdministratorAsync(
        Guid principalId,
        CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        if (!await platformAuthorization.IsPlatformAdministratorAsync(current.PrincipalId, cancellationToken))
            throw new AuthorizationDeniedException("platform/admin");
        var count = await tokens.RevokeAllAsync(principalId, timeProvider.GetUtcNow(), cancellationToken);
        if (count > 0)
            await audit.WriteAsync(new(SecurityAuditActions.PersonalAccessTokensRevoked,
                TargetPrincipalId: principalId, TenantId: current.TenantId, WorkspaceId: current.WorkspaceId), cancellationToken);
        return count;
    }

    public static byte[] HashSecret(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    private RequestContext RequireInteractiveContext()
    {
        if (!requestContext.IsInitialized) throw new AuthorizationDeniedException("authenticated");
        if (requestContext.Current.Restriction is not null)
            throw new AuthorizationDeniedException("interactive-user");
        return requestContext.Current;
    }

    private Task AuditRevocationAsync(Guid principalId, Guid tenantId, Guid workspaceId, CancellationToken cancellationToken) =>
        audit.WriteAsync(new(SecurityAuditActions.PersonalAccessTokenRevoked,
            TargetPrincipalId: principalId, TenantId: tenantId, WorkspaceId: workspaceId), cancellationToken);

    private static string Base64Url(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
