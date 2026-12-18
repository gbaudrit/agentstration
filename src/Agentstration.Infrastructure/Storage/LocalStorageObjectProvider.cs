using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Storage;

/// <summary>Atomic bounded local content and idempotency state, partitioned by exact Storage UID.</summary>
public sealed class LocalStorageObjectProvider(LocalStoragePaths paths, TimeProvider clock, StorageContentOptions? options = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly StorageContentOptions limits = options ?? new();
    private string? AllocationMarker { get; init; }
    private sealed record Entry(AscProviderObject Item, byte[] Content);
    private sealed record Receipt(string Fingerprint, AscProviderObject Item, DateTimeOffset Expires);
    // Keep the allocation first so inspection can check the partition without loading every object.
    private sealed record State(string? Allocation, Dictionary<string, Entry> Objects, Dictionary<string, Receipt> Receipts);

    internal LocalStorageObjectProvider BindAllocation(StorageRevisionReference partition, string configurationDigest) =>
        new(paths, clock, limits) { AllocationMarker = Marker(partition, configurationDigest) };

    internal static string Marker(StorageRevisionReference partition, string digest) => $"{partition.StorageUid:N}:{digest}";
    internal static string MarkerPath(string directory) => LocalStoragePaths.Checked(Path.Combine(directory, "store-configuration.json"));
    internal static string ContentPath(string directory) => LocalStoragePaths.Checked(Path.Combine(directory, "objects.json"));
    internal static async Task<bool> MatchesAsync(string path, string marker, CancellationToken ct) =>
        File.Exists(path) && new FileInfo(LocalStoragePaths.Checked(path)).Length == marker.Length && await File.ReadAllTextAsync(path, ct) == marker;

    // Managed partitions are created exclusively by store.ensure. A direct Storage still allocates lazily.
    private string WriteDirectory(StorageRevisionReference storage)
    {
        if (AllocationMarker is null) return paths.EnsureDirectoryFor(storage);
        var directory = paths.DirectoryFor(storage);
        AscValidation.Require(Directory.Exists(directory), "provider_unavailable", "The Store allocation is missing.");
        return directory;
    }

    internal static async Task<bool> InventoryMatchesAsync(string directory, string marker, CancellationToken ct)
    {
        await using var stream = new FileStream(ContentPath(directory), FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        // A managed header contains only a partition GUID and a SHA-256 digest.
        var header = new byte[256];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        try
        {
            var reader = new Utf8JsonReader(header.AsSpan(0, read), isFinalBlock: false, state: default);
            return reader.Read() && reader.TokenType == JsonTokenType.StartObject
                && reader.Read() && reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("allocation"u8)
                && reader.Read() && reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(marker);
        }
        catch (JsonException) { return false; }
    }

    internal static async Task<bool> InitializeAsync(string directory, string marker, CancellationToken ct)
    {
        var empty = new State(marker, new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        var path = ContentPath(directory);
        // A crash before publishing the allocation marker can leave the initial empty state.
        if (File.Exists(path)) return await MatchesAsync(path, JsonSerializer.Serialize(empty, Json), ct);
        await CommitAsync(directory, empty, ct);
        return true;
    }

    public async Task<AscProviderObject> WriteAsync(StorageRevisionReference storage, AscAccessContext context,
        LocalContentWrite request, CancellationToken cancellationToken)
    {
        Validate(store: storage, context);
        AscValidation.Require(context.Policy.CanWrite, "forbidden", "Write is not authorized.");
        AscValidation.Require(request.Content.Length <= Math.Min(context.Policy.MaxWriteBytes, Math.Min(limits.MaximumWriteBytes, limits.MaximumObjectBytes)), "limit_exceeded", "Write limit exceeded.");
        request = request with { Content = request.Content.ToArray() };
        var directory = WriteDirectory(storage);
        await using var lease = await LockAsync(directory, cancellationToken);
        // Validate again after waiting for another process, at the commit boundary.
        AscValidation.RequestId(request.RequestId);
        AscValidation.DemandKey(context, request.Key);
        AscValidation.Deadline(request.NotAfter, clock);
        if (request.ExpectedVersion is not null) AscValidation.RequestId(request.ExpectedVersion);
        var state = await ReadStateAsync(directory, cancellationToken);
        var identity = AscValidation.Digest(JsonSerializer.SerializeToUtf8Bytes(new
        { context.Store, context.Subject, context.AuthorizationRevision, request.RequestId }, Json));
        var fingerprint = AscValidation.Digest(JsonSerializer.SerializeToUtf8Bytes(new { context, request }, Json));
        if (state.Receipts.TryGetValue(identity, out var previous))
        {
            AscValidation.Require(previous.Fingerprint == fingerprint, "idempotency_conflict", "The request identity was reused.");
            return previous.Item;
        }
        foreach (var expired in state.Receipts.Where(r => r.Value.Expires <= clock.GetUtcNow()).Select(r => r.Key).ToArray())
            state.Receipts.Remove(expired);
        AscValidation.Require(state.Receipts.Count < limits.LocalMaximumReceipts, "capacity_exceeded", "The write receipt capacity has been reached.");
        state.Objects.TryGetValue(request.Key, out var current);
        AscValidation.Require(request.ExpectedVersion is null ? current is null : current?.Item.Version == request.ExpectedVersion,
            "conflict", "The object exists or the selected version is stale.");
        AscValidation.Require((current is not null || state.Objects.Count < limits.LocalMaximumObjects)
            && state.Objects.Values.Sum(v => v.Content.LongLength) - (current?.Content.Length ?? 0) + request.Content.Length <= limits.LocalMaximumStoreBytes,
            "capacity_exceeded", "The local store capacity has been reached.");
        var item = new AscProviderObject(request.Key, Guid.NewGuid().ToString("N"), request.Content.Length,
            AscValidation.Digest(request.Content));
        state.Objects[request.Key] = new(item, request.Content.ToArray());
        state.Receipts[identity] = new(fingerprint, item, request.NotAfter);
        await CommitAsync(directory, state, cancellationToken);
        return item;
    }

    public async Task<bool> RetireAsync(StorageRevisionReference storage, AscAccessContext context, StorageObject exact, CancellationToken cancellationToken)
    {
        Validate(storage, context);
        AscValidation.DemandKey(context, exact.Key);
        var directory = WriteDirectory(storage);
        await using var lease = await LockAsync(directory, cancellationToken);
        var state = await ReadStateAsync(directory, cancellationToken);
        if (!state.Objects.TryGetValue(exact.Key, out var entry)) return true;
        AscValidation.Require(entry.Item.Version == exact.Version && entry.Item.Length == exact.Length && entry.Item.Sha256 == exact.Sha256,
            "version_unavailable", "The result no longer matches the exact retirement receipt.");
        state.Objects.Remove(exact.Key);
        await CommitAsync(directory, state, cancellationToken);
        return true;
    }

    public async Task<AscProviderPage> ListAsync(StorageRevisionReference storage, AscAccessContext context,
        string prefix, string? after, int limit, CancellationToken cancellationToken)
    {
        Validate(store: storage, context);
        AscValidation.Prefix(prefix);
        AscValidation.Require(context.Policy.CanList && prefix.StartsWith(context.Policy.Prefix, StringComparison.Ordinal),
            "forbidden", "The list scope is not authorized.");
        AscValidation.Require(limit > 0 && limit <= context.Policy.MaxPageSize, "limit_exceeded", "Invalid page size.");
        var state = await SnapshotAsync(storage, cancellationToken);
        var page = state.Objects.Values.Select(e => e.Item)
            .Where(item => AscValidation.Allows(context.Policy, item.Key) && item.Key.StartsWith(prefix, StringComparison.Ordinal)
                && (after is null || string.CompareOrdinal(item.Key, after) > 0))
            .OrderBy(item => item.Key, StringComparer.Ordinal).Take(limit == int.MaxValue ? limit : limit + 1).ToArray();
        return new(page.Take(limit).ToArray(), page.Length > limit ? page[limit - 1].Key : null);
    }

    public async Task<AscProviderObject> StatAsync(StorageRevisionReference storage, AscAccessContext context,
        string key, string? version, CancellationToken cancellationToken)
    {
        AscValidation.Require(context.Policy.CanStat, "forbidden", "Stat is not authorized.");
        return (await FindAsync(storage, context, key, version, cancellationToken)).Item;
    }

    public async Task<LocalContentRead> ReadAsync(StorageRevisionReference storage, AscAccessContext context,
        string key, string? version, long offset, int maximumBytes, CancellationToken cancellationToken)
    {
        AscValidation.Require(context.Policy.CanRead, "forbidden", "Read is not authorized.");
        AscValidation.Require(offset >= 0 && maximumBytes > 0 && maximumBytes <= Math.Min(context.Policy.MaxReadBytes, limits.MaximumReadBytes),
            "limit_exceeded", "Invalid read range.");
        var entry = await FindAsync(storage, context, key, version, cancellationToken);
        AscValidation.Require(offset <= entry.Content.Length, "invalid_request", "Offset exceeds the object length.");
        var content = entry.Content.AsSpan((int)offset, (int)Math.Min(maximumBytes, entry.Content.Length - offset)).ToArray();
        return new(entry.Item, content, offset + content.Length == entry.Content.Length);
    }

    private async Task<State> SnapshotAsync(StorageRevisionReference storage, CancellationToken cancellationToken)
    {
        var directory = paths.DirectoryFor(storage);
        if (AllocationMarker is null) return await ReadStateAsync(directory, cancellationToken);
        AscValidation.Require(Directory.Exists(directory), "provider_unavailable", "The Store allocation is missing.");
        await using var lease = await LockAsync(directory, cancellationToken);
        return await ReadStateAsync(directory, cancellationToken);
    }

    private async Task<State> ReadStateAsync(string directory, CancellationToken cancellationToken)
    {
        AscValidation.Require(!File.Exists(RetiredPath(directory)), "forbidden", "The Store allocation has been retired.");
        var path = ContentPath(directory);
        if (AllocationMarker is { } marker)
            AscValidation.Require(await MatchesAsync(MarkerPath(directory), marker, cancellationToken) && File.Exists(path),
                "provider_unavailable", "The original Store allocation is unavailable.");
        else if (!File.Exists(path)) return new(null, new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        // The byte quota counts decoded content; state also contains base64 and bounded metadata/receipts.
        var maximumStateBytes = limits.LocalMaximumStoreBytes * 2m
            + ((long)limits.LocalMaximumObjects + limits.LocalMaximumReceipts) * 4096 + 65536;
        AscValidation.Require(stream.Length <= maximumStateBytes, "storage_state_invalid", "The local storage state exceeds its bound.");
        var state = await JsonSerializer.DeserializeAsync<State>(stream, Json, cancellationToken)
            ?? throw new AscException("storage_state_invalid", "The local storage state is invalid.");
        AscValidation.Require(state.Allocation == AllocationMarker, "storage_state_invalid", "The inventory does not belong to this allocation.");
        AscValidation.Require(state.Objects is not null && state.Receipts is not null
            && state.Objects.Count <= limits.LocalMaximumObjects && state.Receipts.Count <= limits.LocalMaximumReceipts,
            "storage_state_invalid", "The local storage inventory is invalid.");
        foreach (var (key, entry) in state.Objects)
        {
            AscValidation.Item(entry.Item);
            AscValidation.Require(key == entry.Item.Key && entry.Item.Length == entry.Content.Length
                && AscValidation.Digest(entry.Content) == entry.Item.Sha256,
                "storage_state_invalid", "The local storage content failed its integrity check.");
        }
        return state;
    }

    private static async Task CommitAsync(string directory, State state, CancellationToken cancellationToken)
    {
        var destination = ContentPath(directory);
        var temporary = LocalStoragePaths.Checked(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp"));
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, state, Json, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            LocalStoragePaths.Checked(destination);
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static async Task<FileStream> LockAsync(string directory, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = LocalStoragePaths.Checked(Path.Combine(directory, "write.lock"));
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken); }
        }
    }

    internal static string RetiredPath(string directory) => LocalStoragePaths.Checked(Path.Combine(directory, "retired-store"));

    private async Task<Entry> FindAsync(StorageRevisionReference storage, AscAccessContext context,
        string key, string? version, CancellationToken cancellationToken)
    {
        Validate(store: storage, context);
        AscValidation.DemandKey(context, key);
        var state = await SnapshotAsync(storage, cancellationToken);
        var entry = state.Objects.GetValueOrDefault(key)
            ?? throw new AscException("not_found", "The object was not found.");
        AscValidation.Require(entry.Item.Version == version, "version_unavailable", "The selected object version is unavailable.");
        return entry;
    }

    private static void Validate(StorageRevisionReference store, AscAccessContext context)
    {
        StorageContentValidation.Context(context);
        AscValidation.Require(context.Store.StoreId == store.StorageUid.ToString("N") && context.Store.Revision == store.BindingDigest,
            "forbidden", "The provider context does not match the exact logical Storage.");
    }
}

public sealed record LocalContentWrite(string RequestId, DateTimeOffset NotAfter, string Key, byte[] Content, string? ExpectedVersion);
public sealed record LocalContentRead(AscProviderObject Item, byte[] Content, bool EndOfObject);
