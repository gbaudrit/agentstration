using System.Text.Json;

namespace Agentstration.ResourceManagement.Contracts;

/// <summary>Identifies the current policy of a resource that owns a managed projection in the same scope.</summary>
public static class ResourceAccessPolicyLink
{
    public const string SourceUid = "agentstration.io/access-policy-source-uid";
    public const string SourceKind = "agentstration.io/access-policy-source-kind";

    public static (Guid Uid, string Kind)? Read(string payload)
    {
        using var json = JsonDocument.Parse(payload);
        var resource = json.RootElement;
        if (!resource.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object || !metadata.TryGetProperty("annotations", out var annotations)
            || annotations.ValueKind != JsonValueKind.Object || !annotations.TryGetProperty(SourceUid, out var uid)
            || uid.ValueKind != JsonValueKind.String || !uid.TryGetGuid(out var parsed) || parsed == Guid.Empty
            || !annotations.TryGetProperty(SourceKind, out var kind) || kind.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(kind.GetString()))
            return null;
        return (parsed, kind.GetString()!);
    }
}
