using System.Security.Cryptography;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Packs;

/// <summary>Retains reviewed distributions in the Instance catalogue independently from installation.</summary>
public sealed class PackImportService(IPackArchiveReader archiveReader, PackProfileCatalog profiles, IPackArtifactStore artifacts,
    IResourceStore resources, IRequestContextScopeFactory scopes, TimeProvider time, IResourceLifecycleStore? lifecycle = null)
{
    private const string HistoryKind = "PackImportHistory";

    public async Task<PackAvailableVersionPage> ListRetainedVersionsAsync(PackIdentity? identity, int limit,
        PackAvailableVersionCursor? cursor, CancellationToken cancellationToken, string? exactVersion = null)
    {
        const int maximumPageSize = 100;
        var (packOffset, versionOffset) = cursor ?? new(0, 0);
        if (limit is < 1 or > maximumPageSize || packOffset is < 0 or > int.MaxValue - maximumPageSize || versionOffset < 0)
            throw new PackValidationException("pack_catalogue_page_invalid", "Choose a valid Pack catalogue continuation.");
        if (identity is { } pack)
            PackAuthoringService.ValidateCoordinate(pack.Publisher, pack.Name, exactVersion ?? "1.0.0");

        var items = new List<PackAvailableVersion>(limit);
        while (true)
        {
            var histories = await ReadHistoryPageAsync(identity, packOffset, limit + 1, cancellationToken);
            for (var index = 0; index < Math.Min(limit, histories.Count); index++)
            {
                var history = histories[index].Value;
                var entries = exactVersion is null ? history.Entries : history.Entries.Where(entry => entry.Index.Version == exactVersion).ToArray();
                var unlisted = lifecycle is null ? null : await lifecycle.FindUnlistedTargetsAsync(
                    entries.Select(entry => PublicationTarget(history, entry.Index.Version)).ToArray(), cancellationToken);
                for (var version = index == 0 ? versionOffset : 0; version < entries.Count; version++)
                {
                    var entry = entries[entries.Count - version - 1];
                    if (unlisted?.Contains(PublicationTarget(history, entry.Index.Version)) == true) continue;
                    if (items.Count == limit)
                        return new(items, new(checked(packOffset + index), version));
                    items.Add(PackProfileCatalog.AvailableVersion(entry.Index, history.Uid));
                }
            }
            if (histories.Count <= limit) return new(items, null);
            packOffset = checked(packOffset + limit);
            versionOffset = 0;
        }
    }

    private async Task<IReadOnlyList<StoredResource<ImportHistory>>> ReadHistoryPageAsync(PackIdentity? identity, int offset,
        int size, CancellationToken cancellationToken)
    {
        using var scope = scopes.PushSystem();
        if (identity is not { } pack)
            return await resources.ListExactAsync<ImportHistory>(ResourceScopeRef.Instance, HistoryKind, offset, size, cancellationToken);
        if (offset != 0) return [];
        var match = await resources.GetExactAsync<ImportHistory>(Address(pack), cancellationToken);
        return match is null ? [] : [match];
    }

    public async Task<PackAvailableVersion?> ReadRetainedVersionAsync(PackArchivePin pin, CancellationToken cancellationToken)
    {
        var (history, entry) = await FindRetainedArchiveAsync(pin, cancellationToken);
        return history is null || entry is null ? null : PackProfileCatalog.AvailableVersion(entry.Index, history.Uid);
    }

    public async Task<ResolvedPackProfile?> ReadRetainedProfileAsync(Guid catalogueUid, PackProfileSelection selection,
        CancellationToken cancellationToken)
    {
        if (catalogueUid == Guid.Empty || selection is not { Source: null, Archive: not null }) return null;
        var (history, exact) = await FindRetainedArchiveAsync(selection.Archive, cancellationToken);
        if (history?.Uid != catalogueUid || exact is null) return null;
        if ($"sha256:{exact.Artifact.Sha256}" != selection.Archive.ArchiveDigest) throw InvalidArtifact();
        await using var archive = await artifacts.OpenReadAsync(exact.Artifact, cancellationToken);
        if (archive.CanSeek && archive.Length != exact.Artifact.Length) throw InvalidArtifact();
        return await profiles.GetAsync(archive, selection, cancellationToken);
    }

    private async Task<(ImportHistory? History, ImportEntry? Entry)> FindRetainedArchiveAsync(PackArchivePin pin, CancellationToken cancellationToken)
    {
        PackAuthoringService.ValidateCoordinate(pin.Identity.Publisher, pin.Identity.Name, pin.Version);
        using var scope = scopes.PushSystem();
        var retained = (await resources.GetExactAsync<ImportHistory>(Address(pin.Identity), cancellationToken))?.Value;
        if (retained is null || retained.ScopeRef != ResourceScopeRef.Instance) return (null, null);
        return (retained, retained.Entries.SingleOrDefault(entry => entry.Proof.Archive == pin));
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

    private static ResourceLifecycleTarget PublicationTarget(ImportHistory history, string version) =>
        new(history.Uid, new(ResourceScopeRef.Instance, history.Namespace, ResourceLifecycleKinds.PackArchiveVersion, history.Name), version);

    private static PackValidationException StalePreview() => new("pack_import_preview_changed", "Review the exact Pack distribution again before importing it.");

    private static PackValidationException InvalidArtifact() => new("pack_import_artifact_invalid", "The retained archive cannot be verified.");

    private sealed record ImportCandidate(PackProfileIndex Index, PackImportProof Proof, string? LocalFileName);

    private sealed record ImportEntry(PackProfileIndex Index, PackImportProof Proof, string? LocalFileName,
        PackArtifactReference Artifact, DateTimeOffset ImportedAt);

    private sealed record ImportHistory : Resource
    {
        public IReadOnlyList<ImportEntry> Entries { get; init; } = [];
    }

    public sealed class ArchiveIdentityContributor(IResourceStore resources) : IResourceIdentityContributor
    {
        public async Task<ResourceLifecycleIdentity?> GetLifecycleIdentityAsync(Guid uid, string? version, CancellationToken cancellationToken)
        {
            if (version is null || await resources.GetIdentityByUidAsync(uid, cancellationToken) is not
                { ScopeRef: var owner, Kind: HistoryKind } identity || owner != ResourceScopeRef.Instance)
                return null;

            var stored = await resources.GetExactAsync<ImportHistory>(new(owner, identity.Namespace, HistoryKind, identity.Name), cancellationToken);
            if (stored is null || stored.Value.Uid != uid || !stored.Value.Entries.Any(entry => entry.Index.Version == version)) return null;

            var target = PublicationTarget(stored.Value, version);
            return new(identity with
            {
                Kind = target.Address.Kind,
                Version = version,
                ETag = stored.ETag,
                AccessPolicySource = identity.AccessPolicySource ?? new(uid, owner, identity.Namespace, HistoryKind)
            }, stored.Value.Governance, version);
        }

        // The native store supplies the history identity and inventory entry.
        public Task<ResourceIdentitySnapshot?> GetIdentityByUidAsync(Guid uid, CancellationToken cancellationToken) =>
            Task.FromResult<ResourceIdentitySnapshot?>(null);

        public Task<IReadOnlyList<ResourceInventoryEntry>> ListExactInventoryAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ResourceInventoryEntry>>([]);
    }
}
