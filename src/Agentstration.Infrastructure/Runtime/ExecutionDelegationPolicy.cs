using Agentstration.Identity.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Runtime;

public sealed class ExecutionDelegationPolicy(IPersonalAccessTokenStore tokens, TimeProvider clock)
{
    public async Task<bool> IsCurrentAsync(ExecutionDelegationEvidence? evidence, Guid principal, WorkspaceId workspace, CancellationToken ct)
    {
        if (evidence is null) return true;
        if (principal == Guid.Empty || workspace.Value != evidence.WorkspaceUid || evidence.TokenUid == Guid.Empty
            || evidence.PermissionCeiling.Count == 0) return false;
        var current = (await tokens.GetCredentialAsync(evidence.TokenUid, ct))?.Token;
        return current is { RevokedAt: null } && current.PrincipalId == principal && current.WorkspaceId == workspace.Value
            && current.ExpiresAt > clock.GetUtcNow() && evidence.PermissionCeiling.All(current.Permissions.Contains);
    }

    public static AuthorizationRestriction? Restriction(ExecutionDelegationEvidence? evidence) =>
        evidence is null ? null : new(evidence.TokenUid, evidence.WorkspaceUid, evidence.PermissionCeiling.ToHashSet(StringComparer.Ordinal));
}
