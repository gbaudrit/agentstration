using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Declarative;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Provisioning;

internal sealed class LocalFlowProvisioning(
    LocalCatalogReader catalog,
    FlowService flows,
    IResourceScopeOperations scopes,
    IResourceIdentityCatalog identities,
    IResourceGovernanceContext governance,
    IAgentstrationVersionProvider versions)
{
    public Task<FlowCatalogPublicationResult> MaterializeAsync(
        LocalResourceCatalogSelector selector, ResourceScopeRef target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selector);
        RequireWorkspace(target);
        return scopes.WriteAsync(FlowResourceKinds.Flow, target, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var selected = await catalog.ReadAsync(selector, FlowResourceKinds.Flow, token);
            CatalogManagementIntent.RequireEditable(selected.Entry.ManagementIntent, governance.Current);
            CatalogManifestCompatibility.Validate(selected.Entry, versions);

            var manifest = ResourceManifestSerializer.FromJsonStrict<BootstrapResourceDocument>(selected.Manifest.GetRawText());
            var value = ResourceManifestSerializer.FromJsonStrict<DeclarativeFlowDefinition>(manifest.Definition.GetRawText());
            if (!value.Publish || value.Activate)
                throw new FlowValidationException("flow_catalog_publication_unsupported", "The selected Flow must declare an inactive publication.");
            var evidence = new FlowLocalCatalogEvidence(selector.Installation, new(selected.Catalog.Identity, selected.Entry.Identity),
                selected.Catalog.IndexDigest, selected.Entry.ContentDigest, selected.Entry.CanonicalDigest, selected.CanonicalFormat);
            var result = await flows.CreateCatalogPublicationAsync(target, new(manifest.Metadata.Name, value.Description,
                value.Version, value.Enabled, value.Spec, value.Metadata, value.Graph, value.DisplayName)
            { DescriptiveMetadata = FlowMetadataPatch.FromEnvelope(selected.Manifest.GetProperty("metadata")) },
                manifest.Metadata.Namespace, evidence, token);
            await VerifyNativeIdentityAsync(result.Receipt, token);
            return result;
        }, cancellationToken);
    }

    public Task<FlowCatalogPublicationReceipt> VerifyNativeReferenceAsync(
        FlowCatalogPublicationReceipt expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        RequireWorkspace(expected.Owner);
        return scopes.WriteAsync(FlowResourceKinds.Flow, expected.Owner, AuthorizationPermissions.ResourcesRead, async token =>
        {
            var receipt = await flows.VerifyCatalogPublicationAsync(expected, token);
            await VerifyNativeIdentityAsync(receipt, token);
            return receipt;
        }, cancellationToken);
    }

    private async Task VerifyNativeIdentityAsync(FlowCatalogPublicationReceipt receipt, CancellationToken cancellationToken)
    {
        var native = await identities.GetIdentityByUidAsync(receipt.ResourceUid, cancellationToken);
        if (native is null || native.Uid != receipt.ResourceUid || native.Kind != FlowResourceKinds.Flow || native.ScopeRef != receipt.Owner
            || native.Namespace != receipt.Flow.Namespace || native.Name != receipt.Flow.Value)
            throw new FlowValidationException("flow_catalog_publication_stale", "The exact Flow identity recorded in the receipt is unavailable.");
    }

    private static void RequireWorkspace(ResourceScopeRef target)
    {
        if (target.Kind != ResourceScopeKind.Workspace)
            throw new ResourceScopePolicyException("Choose an explicit Workspace for the Flow publication.");
    }
}
