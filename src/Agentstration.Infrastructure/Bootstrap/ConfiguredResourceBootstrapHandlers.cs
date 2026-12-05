using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Microsoft.Extensions.Configuration;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class ConnectedServiceBootstrapResourceHandler(ConnectedServiceManagementService services) : IBootstrapResourceHandler
{
    public string Kind => ConnectedServiceResourceKinds.ConnectedService;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;
    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<ConnectedServiceResource>(resource) with
        { ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation) };
        if (await services.GetExactAsync(value.ScopeRef.Value, value.Namespace, value.Name, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        await services.ValidateForCreateAsync(value, cancellationToken);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
    }
    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<ConnectedServiceResource>(resource) with
        { ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation) };
        if (await services.GetExactAsync(value.ScopeRef.Value, value.Namespace, value.Name, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        _ = await services.CreateAsync(value, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }
}

public sealed class VaultBootstrapResourceHandler(SecretManagementService services) : IBootstrapResourceHandler
{
    public string Kind => SecretResourceKinds.Vault;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;
    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<VaultResource>(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(value.Definition.DisplayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(value.Definition.ProviderType);
        if (await services.GetVaultExactAsync(DataSourceProfileBootstrapResourceHandler.TargetScope(operation), value.Name, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
    }
    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<VaultResource>(resource) with
        { ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation) };
        if (await services.GetVaultExactAsync(value.ScopeRef.Value, value.Name, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        _ = await services.CreateVaultAsync(value, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }
}

public sealed class SecretBootstrapResourceHandler(
    SecretManagementService services,
    IConfiguration configuration,
    PersonalAccessTokenService personalAccessTokens,
    IPersonalAccessTokenStore tokens,
    IIdentityStore identities,
    ICurrentRequestContext requestContext,
    IRequestContextScopeFactory scopes,
    IMasterKeyProvider masterKeys,
    TimeProvider timeProvider) : IBootstrapResourceHandler
{
    public const string TrustedPatOriginKey = "Agentstration:Bootstrap:TrustedApiOrigin";

    private string TrustedPatOrigin() =>
        OriginBoundSecret.Origin(configuration[TrustedPatOriginKey])
        ?? throw new InvalidOperationException("bootstrap_pat_trusted_origin_required");
    public string Kind => SecretResourceKinds.Secret;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;
    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<SecretResource>(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(value.Definition.DisplayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(value.Definition.Key);
        var scope = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        var days = GeneratedPatDuration(resource, scope);
        var trustedOrigin = days is null ? null : TrustedPatOrigin();
        var existing = await services.GetSecretExactAsync(scope, value.Name, cancellationToken);
        if (existing is not null && (await services.GetSecretViewExactAsync(scope, value.Name, cancellationToken)).ValueStatus == SecretValueStatus.Configured)
        {
            if (days is null || existing.Value.Metadata.Annotations.GetValueOrDefault(OriginBoundSecret.OriginAnnotation) == trustedOrigin
                && await tokens.GetCredentialAsync(existing.Value.Uid, cancellationToken) is not null)
                return new(BootstrapResourceDisposition.Skip);
        }
        if (days is null && (!resource.Definition.TryGetProperty("valueFrom", out var initializer) || !initializer.TryGetProperty("configuration", out _)))
            throw new InvalidOperationException("bootstrap_secret_initializer_required");
        if (!WorkspaceBootstrapResource.IsAvailable(planning, SecretResourceKinds.Vault, value.Definition.Vault.Name,
                value.Definition.Vault.Namespace ?? value.Namespace)
            && await services.GetVaultExactAsync(value.Definition.Vault.ScopeRef ?? scope, value.Definition.Vault.Name, cancellationToken) is null)
            throw new InvalidOperationException("bootstrap_vault_not_planned");
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
    }
    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        var scope = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        var value = WorkspaceBootstrapResource.Parse<SecretResource>(resource) with { ScopeRef = scope };
        if (GeneratedPatDuration(resource, scope) is { } days)
            return await ConfigurePersonalAccessTokenAsync(value, scope, operation, days, cancellationToken);
        if (await services.GetSecretExactAsync(scope, value.Name, cancellationToken) is not null)
        {
            var status = (await services.GetSecretViewExactAsync(scope, value.Name, cancellationToken)).ValueStatus;
            if (status == SecretValueStatus.Configured) return BootstrapResourceApplyResult.Skipped;
            if (status != SecretValueStatus.Missing)
            {
                if (resource.Definition.TryGetProperty("valueFrom", out var source) && source.TryGetProperty("configuration", out var sourceKey)
                    && operation.Inputs.Any(input => input.Profile == operation.ProfileName && input.Configuration == sourceKey.GetString() && input.Kind == "secret"))
                    return BootstrapResourceApplyResult.Skipped;
                throw new InvalidOperationException("bootstrap_secret_unavailable");
            }
        }
        if (!resource.Definition.TryGetProperty("valueFrom", out var initializer)
            || !initializer.TryGetProperty("configuration", out var key))
            throw new InvalidOperationException("bootstrap_secret_initializer_required");
        // A Console selection is already a configured Secret. Its reference is substituted in consumers;
        // no plaintext copy or second Secret is needed.
        if (operation.Inputs.Any(input => input.Profile == operation.ProfileName && input.Configuration == key.GetString() && input.Kind == "secret"))
            return BootstrapResourceApplyResult.Skipped;
        var text = configuration[key.GetString()!];
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("bootstrap_configuration_required");
        var vaultScope = value.Definition.Vault.ScopeRef ?? scope;
        try { _ = await services.InitializeVaultExactAsync(vaultScope, value.Definition.Vault.Name, cancellationToken); }
        catch (VaultAlreadyInitializedException) { /* An initialized Vault must retain its existing key. */ }
        if (await services.GetSecretExactAsync(scope, value.Name, cancellationToken) is null)
            _ = await services.CreateSecretAsync(value, cancellationToken);
        using var secret = new SecretValue(Encoding.UTF8.GetBytes(text));
        await services.SetValueExactAsync(scope, value.Name, secret, cancellationToken);
        return BootstrapResourceApplyResult.Created;
    }

    private async Task<BootstrapResourceApplyResult> ConfigurePersonalAccessTokenAsync(
        SecretResource value, ResourceScopeRef scope, BootstrapResourceOperationContext operation, int days, CancellationToken token)
    {
        var actor = operation.ActorPrincipalId ?? requestContext.ActorPrincipalId;
        if (actor is null || requestContext.ActorPrincipalId is { } currentActor && currentActor != actor
            || requestContext.CredentialRestriction is not null)
            throw new InvalidOperationException("bootstrap_pat_actor_required");
        var workspace = await identities.GetWorkspaceAsync(scope.TargetId!.Value, token);
        if (workspace is not { Kind: WorkspaceKind.Business, Status: WorkspaceStatus.Active })
            throw new InvalidOperationException("bootstrap_pat_workspace_required");
        var owner = actor.Value.ToString("D");
        var trustedOrigin = TrustedPatOrigin();
        using var target = scopes.Push(new RequestContext(actor.Value, workspace.TenantId, workspace.Id));
        var stored = await services.GetSecretExactAsync(scope, value.Name, token);
        if (stored is null)
        {
            var annotations = new Dictionary<string, string>(value.Metadata.Annotations, StringComparer.Ordinal)
            {
                [OriginBoundSecret.BootstrapOwnerAnnotation] = owner,
                [OriginBoundSecret.OriginAnnotation] = trustedOrigin
            };
            stored = await services.CreateSecretAsync(value with { Metadata = value.Metadata with { Annotations = annotations } }, token);
        }
        else if (stored.Value.Metadata.Annotations.GetValueOrDefault(OriginBoundSecret.BootstrapOwnerAnnotation) != owner
            || stored.Value.Metadata.Annotations.GetValueOrDefault(OriginBoundSecret.OriginAnnotation) != trustedOrigin
            || stored.Value.Definition.Vault != value.Definition.Vault || stored.Value.Definition.Key != value.Definition.Key)
        {
            return BootstrapResourceApplyResult.Conflict;
        }

        var existing = await tokens.GetCredentialAsync(stored.Value.Uid, token);
        if (existing is not null && (await services.GetSecretViewExactAsync(scope, value.Name, token)).ValueStatus == SecretValueStatus.Configured)
        {
            if (existing.Token.PrincipalId != actor || existing.Token.WorkspaceId != workspace.Id
                || existing.Token.RevokedAt is not null || existing.Token.ExpiresAt <= timeProvider.GetUtcNow())
                throw new InvalidOperationException("bootstrap_pat_conflict");
            return BootstrapResourceApplyResult.Skipped;
        }

        var vaultScope = value.Definition.Vault.ScopeRef ?? scope;
        try { _ = await services.InitializeVaultExactAsync(vaultScope, value.Definition.Vault.Name, token); }
        catch (VaultAlreadyInitializedException) { }

        // The persisted Secret UID gives retries the same credential material without retaining plaintext outside the vault.
        var masterKey = await masterKeys.GetKeyAsync(token);
        var credentialMaterial = HMACSHA256.HashData(masterKey, Encoding.UTF8.GetBytes(
            $"agentstration/bootstrap-pat/v1/{workspace.Id:D}/{owner}/{stored.Value.Uid:D}"));
        CryptographicOperations.ZeroMemory(masterKey);
        try
        {
            await personalAccessTokens.EnsureProvisionedForSecretAsync(
                new(value.Name, workspace.Id, [AgentCatalogService.ListPermission.Name], timeProvider.GetUtcNow().AddDays(days)),
                stored.Value.Uid, credentialMaterial, async (text, cancellationToken) =>
                {
                    using var secret = new SecretValue(Encoding.UTF8.GetBytes(text));
                    using var bound = OriginBoundSecret.Wrap(trustedOrigin, secret);
                    await services.SetValueExactAsync(scope, value.Name, bound, cancellationToken);
                }, token);
        }
        finally { CryptographicOperations.ZeroMemory(credentialMaterial); }
        return BootstrapResourceApplyResult.Created;
    }

    private static int? GeneratedPatDuration(BootstrapResourceDocument resource, ResourceScopeRef scope)
    {
        if (!resource.Definition.TryGetProperty("valueFrom", out var initializer) || initializer.ValueKind != JsonValueKind.Object
            || !initializer.TryGetProperty("personalAccessToken", out var settings)) return null;
        if (scope.Kind != ResourceScopeKind.Workspace || initializer.EnumerateObject().Count() != 1
            || settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty("expiresInDays", out var duration)
            || !duration.TryGetInt32(out var days) || days is < 1 or > 90)
            throw new InvalidOperationException("bootstrap_pat_initializer_invalid");
        return days;
    }
}

public sealed class SchemaBootstrapResourceHandler(SchemaManagementService services) : IBootstrapResourceHandler
{
    public string Kind => SchemaResourceKinds.Schema;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;
    internal static SchemaResource Parse(BootstrapResourceDocument document, BootstrapResourceOperationContext operation)
    {
        var resource = WorkspaceBootstrapResource.Parse<SchemaResource>(document);
        return resource with { ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation) };
    }
    internal static string? Publication(BootstrapResourceDocument document) => document.Definition.TryGetProperty("publishVersion", out var value) ? value.GetString() : null;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<SchemaResource>(resource) with
        { ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation) };
        await services.ValidateForCreateAsync(value, cancellationToken);
        if (resource.Definition.TryGetProperty("publishVersion", out var publication))
        {
            SchemaManagementService.ValidatePublicationVersion(publication.GetString()!);
            var published = await services.GetVersionAsync(value.ScopeRef.Value, value.Namespace, value.Name, publication.GetString()!, cancellationToken);
            if (published is not null && (!JsonElement.DeepEquals(published.Value.Content, value.Definition.Content)
                || published.Value.Format != value.Definition.Format || published.Value.Dialect != value.Definition.Dialect))
                throw new SchemaValidationException("schema_version_immutable", "The published Schema differs from this profile. Review explicitly.");
        }
        if (await services.GetExactAsync(value.ScopeRef.Value, value.Namespace, value.Name, cancellationToken) is not null
            && (!resource.Definition.TryGetProperty("publishVersion", out var version)
                || await services.GetVersionAsync(value.ScopeRef.Value, value.Namespace, value.Name, version.GetString()!, cancellationToken) is not null))
            return new(BootstrapResourceDisposition.Skip);
        return WorkspaceBootstrapResource.Created(planning, Kind, value.Name, value.Namespace, resource);
    }
    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        var value = WorkspaceBootstrapResource.Parse<SchemaResource>(resource) with
        { ScopeRef = DataSourceProfileBootstrapResourceHandler.TargetScope(operation) };
        var existing = await services.GetExactAsync(value.ScopeRef.Value, value.Namespace, value.Name, cancellationToken);
        if (existing is null) _ = await services.CreateAsync(value, cancellationToken);
        if (resource.Definition.TryGetProperty("publishVersion", out var version))
        {
            if (await services.GetVersionAsync(value.ScopeRef.Value, value.Namespace, value.Name, version.GetString()!, cancellationToken) is null)
            {
                // Never publish an operator-edited draft as the profile's intended content.
                if (existing is not null && !JsonElement.DeepEquals(existing.Value.Definition.Content, value.Definition.Content))
                    return BootstrapResourceApplyResult.Conflict;
                _ = await services.PublishAsync(value.ScopeRef.Value, value.Namespace, value.Name, version.GetString()!, cancellationToken);
                return BootstrapResourceApplyResult.Created;
            }
        }
        return existing is null ? BootstrapResourceApplyResult.Created : BootstrapResourceApplyResult.Skipped;
    }
}
