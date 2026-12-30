using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Provisioning;

internal static class CatalogManagementIntent
{
    internal static void RequireEditable(ResourceManifestManagementIntent intent, ResourceGovernance? activeAuthority)
    {
        if (intent != ResourceManifestManagementIntent.Editable || activeAuthority is not null)
            throw Invalid("catalog_management_authority_unavailable", "This catalogue path requires an editable manifest without an active management authority.");
    }

    internal static ResourceGovernance PrepareExtension(ResourceManifestManagementIntent intent,
        BootstrapExtensionReferenceResolver.VerifiedCatalogInstallation? installation, ResourceScopeRef target,
        ResourceGovernance? activeAuthority, ResourceBootstrapApplication? appliedBy = null,
        (ResourceGovernance Governance, string InstallationFingerprint)? existing = null)
    {
        if (intent != ResourceManifestManagementIntent.ExtensionManaged || installation is null)
            throw Invalid("catalog_management_authority_unavailable", "Extension management requires a verified catalogue installation.");
        if (installation.Target != target || (appliedBy is not null && appliedBy.TargetScope != target))
            throw Invalid("catalog_management_authority_mismatch", "The installation and profile application must use the exact approved target.");

        var authority = installation.Authority;
        if (activeAuthority is not null && !HasSameOwner(activeAuthority, authority))
            throw Invalid("catalog_management_authority_mismatch", "Another management authority is active at the catalogue target.");
        if (existing is not { } recorded)
            return ResourceGovernanceEnforcement.PrepareCreate(ResourceGovernance.User, authority, appliedBy);

        if (!string.Equals(recorded.InstallationFingerprint, installation.Fingerprint, StringComparison.Ordinal)
            || !HasSameOwner(recorded.Governance, authority))
            throw Invalid("catalog_management_authority_mismatch", "The resource was materialized by another catalogue installation.");

        return ResourceGovernanceEnforcement.PrepareUpdate(recorded.Governance, ResourceGovernance.User,
            recorded.Governance with { AppliedBy = null });
    }

    private static bool HasSameOwner(ResourceGovernance value, ResourceGovernance authority) =>
        value.Origin.Kind == authority.Origin.Kind
        && string.Equals(value.Origin.Reference, authority.Origin.Reference, StringComparison.Ordinal)
        && value.ManagedBy is { } owner && authority.ManagedBy is { } expected
        && owner.Kind == expected.Kind && string.Equals(owner.Reference, expected.Reference, StringComparison.Ordinal);

    private static ResourceValidationException Invalid(string code, string message) => new([new(code, message)]);
}
