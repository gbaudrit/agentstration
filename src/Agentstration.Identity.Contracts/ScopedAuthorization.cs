using Agentstration.Resources;

namespace Agentstration.Identity.Contracts;

/// <summary>Declares a business action and the kinds of scope that can own its authorization.</summary>
public sealed record ScopedPermissionDefinition(
    string Name,
    IReadOnlyList<ResourceScopeKind> Scopes,
    string? BuiltInGrant = null,
    bool AllowLegacyTokenGrant = true);

public interface IScopedAuthorizationService
{
    Task<IReadOnlyList<string>> ListEffectiveAsync(ResourceScopeRef scope, CancellationToken cancellationToken);
    Task EnsureAsync(string permission, ResourceScopeRef scope, CancellationToken cancellationToken);
    Task<bool> HasPrincipalPermissionAsync(Guid principalId, string permission, ResourceScopeRef scope, CancellationToken cancellationToken);
}

public static class DiagnosticsPayloadAccess
{
    public const string Permission = "observability-diagnostics/read-payload";

    public static async Task<bool> IsAllowedAsync(IScopedAuthorizationService authorization, ResourceScopeRef scope,
        CancellationToken cancellationToken) =>
        (await authorization.ListEffectiveAsync(scope, cancellationToken)).Contains(Permission, StringComparer.Ordinal);
}

public sealed record ScopedRole(Guid Id, ResourceScopeRef Scope, string Name, string DisplayName, IReadOnlyCollection<string> Permissions);

public sealed record PutScopedRole(string DisplayName, IReadOnlyCollection<string> Permissions);
