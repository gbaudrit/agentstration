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
    DateTimeOffset ExpiresAt)
{
    public ResourceScopeRef? ScopeRef { get; init; }
}

public sealed class PersonalAccessTokenService(
    IPersonalAccessTokenStore tokens,
    IIdentityStore identities,
    ICurrentRequestContext requestContext,
    IAuthorizationService authorization,
    IScopedAuthorizationService scopedAuthorization,
    IPlatformAuthorizationService platformAuthorization,
    ISecurityAuditWriter audit,
    TimeProvider timeProvider,
    IOperationalTopologyProvisioner operationalTopology,
    IEnumerable<ScopedPermissionDefinition> permissionDefinitions)
{
    public const string TokenPrefix = "agt_pat_";
    public static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(365);
    public static ScopedPermissionDefinition IssueSelfPermission { get; } = new("pats/issue-self",
        [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace],
        AuthorizationPermissions.WorkspacesRead, AllowLegacyTokenGrant: false);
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
    public IEnumerable<string> ScopePermissions => WorkspacePermissions.Concat(scopedPermissions.Keys).Distinct(StringComparer.Ordinal);
    private readonly Dictionary<string, ScopedPermissionDefinition> scopedPermissions =
        permissionDefinitions.ToDictionary(value => value.Name, StringComparer.Ordinal);

    public async Task<IReadOnlyList<PersonalAccessToken>> ListCurrentAsync(CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        return await ListAllowedAsync(current.PrincipalId, current, cancellationToken);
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
        return await ListAllowedAsync(principalId, current, cancellationToken);
    }

    private async Task<IReadOnlyList<PersonalAccessToken>> ListAllowedAsync(
        Guid principalId, RequestContext current, CancellationToken cancellationToken)
    {
        var items = await tokens.ListAsync(principalId, cancellationToken, SignedWorkspaceId(current));
        return current.SignedDelegationScope is { } scope ? items.Where(value => value.Scope == scope).ToArray() : items;
    }

    // Each signed context has its own physical Workspace, including the Instance and Tenant anchors.
    private static Guid? SignedWorkspaceId(RequestContext current) =>
        current.SignedDelegationScope is null ? null : current.WorkspaceId;

    private static bool CanManage(RequestContext current, PersonalAccessToken token, Guid principalId) =>
        token.PrincipalId == principalId
        && (current.SignedDelegationScope is not { } signedScope
            || token.Scope == signedScope && token.WorkspaceId == current.WorkspaceId);

    public async Task<CreatedPersonalAccessToken> CreateAsync(
        CreatePersonalAccessToken request,
        CancellationToken cancellationToken)
    {
        var current = RequireContext();
        var scope = request.ScopeRef ?? ResourceScopeRef.Workspace(request.WorkspaceId);
        await scopedAuthorization.EnsureAsync(IssueSelfPermission.Name, scope, cancellationToken);
        var (credential, token) = await PrepareCredentialAsync(current, request, cancellationToken);
        if (current.Restriction is { } authority)
        {
            var delegated = credential.Token with { ParentTokenId = authority.PersonalAccessTokenId };
            if (!await IsActiveAsync(tokens, scopedAuthorization, delegated, timeProvider.GetUtcNow(), cancellationToken))
                throw new AuthorizationDeniedException(IssueSelfPermission.Name);
            credential = credential with { Token = delegated };
        }
        await tokens.AddAsync(credential, cancellationToken);
        await AuditCreationAsync(current, credential.Token.WorkspaceId, cancellationToken);
        return new CreatedPersonalAccessToken(credential.Token, token);
    }

    public static async Task<bool> IsActiveAsync(
        IPersonalAccessTokenStore tokens,
        IScopedAuthorizationService authorization,
        PersonalAccessToken token,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        const int maximumChainLength = 8;
        if (token.ParentTokenId is not null
            && !await authorization.HasPrincipalPermissionAsync(token.PrincipalId, IssueSelfPermission.Name, token.Scope, cancellationToken))
            return false;
        for (var depth = 0; depth < maximumChainLength; depth++)
        {
            if (token.RevokedAt is not null || token.ExpiresAt <= now) return false;
            if (token.ParentTokenId is not { } parentId) return true;
            var parent = (await tokens.GetCredentialAsync(parentId, cancellationToken))?.Token;
            if (parent is null || parent.PrincipalId != token.PrincipalId || parent.Scope != token.Scope
                || !parent.Permissions.Contains(IssueSelfPermission.Name, StringComparer.Ordinal)
                || parent.ExpiresAt < token.ExpiresAt
                || token.Permissions.Any(permission => !parent.Permissions.Contains(permission, StringComparer.Ordinal)))
                return false;
            token = parent;
        }
        return false;
    }

    public async Task<CreatedPersonalAccessToken> RotateCurrentAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        var old = (await tokens.GetCredentialAsync(tokenId, cancellationToken))?.Token;
        if (old is null || old.PrincipalId != current.PrincipalId || old.RevokedAt is not null || old.ExpiresAt <= timeProvider.GetUtcNow())
            throw new KeyNotFoundException("An active personal access token owned by the current Principal is required.");

        if (!CanManage(current, old, current.PrincipalId))
            throw new KeyNotFoundException("An active personal access token owned by the current Principal is required.");
        await scopedAuthorization.EnsureAsync(IssueSelfPermission.Name, old.Scope, cancellationToken);
        if (old.BootstrapManaged)
            throw new InvalidOperationException("bootstrap_pat_rotation_requires_bootstrap");
        var request = new CreatePersonalAccessToken(old.Name, old.WorkspaceId, old.Permissions, old.ExpiresAt) { ScopeRef = old.Scope };
        var (credential, token) = await PrepareCredentialAsync(current, request, cancellationToken);
        credential = credential with { Token = credential.Token with { ParentTokenId = old.ParentTokenId } };
        if (!await IsActiveAsync(tokens, scopedAuthorization, credential.Token, timeProvider.GetUtcNow(), cancellationToken))
            throw new AuthorizationDeniedException(IssueSelfPermission.Name);
        if (!await tokens.ReplaceAsync(old.Id, credential, cancellationToken))
            throw new InvalidOperationException("The personal access token changed before it could be replaced.");
        await AuditRevocationAsync(current.PrincipalId, old.WorkspaceId, cancellationToken);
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
        if (request.ScopeRef is { Kind: not ResourceScopeKind.Workspace })
            throw new ArgumentException("Bootstrap Secret credentials require a Workspace scope.", nameof(request));
        var current = RequireInteractiveContext();
        var (credential, token) = await PrepareCredentialAsync(current, request, cancellationToken,
            secretId, Base64Url(credentialMaterial.Span));
        credential = credential with { Token = credential.Token with { BootstrapManaged = true } };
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
            || actual.Token.Scope != expected.Token.Scope || actual.Token.ParentTokenId is not null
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

        var name = request.Name.Trim();
        if (name.Length is < 2 or > 80)
            throw new ArgumentException("PAT names must contain 2-80 characters.", nameof(request));
        var scope = request.ScopeRef ?? ResourceScopeRef.Workspace(request.WorkspaceId);
        var permissions = request.Permissions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (permissions.Length == 0 || permissions.Any(permission => !SupportsPermission(scope.Kind, permission)))
            throw new ArgumentException("The PAT contains an unsupported permission.", nameof(request));
        var effectiveActions = await scopedAuthorization.ListEffectiveAsync(scope, cancellationToken);
        var workspace = await ResolveWorkspaceAsync(scope, cancellationToken);
        var candidateContext = new RequestContext(current.PrincipalId, workspace.TenantId, workspace.Id);
        var effectivePermissions = scope.Kind == ResourceScopeKind.Workspace
            ? await authorization.GetPermissionsAsync(candidateContext, cancellationToken)
            : null;
        if (permissions.Any(permission => SupportedPermissions.Contains(permission)
                ? effectivePermissions?.Contains(permission) != true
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
            null)
        { LogicalScope = scope.Kind == ResourceScopeKind.Workspace ? null : scope };
        return (new PersonalAccessTokenCredential(metadata, HashSecret(secret)), $"{publicPrefix}_{secret}");
    }

    private bool SupportsPermission(ResourceScopeKind kind, string permission) =>
        kind == ResourceScopeKind.Workspace && SupportedPermissions.Contains(permission)
        || scopedPermissions.TryGetValue(permission, out var definition) && definition.Scopes.Contains(kind);

    private async Task<Workspace> ResolveWorkspaceAsync(ResourceScopeRef scope, CancellationToken cancellationToken)
    {
        if (scope == ResourceScopeRef.Instance)
            return await operationalTopology.GetInstanceOperationsWorkspaceAsync(cancellationToken);
        if (scope.Kind == ResourceScopeKind.Tenant)
        {
            var tenant = await identities.GetTenantAsync(scope.TargetId!.Value, cancellationToken);
            if (tenant is not { Kind: TenantKind.Standard, Status: TenantStatus.Active })
                throw new AuthorizationDeniedException("personal-access-token/scope");
            return await operationalTopology.GetTenantOperationsWorkspaceAsync(tenant.Id, cancellationToken);
        }
        var workspace = await identities.GetWorkspaceAsync(scope.TargetId!.Value, cancellationToken);
        if (workspace is not { Kind: WorkspaceKind.Business, Status: WorkspaceStatus.Active })
            throw new AuthorizationDeniedException("personal-access-token/scope");
        return workspace;
    }

    private async Task AuditCreationAsync(RequestContext current, Guid workspaceId, CancellationToken cancellationToken) =>
        await audit.WriteAsync(new(
            SecurityAuditActions.PersonalAccessTokenCreated,
            TargetPrincipalId: current.PrincipalId,
            TenantId: await TargetTenantAsync(workspaceId, cancellationToken),
            WorkspaceId: workspaceId), cancellationToken);

    private async Task<Guid> TargetTenantAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        (await identities.GetWorkspaceAsync(workspaceId, cancellationToken))?.TenantId
        ?? throw new InvalidOperationException("The token scope no longer exists.");

    public async Task<bool> RevokeCurrentAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        var target = (await tokens.GetCredentialAsync(tokenId, cancellationToken))?.Token;
        var revoked = target is not null && CanManage(current, target, current.PrincipalId)
            && await tokens.RevokeAsync(tokenId, current.PrincipalId, timeProvider.GetUtcNow(), cancellationToken);
        if (revoked)
            await AuditRevocationAsync(current.PrincipalId, target!.WorkspaceId, cancellationToken);
        return revoked;
    }

    public async Task<int> RevokeAllCurrentAsync(CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        var count = await tokens.RevokeAllAsync(current.PrincipalId, timeProvider.GetUtcNow(), cancellationToken, SignedWorkspaceId(current));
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
        var target = (await tokens.GetCredentialAsync(tokenId, cancellationToken))?.Token;
        var revoked = target is not null && CanManage(current, target, principalId)
            && await tokens.RevokeAsync(tokenId, principalId, timeProvider.GetUtcNow(), cancellationToken);
        if (revoked)
            await AuditRevocationAsync(principalId, target!.WorkspaceId, cancellationToken);
        return revoked;
    }

    public async Task<int> RevokeAllAsPlatformAdministratorAsync(
        Guid principalId,
        CancellationToken cancellationToken)
    {
        var current = RequireInteractiveContext();
        if (!await platformAuthorization.IsPlatformAdministratorAsync(current.PrincipalId, cancellationToken))
            throw new AuthorizationDeniedException("platform/admin");
        var count = await tokens.RevokeAllAsync(principalId, timeProvider.GetUtcNow(), cancellationToken, SignedWorkspaceId(current));
        if (count > 0)
            await audit.WriteAsync(new(SecurityAuditActions.PersonalAccessTokensRevoked,
                TargetPrincipalId: principalId, TenantId: current.TenantId, WorkspaceId: current.WorkspaceId), cancellationToken);
        return count;
    }

    public static byte[] HashSecret(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    private RequestContext RequireInteractiveContext()
    {
        var current = RequireContext();
        if (current.Restriction is not null)
            throw new AuthorizationDeniedException("interactive-user");
        return current;
    }

    private RequestContext RequireContext()
    {
        if (requestContext.AccessMode is not (ControlPlaneAccessMode.Workspace or ControlPlaneAccessMode.Instance
            or ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration))
            throw new AuthorizationDeniedException("authenticated");
        return requestContext.Current;
    }

    private async Task AuditRevocationAsync(Guid principalId, Guid workspaceId, CancellationToken cancellationToken) =>
        await audit.WriteAsync(new(SecurityAuditActions.PersonalAccessTokenRevoked,
            TargetPrincipalId: principalId, TenantId: await TargetTenantAsync(workspaceId, cancellationToken), WorkspaceId: workspaceId), cancellationToken);

    private static string Base64Url(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
