using System.Security.Cryptography;

namespace Agentstration.Infrastructure.Sources;

internal static class SourceSnapshotArtifactVerification
{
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
