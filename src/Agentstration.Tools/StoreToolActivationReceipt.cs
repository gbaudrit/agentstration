using System.Text.Json;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Tools;

internal sealed record StoreToolActivationProof(Guid ApplicationId, string ActionKey,
    ScopedResourceAddress Tool, Guid ToolUid, long ToolGeneration, string ToolETag,
    ScopedResourceAddress Installation, Guid InstallationUid, long InstallationGeneration,
    ScopedResourceAddress Profile, Guid ProfileUid, string ProfileDigest, string MappingDigest)
{
    internal void Validate()
    {
        if (ApplicationId == Guid.Empty || !Metadata(ActionKey) || Tool.Kind != ToolResourceKinds.Tool
            || Tool.ScopeRef != ResourceScopeRef.Instance || ToolUid == Guid.Empty || ToolGeneration < 1 || !Metadata(ToolETag)
            || Installation.Kind != ExtensionKinds.ExtensionRegistration || Installation.ScopeRef != Tool.ScopeRef
            || Installation.Namespace != Tool.Namespace || InstallationUid == Guid.Empty || InstallationGeneration < 1
            || Profile.Kind != "StoreProfileVersion" || Profile.ScopeRef != Tool.ScopeRef || ProfileUid == Guid.Empty
            || !Metadata(ProfileDigest) || !Metadata(MappingDigest))
            throw new ToolResourceValidationException("An exact Store Tool activation proof is required.");
    }

    private static bool Metadata(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256;
}

internal sealed record StoreToolActivationReceipt(StoreToolActivationProof Proof, long ToolGeneration, string ToolETag);

internal interface IStoreToolActivationReceiptStore
{
    Task<StoredResource<ToolResource>> ActivateWithReceiptAsync(ToolResource enabled, StoreToolActivationProof proof, CancellationToken cancellationToken);
    Task<StoreToolActivationReceipt?> FindStoreToolActivationAsync(StoreToolActivationProof proof, CancellationToken cancellationToken);
}

// Storage-only envelope data. A normal resource serialization has no member for it.
internal static class StoreToolActivationReceiptDocument
{
    private const string Property = "$storeToolActivation";

    internal static string Serialize(ToolResource tool, StoreToolActivationProof proof, JsonSerializerOptions options)
    {
        var payload = JsonSerializer.SerializeToNode(tool, options)!.AsObject();
        var receipt = new StoreToolActivationReceipt(proof, tool.Generation, tool.ETag!);
        payload.Add(Property, JsonSerializer.SerializeToNode(receipt, options));
        return payload.ToJsonString(options);
    }

    internal static StoreToolActivationReceipt? Read(string payload, StoredResource<ToolResource> current,
        StoreToolActivationProof proof, JsonSerializerOptions options)
    {
        using var document = JsonDocument.Parse(payload);
        if (!document.RootElement.TryGetProperty(Property, out var value)) return null;
        var receipt = value.Deserialize<StoreToolActivationReceipt>(options);
        var tool = current.Value;
        return receipt?.Proof == proof && receipt.ToolGeneration == tool.Generation && receipt.ToolETag == current.ETag
            && tool.Uid == proof.ToolUid && tool.Definition.Enabled && tool.Generation == checked(proof.ToolGeneration + 1)
            && current.ETag != proof.ToolETag ? receipt : null;
    }
}
