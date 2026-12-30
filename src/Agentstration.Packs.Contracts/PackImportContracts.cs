using System.Text.Json.Serialization;

namespace Agentstration.Packs.Contracts;

public static class PackImportLimits
{
    public const int MaximumUploadBytes = 17 * 1024 * 1024;
}

public sealed record PackImportProof(PackArchivePin Archive, PackProfileSourcePin? Source = null);

[JsonConverter(typeof(JsonStringEnumConverter<PackImportValidation>))]
public enum PackImportValidation
{
    [JsonStringEnumMemberName("ready")] Ready,
    [JsonStringEnumMemberName("alreadyImported")] AlreadyImported,
    [JsonStringEnumMemberName("archiveConflict")] ArchiveConflict,
    [JsonStringEnumMemberName("profileConflict")] ProfileConflict
}

public sealed record PackImportPreview(PackMetadata Metadata, PackImportProof Proof, string? LocalFileName,
    IReadOnlyList<PackProfilePin> Profiles, PackImportValidation Validation);

public sealed record PackImportResult(PackImportProof Proof, string? LocalFileName, DateTimeOffset ImportedAt, bool AlreadyImported);
