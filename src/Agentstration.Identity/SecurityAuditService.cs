using System.Diagnostics;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;

namespace Agentstration.Identity;

public sealed class SecurityAuditService(
    ISecurityAuditStore store,
    ICurrentRequestContext requestContext,
    IScopedAuthorizationService authorization,
    TimeProvider timeProvider) : ISecurityAuditWriter
{
    public static ScopedPermissionDefinition ListPermission { get; } = new("security-audit/list", [ResourceScopeKind.Instance]);

    public Task WriteAsync(SecurityAuditWrite entry, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Action);
        if (entry.Action.Length > 128) throw new ArgumentException("Security audit actions cannot exceed 128 characters.", nameof(entry));
        if (entry.ReasonCode?.Length > 64) throw new ArgumentException("Security audit reason codes cannot exceed 64 characters.", nameof(entry));

        var context = requestContext.IsInitialized ? requestContext.Current : null;
        return store.AppendAsync(new SecurityAuditEvent(
            Guid.NewGuid(),
            entry.Action,
            entry.Outcome,
            entry.ActorPrincipalId ?? requestContext.ActorPrincipalId,
            entry.TargetPrincipalId,
            entry.TargetAccountId,
            entry.TenantId ?? context?.TenantId,
            entry.WorkspaceId ?? context?.WorkspaceId,
            entry.ReasonCode,
            Activity.Current?.TraceId.ToString(),
            timeProvider.GetUtcNow()), cancellationToken);
    }

    public async Task<IReadOnlyList<SecurityAuditEvent>> ListLatestAsync(int limit, CancellationToken cancellationToken)
    {
        await authorization.EnsureAsync(ListPermission.Name, ResourceScopeRef.Instance, cancellationToken);
        return await store.ListLatestAsync(Math.Clamp(limit, 1, 200), cancellationToken);
    }
}
