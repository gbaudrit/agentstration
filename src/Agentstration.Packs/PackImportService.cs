using System.Security.Cryptography;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Packs;

/// <summary>Retains reviewed distributions in the Instance catalogue independently from installation.</summary>
public sealed class PackImportService(IPackArchiveReader archiveReader, PackProfileCatalog profiles, IPackArtifactStore artifacts,
    IResourceStore resources, IRequestContextScopeFactory scopes, TimeProvider time)
{
    private const string HistoryKind = "PackImportHistory";

    public async Task<PackAvailableVersionPage> ListRetainedVersionsAsync(PackIdentity? identity, int limit,
        PackAvailableVersionCursor? cursor, CancellationToken cancellationToken, string? exactVersion = null)
    {
        const int maximumPageSize = 100;
        var (packOffset, versionOffset) = cursor ?? new(0, 0);
        if (limit is < 1 or > maximumPageSize || packOffset is < 0 or > int.MaxValue - maximumPageSize || versionOffset < 0)
            throw new PackValidationException("pack_catalogue_page_invalid", "Choose a valid Pack catalogue continuation.");
        IReadOnlyList<StoredResource<ImportHistory>> histories;
        using (scopes.PushSystem())
        {
            if (identity is not { } exactIdentity)
                histories = await resources.ListExactAsync<ImportHistory>(ResourceScopeRef.Instance, HistoryKind, packOffset, limit + 1, cancellationToken);
            else
            {
                PackAuthoringService.ValidateCoordinate(exactIdentity.Publisher, exactIdentity.Name, exactVersion ?? "1.0.0");
                var match = await resources.GetExactAsync<ImportHistory>(Address(exactIdentity), cancellationToken);
                histories = packOffset == 0 && match is not null ? [match] : [];
            }
        }
        var items = new List<PackAvailableVersion>(limit);
        for (var index = 0; index < Math.Min(limit, histories.Count); index++)
        {
            var history = histories[index].Value;
            var entries = exactVersion is null ? history.Entries : history.Entries.Where(entry => entry.Index.Version == exactVersion).ToArray();
            for (var version = index == 0 ? versionOffset : 0; version < entries.Count; version++)
            {
                if (items.Count == limit)
                    return new(items, new(packOffset + index, version));
                var entry = entries[entries.Count - version - 1];
                items.Add(PackProfileCatalog.AvailableVersion(entry.Index, history.Uid));
            }
        }
        return new(items, histories.Count > limit ? new(packOffset + limit, 0) : null);
    }

    public async Task<ResolvedPackProfile?> ReadRetainedProfileAsync(Guid catalogueUid, PackProfileSelection selection,
        CancellationToken cancellationToken)
    {
        if (catalogueUid == Guid.Empty || selection is not { Source: null, Archive: { Identity: { } identity } }) return null;
        PackAuthoringService.ValidateCoordinate(identity.Publisher, identity.Name, selection.Archive.Version);
        StoredResource<ImportHistory>? history;
        using (scopes.PushSystem())
            history = await resources.GetExactAsync<ImportHistory>(Address(identity), cancellationToken);
        if (history?.Value is not { ScopeRef: { } owner } retained || owner != ResourceScopeRef.Instance || retained.Uid != catalogueUid
            || retained.Entries.SingleOrDefault(entry => entry.Proof.Archive == selection.Archive) is not { } exact)
            return null;
        if ($"sha256:{exact.Artifact.Sha256}" != selection.Archive.ArchiveDigest) throw InvalidArtifact();
        await using var archive = await artifacts.OpenReadAsync(exact.Artifact, cancellationToken);
        if (archive.CanSeek && archive.Length != exact.Artifact.Length) throw InvalidArtifact();
        return await profiles.GetAsync(archive, selection, cancellationToken);
    }

    public async Task<PackImportPreview> PreviewArchiveAsync(Stream stream, string fileName, CancellationToken cancellationToken) =>
        await PreviewAsync(await archiveReader.ReadAsync(stream, fileName, cancellationToken), null, cancellationToken);

    public async Task<PackImportPreview> PreviewSourceAsync(SourcePackSelection selection, CancellationToken cancellationToken)
    {
        var (archive, source) = await profiles.ReadSourceAsync(selection, cancellationToken);
        return await PreviewAsync(archive, source, cancellationToken);
    }

    public async Task<PackImportResult> ImportArchiveAsync(Stream stream, string fileName, string? expectedArchiveDigest,
        CancellationToken cancellationToken)
    {
        if (expectedArchiveDigest is null || !expectedArchiveDigest.StartsWith("sha256:", StringComparison.Ordinal)
            || expectedArchiveDigest.Length != 71)
            throw StalePreview();
        var archive = await archiveReader.ReadAsync(stream, fileName, cancellationToken);
        var candidate = CreateCandidate(archive, null);
        if (candidate.Proof.Archive.ArchiveDigest != expectedArchiveDigest) throw StalePreview();
        return await ImportAsync(archive, candidate, cancellationToken);
    }

    public async Task<PackImportResult> ImportSourceAsync(PackImportProof expected, CancellationToken cancellationToken)
    {
        if (expected.Source?.Selection is not { } selection || expected.Archive is null) throw StalePreview();
        var (archive, source) = await profiles.ReadSourceAsync(selection, cancellationToken);
        var candidate = CreateCandidate(archive, source);
        if (candidate.Proof != expected) throw StalePreview();
        return await ImportAsync(archive, candidate, cancellationToken);
    }

    private async Task<PackImportPreview> PreviewAsync(PackArchive archive, PackProfileSourcePin? source, CancellationToken cancellationToken)
    {
        var candidate = CreateCandidate(archive, source);
        using var scope = scopes.PushSystem();
        var history = await resources.GetExactAsync<ImportHistory>(Address(candidate.Index.Identity), cancellationToken);
        var validation = Compare(candidate, history?.Value.Entries ?? [], out _);
        return new(archive.Manifest.Metadata, candidate.Proof, candidate.LocalFileName, candidate.Index.Profiles, validation);
    }

    private async Task<PackImportResult> ImportAsync(PackArchive archive, ImportCandidate candidate, CancellationToken cancellationToken)
    {
        using var scope = scopes.PushSystem();
        var address = Address(candidate.Index.Identity);
        PackArtifactReference? artifact = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var history = await resources.GetExactAsync<ImportHistory>(address, cancellationToken);
            var entries = history?.Value.Entries ?? [];
            switch (Compare(candidate, entries, out var existing))
            {
                case PackImportValidation.AlreadyImported:
                    await VerifyArtifactAsync(existing!.Artifact, candidate.Proof.Archive.ArchiveDigest, cancellationToken);
                    return Result(existing, alreadyImported: true);
                case PackImportValidation.ArchiveConflict:
                    throw new PackValidationException("pack_import_archive_conflict", "This Pack version is already retained with different archive bytes.");
                case PackImportValidation.ProfileConflict:
                    throw new PackValidationException("pack_import_profile_conflict", "This Pack changes the content of a previously retained profile version.");
            }

            if (artifact is null)
            {
                artifact = await artifacts.SaveAsync(archive.Content, archive.Source, cancellationToken);
                if (artifact.Length != archive.Content.Length) throw InvalidArtifact();
                await VerifyArtifactAsync(artifact, candidate.Proof.Archive.ArchiveDigest, cancellationToken);
            }

            var entry = new ImportEntry(candidate.Index, candidate.Proof, candidate.LocalFileName, artifact, time.GetUtcNow());
            var value = history?.Value ?? new ImportHistory
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = address.Kind,
                ScopeRef = address.ScopeRef,
                Metadata = new() { Name = address.Name }
            };
            try
            {
                await resources.PutExactAsync(address.ScopeRef, value with { Entries = [.. entries, entry] },
                    history?.ETag, ifNoneMatch: history is null, cancellationToken);
                return Result(entry, alreadyImported: false);
            }
            catch (ResourceConcurrencyException)
            {
                // Recheck the winning durable history before publishing any competing archive or profile pin.
            }
        }
        throw new ResourceConcurrencyException("The Pack import catalogue changed during publication. Review and retry the import.");
    }

    private async Task VerifyArtifactAsync(PackArtifactReference artifact, string digest, CancellationToken cancellationToken)
    {
        if ($"sha256:{artifact.Sha256}" != digest) throw InvalidArtifact();
        try
        {
            await using var stream = await artifacts.OpenReadAsync(artifact, cancellationToken);
            if (stream.CanSeek && stream.Length != artifact.Length) throw InvalidArtifact();
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
            if (hash != artifact.Sha256) throw InvalidArtifact();
        }
        catch (FileNotFoundException)
        {
            throw InvalidArtifact();
        }
    }

    private static ImportCandidate CreateCandidate(PackArchive archive, PackProfileSourcePin? source)
    {
        var index = PackProfileCatalog.ReadIndex(archive);
        PackAuthoringService.ValidateCoordinate(index.Identity.Publisher, index.Identity.Name, index.Version);
        var localFileName = source is null ? archive.Source : null;
        return new(index, new(new(index.Identity, index.Version, index.ArchiveDigest), source), localFileName);
    }

    private static PackImportValidation Compare(ImportCandidate candidate, IReadOnlyList<ImportEntry> retained, out ImportEntry? replay)
    {
        replay = retained.FirstOrDefault(entry => entry.Index.Version == candidate.Index.Version);
        if (replay is not null)
            return replay.Index.ArchiveDigest == candidate.Index.ArchiveDigest
                ? PackImportValidation.AlreadyImported : PackImportValidation.ArchiveConflict;
        return retained.Any(entry => candidate.Index.FindVersionConflict(entry.Index) == PackProfileVersionConflict.ProfileContent)
            ? PackImportValidation.ProfileConflict : PackImportValidation.Ready;
    }

    private static PackImportResult Result(ImportEntry entry, bool alreadyImported) =>
        new(entry.Proof, entry.LocalFileName, entry.ImportedAt, alreadyImported);

    private static ScopedResourceAddress Address(PackIdentity identity) =>
        new(ResourceScopeRef.Instance, ResourceNamespace.Default, HistoryKind, identity.ResourceName);

    private static PackValidationException StalePreview() => new("pack_import_preview_changed", "Review the exact Pack distribution again before importing it.");

    private static PackValidationException InvalidArtifact() => new("pack_import_artifact_invalid", "The retained archive cannot be verified.");

    private sealed record ImportCandidate(PackProfileIndex Index, PackImportProof Proof, string? LocalFileName);

    private sealed record ImportEntry(PackProfileIndex Index, PackImportProof Proof, string? LocalFileName,
        PackArtifactReference Artifact, DateTimeOffset ImportedAt);

    private sealed record ImportHistory : Resource
    {
        public IReadOnlyList<ImportEntry> Entries { get; init; } = [];
    }
}
