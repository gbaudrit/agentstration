using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using YamlDotNet.Core;

namespace Agentstration.Infrastructure.Packs;

public sealed class ZipPackArchiveReader : IPackArchiveReader
{
    private const int MaximumEntries = 128;
    private const int MaximumFileBytes = 4 * 1024 * 1024;
    private const int MaximumExpandedBytes = 16 * 1024 * 1024;
    private const int MaximumArchiveBytes = MaximumExpandedBytes + 1024 * 1024;

    public async Task<PackArchive> ReadAsync(Stream archive, string source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (!archive.CanRead) throw new PackValidationException("pack_archive_unreadable", "The Pack archive stream is not readable.");
        var content = await ReadBoundedAsync(archive, MaximumArchiveBytes, cancellationToken);
        using var zip = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
        var files = zip.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name)).ToArray();
        if (files.Length == 0) throw new PackValidationException("pack_archive_empty", "The Pack archive is empty.");
        if (files.Length > MaximumEntries) throw new PackValidationException("pack_archive_entry_limit", $"A Pack archive can contain at most {MaximumEntries} files.");
        if (files.Any(IsSymbolicLink)) throw new PackValidationException("pack_archive_link_forbidden", "Pack archives cannot contain symbolic links.");
        if (files.Any(entry => entry.Length > MaximumFileBytes) || files.Sum(entry => entry.Length) > MaximumExpandedBytes)
            throw new PackValidationException("pack_archive_size_limit", "The expanded Pack archive exceeds the configured size limit.");

        var byPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in files)
        {
            var path = NormalizePath(entry.FullName);
            if (!byPath.TryAdd(path, entry)) throw new PackValidationException("pack_archive_path_duplicate", $"Archive path '{path}' is duplicated.");
        }

        if (!byPath.TryGetValue("pack.yaml", out var manifestEntry) && !byPath.TryGetValue("pack.yml", out manifestEntry) && !byPath.TryGetValue("pack.json", out manifestEntry))
            throw new PackValidationException("pack_manifest_missing", "The Pack archive must contain pack.yaml, pack.yml, or pack.json at its root.");
        var archiveFiles = new ArchiveFiles(byPath);
        var manifestBytes = await archiveFiles.ReadAsync(manifestEntry, cancellationToken);
        var manifestText = ReadText(manifestEntry, manifestBytes);
        var manifestDocument = Parse<JsonElement>(manifestEntry, manifestText);
        if (manifestDocument.ValueKind != JsonValueKind.Object
            || !manifestDocument.TryGetProperty("definition", out var definition) || definition.ValueKind != JsonValueKind.Object)
            throw new PackValidationException("pack_definition_missing", "The Pack manifest requires an object-valued 'definition'. The legacy 'spec' envelope is not supported.");
        var hasProfiles = definition.EnumerateObject().Any(property => property.Name.Equals("profiles", StringComparison.OrdinalIgnoreCase));
        var manifest = hasProfiles ? PackProfileIndexReader.ReadManifest(manifestBytes, manifestEntry.FullName)
            : Parse<PackManifest>(manifestEntry, manifestText);
        if (manifest.Definition.Resources is null)
            throw new PackValidationException("pack_resource_list_invalid", "The Pack resource list must be an array.");
        var (profileIndex, profileContents) = hasProfiles
            ? await PackProfileIndexReader.ReadAsync(manifest, content, archiveFiles.ReadClaimAsync, cancellationToken)
            : ((PackProfileIndex?)null, Array.Empty<PackProfileContent>());

        var documents = new List<PackResourceDocument>(manifest.Definition.Resources.Count);
        var legacyResourceFiles = new List<PackProfileFilePin>(manifest.Definition.Resources.Count);
        var legacyProfileByteCount = manifestBytes.LongLength;
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var declaredPath in manifest.Definition.Resources)
        {
            var path = NormalizePath(declaredPath);
            if (!listed.Add(path)) throw new PackValidationException("pack_resource_path_duplicate", $"Resource path '{path}' is listed more than once.");
            if (!byPath.TryGetValue(path, out var entry)) throw new PackValidationException("pack_resource_missing", $"Resource file '{path}' was not found in the archive.");
            if (IsPackManifest(path))
                throw new PackValidationException("pack_resource_manifest_self_reference", "The Pack manifest cannot be installed as a contained resource.");
            var bytes = await archiveFiles.ReadAsync(entry, cancellationToken);
            var text = ReadText(entry, bytes);
            var json = Parse<JsonElement>(entry, text);
            documents.Add(ReadDocument(path, json));
            legacyResourceFiles.Add(new(path, ResourceManifestCatalogReader.Digest(bytes)));
            legacyProfileByteCount += bytes.LongLength;
        }

        var safeSource = string.IsNullOrWhiteSpace(source) ? "local-archive" : Path.GetFileName(source.Trim());
        if (safeSource.Length > 256) safeSource = safeSource[..256];
        return new PackArchive(manifest, documents.AsReadOnly(), safeSource, content)
        {
            ProfileIndex = profileIndex,
            ProfileContents = profileContents,
            ManifestPin = new(NormalizePath(manifestEntry.FullName), ResourceManifestCatalogReader.Digest(manifestBytes)),
            LegacyResourceFiles = legacyResourceFiles.AsReadOnly(),
            LegacyProfileByteCount = legacyProfileByteCount
        };
    }

    private static PackResourceDocument ReadDocument(string path, JsonElement manifest)
    {
        if (manifest.ValueKind != JsonValueKind.Object) throw new PackValidationException("pack_resource_invalid", $"Resource '{path}' must be a JSON or YAML object.");
        var apiVersion = RequiredString(manifest, "apiVersion", path);
        var kind = RequiredString(manifest, "kind", path);
        if (!manifest.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object)
            throw new PackValidationException("pack_resource_metadata_invalid", $"Resource '{path}' requires metadata.");
        var name = RequiredString(metadata, "name", path);
        return new PackResourceDocument(path, apiVersion, kind, name, manifest.Clone());
    }

    private static string RequiredString(JsonElement value, string property, string path)
    {
        if (!value.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
            throw new PackValidationException("pack_resource_identity_invalid", $"Resource '{path}' requires a non-empty '{property}'.");
        return element.GetString()!;
    }

    private static string ReadText(ZipArchiveEntry entry, byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true, leaveOpen: false);
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException exception)
        {
            throw new PackValidationException("pack_file_encoding_invalid", $"Pack file '{entry.FullName}' is not valid UTF-8: {exception.Message}");
        }
    }

    private static T Parse<T>(ZipArchiveEntry entry, string text)
    {
        try
        {
            return IsJson(entry.Name)
                ? ResourceManifestSerializer.FromJson<T>(text)
                : ResourceManifestSerializer.FromYaml<T>(text);
        }
        catch (JsonException exception)
        {
            throw new PackValidationException("pack_file_json_invalid", $"Pack file '{entry.FullName}' contains invalid JSON: {exception.Message}");
        }
        catch (YamlException exception)
        {
            throw new PackValidationException("pack_file_yaml_invalid", $"Pack file '{entry.FullName}' contains invalid YAML: {exception.Message}");
        }
    }

    private static string NormalizePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new PackValidationException("pack_archive_path_invalid", "Pack archive paths cannot be empty.");
        var path = value.Replace('\\', '/').Trim();
        if (path.StartsWith('/') || Path.IsPathRooted(path)) throw new PackValidationException("pack_archive_path_invalid", $"Archive path '{value}' must be relative.");
        var segments = path.Split('/', StringSplitOptions.None);
        if (segments.Any(segment => segment is "" or "." or "..")) throw new PackValidationException("pack_archive_path_invalid", $"Archive path '{value}' is not safe.");
        return string.Join('/', segments);
    }

    private static bool IsPackManifest(string path) => path.Equals("pack.yaml", StringComparison.OrdinalIgnoreCase)
        || path.Equals("pack.yml", StringComparison.OrdinalIgnoreCase) || path.Equals("pack.json", StringComparison.OrdinalIgnoreCase);

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximumBytes, CancellationToken cancellationToken)
    {
        using var content = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (read > maximumBytes - content.Length)
                    throw new PackValidationException("pack_archive_size_limit", "The Pack archive exceeds the configured byte limit.");
                content.Write(buffer, 0, read);
            }
            return content.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private sealed class ArchiveFiles(IReadOnlyDictionary<string, ZipArchiveEntry> files)
    {
        private readonly Dictionary<ZipArchiveEntry, byte[]> contents = [];
        private int remainingBytes = MaximumExpandedBytes;

        internal Task<byte[]> ReadClaimAsync(string path, CancellationToken cancellationToken)
        {
            if (IsPackManifest(path) || !files.TryGetValue(path, out var entry) || entry.FullName != path)
                throw new PackValidationException("pack_profile_file_missing", "A Pack profile file must name an exact archive member other than the Pack manifest.");
            if (entry.Length > ResourceManifestCatalogContract.MaximumManifestBytes)
                throw new PackValidationException("pack_archive_size_limit", "A Pack profile file exceeds the configured manifest byte limit.");
            return ReadAsync(entry, cancellationToken);
        }

        internal async Task<byte[]> ReadAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (contents.TryGetValue(entry, out var existing)) return existing;
            await using var stream = entry.Open();
            var bytes = await ReadBoundedAsync(stream, Math.Min(MaximumFileBytes, remainingBytes), cancellationToken);
            if (bytes.LongLength != entry.Length)
                throw new PackValidationException("pack_archive_size_invalid", "An archive member does not match its declared length.");
            remainingBytes -= bytes.Length;
            contents.Add(entry, bytes);
            return bytes;
        }
    }

    private static bool IsJson(string name) => name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    private static bool IsSymbolicLink(ZipArchiveEntry entry) => ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;
}
