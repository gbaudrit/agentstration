using System.Security.Cryptography;

namespace Agentstration.Infrastructure.Sources;

public sealed class FileSystemSourceSnapshotArtifactStore(string rootPath) : ISourceSnapshotArtifactStore
{
    private readonly string root = EnsureRoot(rootPath);

    public async Task<SourceSnapshotArtifactReference> SaveAsync(
        MaterializedSourceRevision content,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sha256 = SourceSnapshotArtifactVerification.VerifyIntegrity(content);

        var key = $"{sha256}.source";
        var path = Resolve(key);
        try
        {
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await stream.WriteAsync(content.Content, cancellationToken);
        }
        catch (IOException) when (File.Exists(path))
        {
            await VerifyStoredArtifactAsync(path, content.Content.Length, sha256, cancellationToken);
        }
        return new(key, content.MediaType, sha256, content.Content.Length, content.ExpandedBytes, content.EntryCount);
    }

    public Task<Stream> OpenReadAsync(SourceSnapshotArtifactReference reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = Resolve(reference.StorageKey);
        if (!File.Exists(path)) throw new FileNotFoundException("The source snapshot artifact is unavailable.", reference.StorageKey);
        return Task.FromResult<Stream>(OpenStoredFile(path));
    }

    private static FileStream OpenStoredFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task VerifyStoredArtifactAsync(
        string path, int expectedLength, string expectedDigest, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = OpenStoredFile(path);
        if (stream.Length != expectedLength) throw StoredLengthMismatch();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[Math.Min(81920, expectedLength)];
        var remaining = expectedLength;
        while (remaining > 0)
        {
            var bytesRead = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken);
            if (bytesRead == 0) throw StoredLengthMismatch();
            hash.AppendData(buffer.AsSpan(0, bytesRead));
            remaining -= bytesRead;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (stream.Length != expectedLength) throw StoredLengthMismatch();
        if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), expectedDigest, StringComparison.Ordinal))
            throw new SourceRetrievalException("source_artifact_collision", "A stored source artifact has an unexpected SHA-256 digest.");
    }

    private static SourceRetrievalException StoredLengthMismatch() =>
        new("source_artifact_collision", "A stored source artifact has an unexpected length.");

    private string Resolve(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 96 || key.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0 || key.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("The source artifact storage key is invalid.", nameof(key));
        var path = Path.GetFullPath(Path.Combine(root, key));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The source artifact path is outside the configured store.");
        return path;
    }

    private static string EnsureRoot(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var full = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Directory.CreateDirectory(full);
        return full;
    }
}
