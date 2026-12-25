using System.Text.Json;

namespace Agentstration.Asc.Abstractions;

/// <summary>Exact immutable conversion declaration and the implementation that executes it.</summary>
public sealed record AscAdaptationPin(string Id, string Version, string Digest, string EngineRevision);

/// <summary>One admitted combination, never a Cartesian product of independently advertised capabilities.</summary>
public sealed record AscNativeProfile(string MediaType, string Encoding, string Mode,
    string SourceDigest, string MappingDigest, AscProfileReference Ingestion, AscAdaptationPin? Adaptation = null);

public sealed record AscNativeDescription(AscStoreTarget Target, IReadOnlyList<AscNativeProfile> Profiles, int MaximumInputBytes, int MaximumChunkBytes);

/// <summary>Exact content identity and a protected reference issued by the configured ASC content host.</summary>
public sealed record AscRetainedInput(AscStoreRef Store, string Key, string Version, string Reference)
{
    public string IdentityDigest() => AscDocumentValidation.Digest(
        JsonSerializer.SerializeToElement(new { Store, Key, Version }, AscContract.JsonOptions));
}

public sealed record AscNativeIngest(string RequestId, DateTimeOffset NotAfter, string PublicationId,
    AscNativeProfile Profile, int Length, string Sha256, string? ContentBase64 = null, string? SessionRef = null, AscRetainedInput? Retained = null);

/// <summary>Repeat the immutable input header on every chunk. Only the chunk carries its bytes and session.</summary>
public sealed record AscNativeChunk(string RequestId, AscNativeIngest Input, long Sequence, long Offset,
    bool Final, string ContentBase64, string? SessionRef = null);

public sealed record AscNativeChunkResult(string SessionRef, long Sequence, long WrittenBytes, bool Final);

public sealed record AscNativeAbort(string RequestId, AscNativeIngest Input, string SessionRef);

public sealed record AscNativeReceipt(AscNativeProfile Profile, AscIngestionReceipt Receipt, string? RetainedDigest = null);
