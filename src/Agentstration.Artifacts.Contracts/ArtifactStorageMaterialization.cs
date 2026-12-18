using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;

namespace Agentstration.Artifacts.Contracts;

/// <summary>Exact physical evidence for produced content, without an expiring access token.</summary>
public sealed record ArtifactStorageMaterialization(WorkspaceId WorkspaceId, StorageContentRequest Target,
    string Key, string? Version, long Length, string Sha256, StoragePublicationReference? Publication = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResolvedDataContract? RecordContract { get; init; }
}

public sealed record RegisterStoredArtifactRequest(string Identity, string ProducerFlowRunId,
    ScopedResourceAddress ProducerResource, string ProducerExecutionId, string MediaType,
    ArtifactStorageMaterialization Materialization, string? ProducerFlowStepId = null,
    Guid ProducerUid = default, long ProducerGeneration = 0, ResolvedDataContract? DataContract = null,
    IReadOnlyDictionary<string, string>? Provenance = null);

public interface IStoredArtifactRegistrar
{
    Task<FlowRunArtifactResource> RegisterStoredAsync(RegisterStoredArtifactRequest request, CancellationToken cancellationToken);
}

public sealed record ArtifactStorageReferenceLimits
{
    public const string SectionName = "Agentstration:ArtifactStorageReferences";
    public const int DefaultMaximumReferenceCharacters = 131_072;
    public const int DefaultMaximumStoreReferenceCharacters = 2_500_000;

    public int MaximumReferenceCharacters { get; init; } = DefaultMaximumReferenceCharacters;
    public int MaximumStoreReferenceCharacters { get; init; } = DefaultMaximumStoreReferenceCharacters;

    public void Validate()
    {
        if (MaximumReferenceCharacters < 1 || MaximumReferenceCharacters >= Array.MaxLength
            || MaximumStoreReferenceCharacters < 1 || MaximumStoreReferenceCharacters >= Array.MaxLength)
            throw new InvalidOperationException($"{SectionName} requires positive limits that fit an in-memory reference.");
    }
}

public static class ArtifactStorageReferences
{
    private const string Prefix = "artifact-storage-v4.";
    private static readonly ArtifactStorageReferenceLimits DefaultLimits = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string PublicationIdentity(StoragePublicationReference reference) =>
        reference.Records is not null
            ? "record-publication:" + reference.Target.Storage.StorageUid.ToString("N") + ":" + reference.Key
                + ":" + reference.Records.DocumentPublication?.Target.Collection.StoreUid.ToString("N")
                + ":" + reference.Records.DocumentPublication?.Target.CollectionUid.ToString("N")
                + ":" + reference.Records.DocumentPublication?.Publication.Id + ":" + reference.Version
        : reference.Document is { } document
            ? "document-publication:" + reference.Target.Storage.StorageUid.ToString("N")
                + ":" + document.Publication.Target.Collection.StoreUid.ToString("N") + ":" + document.Publication.Target.CollectionUid.ToString("N")
                + ":" + document.Publication.Publication.Id + ":" + document.DocumentId
            : "publication:" + reference.Target.Storage.StorageUid.ToString("N") + ":" + reference.Key;
    public static FlowRunArtifactId Identity(WorkspaceId workspaceId, string identity)
    {
        var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{workspaceId.Value:N}:{identity}"));
        return new(new Guid(digest.AsSpan(0, 16)));
    }
    public static string Encode(ArtifactStorageMaterialization value, ArtifactStorageReferenceLimits? limits = null) =>
        Prefix + Convert.ToBase64String(SerializeWithinLimit(value, limits));

    public static void ValidateSize(ArtifactStorageMaterialization value, ArtifactStorageReferenceLimits? limits = null) =>
        _ = SerializeWithinLimit(value, limits);

    private static byte[] SerializeWithinLimit(ArtifactStorageMaterialization value, ArtifactStorageReferenceLimits? limits)
    {
        // Contract evidence belongs to catalogue metadata; physical reads need only exact membership.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value with { RecordContract = null }, Json);
        var characters = Prefix.Length + (bytes.LongLength + 2) / 3 * 4;
        var maximum = MaximumLength(value, limits ?? DefaultLimits);
        if (characters > maximum)
            throw new ArtifactValidationException("artifact_storage_reference_limit", FormattableString.Invariant(
                $"The Artifact materialization requires {characters} encoded characters and exceeds the configured limit of {maximum}."));
        return bytes;
    }

    private static int MaximumLength(ArtifactStorageMaterialization value, ArtifactStorageReferenceLimits limits) =>
        value.Publication?.Store is null ? limits.MaximumReferenceCharacters : limits.MaximumStoreReferenceCharacters;

    public static ArtifactStorageMaterialization? Parse(string value, ArtifactStorageReferenceLimits? limits = null)
    {
        if (!value.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var effective = limits ?? DefaultLimits;
        try
        {
            if (value.Length > Math.Max(effective.MaximumReferenceCharacters, effective.MaximumStoreReferenceCharacters)) throw new FormatException();
            var decoded = JsonSerializer.Deserialize<ArtifactStorageMaterialization>(Convert.FromBase64String(value[Prefix.Length..]), Json)
                ?? throw new FormatException();
            if (value.Length > MaximumLength(decoded, effective)) throw new FormatException();
            return decoded;
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        { throw new ArtifactValidationException("artifact_storage_reference_invalid", "Invalid Artifact materialization reference."); }
    }
}
