using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Provisioning;

internal sealed record CatalogParameterMaterialization(ResourceCatalogMaterializationReceipt Receipt, bool Created);

internal sealed class EditableParameterMaterializer(
    ParameterManagementService parameters,
    IResourceScopeOperations scopes,
    IResourceIdentityCatalog identities,
    IResourceCatalogMaterializationStore receipts,
    IResourceGovernanceContext governance,
    IAgentstrationVersionProvider versions)
{
    public Task<CatalogParameterMaterialization> MaterializeAsync(
        ResourceScopeRef target,
        string contentDigest,
        string canonicalDigest,
        Func<CancellationToken, Task<(CatalogResourceManifest Manifest, ResourceCatalogOriginEvidence Origin, string? ManifestPath)>> resolve,
        CancellationToken cancellationToken)
    {
        RequireWorkspace(target);
        return scopes.WriteAsync(ParameterResourceKinds.Parameter, target, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var (resource, origin, manifestPath) = await resolve(token);
            var entry = resource.Entry;
            if (entry.ContentDigest != contentDigest || entry.CanonicalDigest != canonicalDigest)
                throw Invalid("catalog_content_pin_mismatch", "The verified manifest digests do not match the selected entry.");
            if (entry.ManagementIntent != ResourceManifestManagementIntent.Editable || governance.Current is not null)
                throw Invalid("catalog_management_authority_unavailable", "This path creates editable Parameters and cannot assign a management authority.");
            if (entry.RequiredCapabilities.Count > 0
                || entry.MinimumAgentstrationVersion is { } minimum
                && (!SourceSemanticVersion.TryParse(minimum, out var minimumVersion)
                    || !SourceSemanticVersion.TryParse(versions.CurrentVersion, out var runningVersion)
                    || runningVersion.CompareTo(minimumVersion) < 0))
                throw Invalid("catalog_compatibility_unavailable", "The runtime cannot verify that the manifest's compatibility requirements are met.");

            var proof = new ResourceCatalogMaterializationProof(new(resource.Catalog.Identity, entry.Identity),
                origin, resource.Catalog.IndexDigest, manifestPath, entry.ContentDigest, entry.CanonicalDigest, resource.CanonicalFormat);
            var fingerprint = proof.Fingerprint();
            if (await receipts.FindCatalogMaterializationAsync(target, fingerprint, token) is { } known)
                return await ReuseAsync(known, target, origin.Format, token);

            var document = ResourceManifestSerializer.FromJsonStrict<BootstrapResourceDocument>(resource.Manifest.GetRawText());
            var parameter = new ParameterResource
            {
                ApiVersion = document.ApiVersion,
                Kind = document.Kind,
                Metadata = document.Metadata,
                ScopeRef = target,
                Definition = ResourceManifestSerializer.FromJsonStrict<ParameterProperties>(document.Definition.GetRawText())
            };
            try
            {
                var created = await parameters.CreateWithCatalogMaterializationAsync(parameter, proof, token);
                return new(created, true);
            }
            catch (ResourceConcurrencyException)
            {
                // A concurrent request may have committed the same family write and receipt together.
                var committed = await receipts.FindCatalogMaterializationAsync(target, fingerprint, token);
                if (committed is null) throw;
                return await ReuseAsync(committed, target, origin.Format, token);
            }
        }, cancellationToken);
    }

    public Task<ResourceIdentitySnapshot> VerifyNativeReferenceAsync(
        string fingerprint, ResourceScopeRef target, string originFormat, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        RequireWorkspace(target);
        return scopes.WriteAsync(ParameterResourceKinds.Parameter, target, AuthorizationPermissions.ResourcesRead, async token =>
        {
            var receipt = await receipts.FindCatalogMaterializationAsync(target, fingerprint, token)
                ?? throw Invalid("catalog_materialization_receipt_missing", "The Workspace has no receipt for the exact materialization.");
            return await VerifyNativePinAsync(receipt, target, originFormat, token);
        }, cancellationToken);
    }

    private async Task<ResourceIdentitySnapshot> VerifyNativePinAsync(
        ResourceCatalogMaterializationReceipt receipt, ResourceScopeRef target, string originFormat, CancellationToken cancellationToken)
    {
        if (receipt.Native.ScopeRef != target || receipt.Native.Kind != ParameterResourceKinds.Parameter)
            throw Invalid("catalog_native_scope_mismatch", "The receipt does not identify a Parameter in the target Workspace.");
        if (receipt.Proof.Origin.Format != originFormat)
            throw Invalid("catalog_origin_evidence_unsupported", "The receipt does not contain the selected kind of origin evidence.");
        var current = await identities.GetIdentityByUidAsync(receipt.Native.Uid, cancellationToken);
        // Access policy is evaluated on the current identity lookup and is not part of the publication pin.
        if (current is null || (current with { AccessPolicySource = null }) != receipt.Native)
            throw Invalid("catalog_native_reference_stale", "The exact native Parameter recorded in the receipt is no longer available.");
        return current;
    }

    private async Task<CatalogParameterMaterialization> ReuseAsync(
        ResourceCatalogMaterializationReceipt receipt, ResourceScopeRef target, string originFormat, CancellationToken cancellationToken)
    {
        _ = await VerifyNativePinAsync(receipt, target, originFormat, cancellationToken);
        return new(receipt, false);
    }

    private static void RequireWorkspace(ResourceScopeRef scope)
    {
        if (scope.Kind != ResourceScopeKind.Workspace)
            throw Invalid("catalog_target_workspace_required", "Choose an explicit Workspace for the Parameter.");
    }

    internal static ResourceValidationException Invalid(string code, string message) => new([new(code, message)]);
}
