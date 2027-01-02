using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement;

/// <summary>The provider's installed identity and immutable origin are independent of the logical catalogue address.</summary>
public sealed record ResourceCatalogOriginEvidence(string Format, ResourceScopeRef Scope, JsonElement Details);

/// <summary>Verified publication metadata. The manifest document and binding values are excluded.</summary>
public sealed record ResourceCatalogMaterializationProof(
    ResourceCatalogReference Reference,
    ResourceCatalogOriginEvidence Origin,
    string IndexDigest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManifestPath,
    string ContentDigest,
    string CanonicalDigest,
    string CanonicalFormat)
{
    public string Fingerprint()
    {
        ResourceManifestCatalogReader.ValidateReference(Reference);
        if (ManifestPath is not null)
            ResourceManifestCatalogReader.ValidatePath(ManifestPath);
        if (!ResourceManifestCatalogReader.IsDigest(IndexDigest) || !ResourceManifestCatalogReader.IsDigest(ContentDigest)
            || !ResourceManifestCatalogReader.IsDigest(CanonicalDigest) || CanonicalFormat != ResourceManifestCatalogContract.CanonicalFormat)
            throw Invalid("catalog_materialization_digest_invalid", "The receipt requires exact index, raw manifest and canonical SHA-256 digests.");
        if (Origin.Scope == default || string.IsNullOrWhiteSpace(Origin.Format) || Origin.Format.Length > 128
            || Origin.Format.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')
            || Origin.Details.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(Origin.Details.GetRawText()) > 16 * 1024)
            throw Invalid("catalog_materialization_origin_invalid", "The receipt requires bounded, versioned origin evidence.");
        return ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(this, JsonSerializerOptions.Web));
    }

    public void ValidateCreation(Resource resource, ResourceScopeRef target)
    {
        if (resource.ScopeRef != target || resource.Uid != Guid.Empty || resource.Generation != 1
            || Reference.Manifest.Kind != resource.Kind || Reference.Manifest.Namespace != resource.Namespace
            || Reference.Manifest.Name != resource.Name)
            throw Invalid("catalog_materialization_target_mismatch", "The receipt must identify the newly created resource and its exact owner.");
    }

    private static ResourceValidationException Invalid(string code, string message) => new([new(code, message)]);
}

public sealed record ResourceCatalogMaterializationReceipt(
    ResourceCatalogMaterializationProof Proof, ResourceIdentitySnapshot Native);

/// <summary>Stores an immutable receipt atomically with the owning family's resource creation.</summary>
public interface IResourceCatalogMaterializationStore
{
    Task<ResourceCatalogMaterializationReceipt?> FindCatalogMaterializationAsync(
        ResourceScopeRef owner, string fingerprint, CancellationToken cancellationToken);

    Task<ResourceCatalogMaterializationReceipt> CreateWithCatalogMaterializationAsync<T>(
        ResourceScopeRef owner, T resource, ResourceCatalogMaterializationProof proof, CancellationToken cancellationToken) where T : Resource;
}
