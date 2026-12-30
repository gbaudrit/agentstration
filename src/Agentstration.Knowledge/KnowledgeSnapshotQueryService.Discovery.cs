using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Knowledge;

public sealed partial class KnowledgeSnapshotQueryService
{
    private const string SearchKind = "KnowledgeSnapshotSearch";
    private readonly KnowledgeAccessOptions limits = options ?? new();

    // Only the original logical identities and a fingerprint of their visible metadata survive a restart.
    // The slot stores no provider locator, payload or reusable grant.
    private sealed record Entry(string Name, Guid Uid, string Fingerprint);
    private sealed record Search : Resource
    {
        public required DateTimeOffset ExpiresAt { get; init; }
        public required string Owner { get; init; }
        public required KnowledgeSnapshotListRequest Filters { get; init; }
        public required IReadOnlyList<Entry> Entries { get; init; }
    }

    private sealed record Continuation(string Kind, string Name, long Generation, Guid Uid, int Offset);

    public async Task<KnowledgeSnapshotListPage> ListAsync(KnowledgeSnapshotAccess access,
        KnowledgeSnapshotListRequest request, CancellationToken ct)
    {
        var scope = await AuthorizeAsync(access, true, ct);
        var owner = Fingerprint(new { access, scope.Workspace, scope.Consumer, scope.Caller.TenantId, scope.Caller.PrincipalId });
        if (request.Cursor is { } cursor)
            return await ContinueAsync(scope, owner, request, Open(cursor), ct);

        var size = request.PageSize ?? Math.Min(100, limits.DefaultDocumentPageSize);
        if (size is < 1 or > 100 || request.PublishedBefore <= request.PublishedFrom)
            throw new KnowledgeSnapshotException("knowledge_snapshot_filter_invalid", "Choose a valid publication interval and page size.");

        var entries = await DiscoverAsync(scope, request, ct);
        Search? search = null;
        if (entries.Length > size)
        {
            if (JsonSerializer.SerializeToUtf8Bytes(entries).Length > limits.MaximumDocumentBytes) throw Capacity();
            search = await SaveSearchAsync(scope, owner, request with { PageSize = size }, entries, ct);
        }
        // Authority may have changed during a long scan. Recheck even the first page at delivery.
        return await DeliverAsync(await AuthorizeAsync(access, true, ct), entries, search, 0, size, ct);
    }

    private async Task<Entry[]> DiscoverAsync(
        Scope scope, KnowledgeSnapshotListRequest request, CancellationToken ct)
    {
        const int batchSize = 1000;
        var visible = new Dictionary<Guid, (DateTimeOffset PublishedAt, Entry Entry)>();
        var started = clock.GetUtcNow();
        for (var skip = 0; ; skip = checked(skip + batchSize))
        {
            IReadOnlyList<StoredResource<KnowledgeSnapshotResource>> batch;
            using (scopes.Push(scope.Caller))
                batch = await resources.ListExactAsync<KnowledgeSnapshotResource>(scope.Workspace,
                    KnowledgeResourceKinds.KnowledgeSnapshot, skip, batchSize, ct);
            foreach (var stored in batch)
            {
                var snapshot = stored.Value;
                if (stored.UpdatedAt > started || snapshot.PublishedAt < request.PublishedFrom
                    || snapshot.PublishedAt >= request.PublishedBefore || visible.ContainsKey(snapshot.Uid)) continue;
                if (await DescribeAsync(scope, snapshot, ct) is { } item)
                    visible.Add(snapshot.Uid, (item.PublishedAt, new(item.SnapshotId, snapshot.Uid, Fingerprint(item))));
            }
            if (batch.Count < batchSize) break;
        }
        return visible.Values.OrderByDescending(value => value.PublishedAt)
            .ThenBy(value => value.Entry.Name, StringComparer.Ordinal)
            .Select(value => value.Entry).ToArray();
    }

    private async Task<KnowledgeSnapshotListItem?> DescribeAsync(Scope scope, KnowledgeSnapshotResource snapshot,
        CancellationToken ct)
    {
        var members = await MembersAsync(scope, snapshot, null, ct);
        return members.Length == 0 ? null : new(snapshot.Name, snapshot.PublishedAt, snapshot.ProducingVersion!,
            members.Select(member => new KnowledgeSnapshotListMember(member.Contribution!, member.ArtifactId)).ToArray());
    }

    private async Task<KnowledgeSnapshotListPage> ContinueAsync(Scope scope, string owner, KnowledgeSnapshotListRequest request,
        Continuation cursor, CancellationToken ct)
    {
        var search = await GetAsync<Search>(scope, new(scope.Workspace, ResourceNamespace.Default, SearchKind, cursor.Name), ct);
        if (search is null || search.Uid != cursor.Uid || search.Generation != cursor.Generation || search.Owner != owner
            || search.ExpiresAt <= clock.GetUtcNow() || search.Filters.PageSize is not { } size
            || request.PageSize is { } count && count != size
            || request.PublishedFrom is { } from && from != search.Filters.PublishedFrom
            || request.PublishedBefore is { } before && before != search.Filters.PublishedBefore
            || cursor.Offset < 1 || cursor.Offset >= search.Entries.Count) throw InvalidCursor();

        return await DeliverAsync(scope, search.Entries, search, cursor.Offset, size, ct);
    }

    private async Task<KnowledgeSnapshotListPage> DeliverAsync(Scope scope, IReadOnlyList<Entry> entries,
        Search? search, int offset, int size, CancellationToken ct)
    {
        var items = new List<KnowledgeSnapshotListItem>();
        foreach (var entry in entries.Skip(offset).Take(size))
        {
            var snapshot = await SnapshotAsync(scope, entry.Name, ct);
            if (snapshot.Uid != entry.Uid || await DescribeAsync(scope, snapshot, ct) is not { } item
                || Fingerprint(item) != entry.Fingerprint) throw InvalidCursor();
            items.Add(item);
        }
        if (search?.ExpiresAt <= clock.GetUtcNow()) throw InvalidCursor();
        var next = offset + items.Count;
        return search is null || next == entries.Count ? new(items, null)
            : new(items, Seal(search, next)) { CursorExpiresAt = search.ExpiresAt };
    }

    private async Task<Search> SaveSearchAsync(Scope scope, string owner, KnowledgeSnapshotListRequest filters,
        Entry[] entries, CancellationToken ct)
    {
        using var workspace = scopes.Push(scope.Caller);
        // Conditional reuse bounds persisted searches across processes. A replaced slot cannot revive an earlier cursor.
        var start = Random.Shared.Next(limits.MaximumSessions);
        for (var index = 0; index < limits.MaximumSessions; index++)
        {
            var name = FormattableString.Invariant($"snapshot-search-{((long)start + index) % limits.MaximumSessions:D3}");
            var previous = await resources.GetExactAsync<Search>(new(scope.Workspace, ResourceNamespace.Default, SearchKind, name), ct);
            if (previous is not null && previous.Value.ExpiresAt > clock.GetUtcNow()) continue;
            var search = new Search
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SearchKind,
                Metadata = new() { Name = name, Namespace = ResourceNamespace.Default },
                Uid = previous?.Value.Uid ?? Guid.Empty,
                Generation = previous is null ? 1 : checked(previous.Value.Generation + 1),
                ScopeRef = scope.Workspace,
                ExpiresAt = clock.GetUtcNow() + limits.DocumentCursorLifetime,
                Owner = owner,
                Filters = filters,
                Entries = entries
            };
            try { return (await resources.PutExactAsync(scope.Workspace, search, previous?.ETag, previous is null, ct)).Value; }
            catch (ResourceConcurrencyException) { }
        }
        throw Capacity();
    }

    private string Seal(Search search, int offset)
    {
        var cursor = protector.Protect(JsonSerializer.Serialize(new Continuation(SearchKind, search.Name, search.Generation, search.Uid, offset)));
        return cursor.Length <= limits.MaximumCursorCharacters ? cursor : throw Capacity();
    }

    private Continuation Open(string cursor)
    {
        if (cursor.Length == 0 || cursor.Length > limits.MaximumCursorCharacters) throw InvalidCursor();
        try
        {
            return JsonSerializer.Deserialize<Continuation>(protector.Unprotect(cursor)) is { Kind: SearchKind } value
                ? value : throw InvalidCursor();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw InvalidCursor(); }
    }

    private static string Fingerprint<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static KnowledgeSnapshotException InvalidCursor() =>
        new("knowledge_snapshot_cursor_invalid", "The Snapshot search is unavailable.");
    private static KnowledgeSnapshotException Capacity() =>
        new("knowledge_snapshot_search_limit", "Narrow the publication interval or try again later.");
}
