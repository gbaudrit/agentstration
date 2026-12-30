using Agentstration.Flows;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Flows.Storage.Abstractions;

/// <summary>Verified local catalogue pins supplied by the Core provisioning adapter.</summary>
public sealed record FlowLocalCatalogEvidence(
    InstallationUid Installation, ResourceCatalogReference Reference, string IndexDigest,
    string ContentDigest, string CanonicalDigest, string CanonicalFormat);

/// <summary>Private Flow store evidence for one immutable publication.</summary>
public sealed record FlowCatalogPublicationReceipt(
    FlowLocalCatalogEvidence Evidence, ResourceScopeRef Owner, FlowId Flow,
    Guid ResourceUid, string PublishedVersion, string PublicationETag, string DefinitionHash)
{
    public static FlowCatalogPublicationReceipt FromPublication(
        FlowResource definition, FlowVersion publication, FlowLocalCatalogEvidence evidence, string publicationETag)
    {
        if (definition.ScopeRef.Kind != ResourceScopeKind.Workspace || definition.Uid == Guid.Empty
            || definition.ActiveVersion is not null || definition.Governance.IsManaged || publication.Governance.IsManaged
            || publication.ScopeRef != definition.ScopeRef || publication.FlowId != definition.Id
            || publication.Version != definition.Version || publication.ResourceUid != definition.Uid
            || publication.Graph is not null || publication.DefinitionHash != FlowDefinitionHash.Compute(publication.Definition)
            || evidence.Installation.Value == Guid.Empty || evidence.Reference.Catalog.Provider != "local"
            || evidence.Reference.Manifest.Kind != FlowResourceKinds.Flow
            || evidence.Reference.Manifest.Name != definition.Id.Value || evidence.Reference.Manifest.Namespace != definition.Id.Namespace)
            throw new FlowValidationException("flow_catalog_publication_invalid", "The verified catalogue unit must produce a new, inactive Flow publication in the exact Workspace.");

        return new(evidence, definition.ScopeRef, definition.Id, definition.Uid,
            publication.Version, publicationETag, publication.DefinitionHash!);
    }
}
