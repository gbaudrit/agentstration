using System.Security.Cryptography;

namespace Agentstration.Infrastructure.Sources;

internal static class SourceSnapshotArtifactVerification
{
    internal static async Task VerifyStoredAsync(Stream stream, SourceSnapshotArtifactReference reference,
        CancellationToken cancellationToken)
    {
        if (!stream.CanSeek || stream.Length != reference.Length || reference.Length <= 0)
            throw InvalidStoredArtifact();
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        var remaining = reference.Length;
        while (remaining > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
            if (read == 0) throw InvalidStoredArtifact();
            hash.AppendData(buffer.AsSpan(0, read));
            remaining -= read;
        }
        if (stream.Length != reference.Length
            || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), reference.Sha256, StringComparison.Ordinal))
            throw InvalidStoredArtifact();
        stream.Position = 0;
    }

    private static SourceValidationException InvalidStoredArtifact() =>
        new("source_snapshot_integrity_mismatch", "The stored Source snapshot does not match the pinned length or digest.");

    internal static string VerifyIntegrity(MaterializedSourceRevision content)
    {
        if (content.Content.IsEmpty)
            throw new SourceRetrievalException("source_archive_empty", "The source provider returned an empty archive.");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content.Content.Span));
        if (!string.Equals(content.Integrity.Algorithm, "sha256", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(content.Integrity.Digest, sha256, StringComparison.OrdinalIgnoreCase))
            throw new SourceRetrievalException("source_integrity_mismatch", "The materialized source archive does not match its integrity metadata.");
        return sha256;
    }
}
