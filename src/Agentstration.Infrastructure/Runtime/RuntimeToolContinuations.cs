using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;

namespace Agentstration.Infrastructure.Runtime;

internal sealed class RuntimeToolContinuations(
    IRuntimeExecutionStateStore states, TimeProvider clock, IDataProtectionProvider? protection) : IDisposable
{
    internal const string StateType = "tool-continuation-v1";
    internal const int MaximumSlots = 256;
    private const string LegacyStateType = "data-source-query-continuation";
    private const string Prefix = "p_";
    private const int HandleLength = 24;
    private const int MaximumCursorBytes = 65_536;
    private const int MaximumContextBytes = 65_536;
    private static readonly SearchValues<char> HandleCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_");
    private static readonly SearchValues<char> SlotCharacters = SearchValues.Create("0123456789abcdef");
    private readonly MemoryCache transient = new(new MemoryCacheOptions { SizeLimit = 1024 });

    internal static RuntimeToolContinuation KnowledgeQuery { get; } =
        new(1, "/request/cursor", "/nextCursor") { ExpiryPath = "/result/cursorExpiresAt" };

    public static bool IsKnowledgeQuery(RuntimeExecutionToolMaterial tool) =>
        ReferenceEquals(tool.Continuation, KnowledgeQuery);

    public async Task<ResolvedToolContinuation> ResolveAsync(RuntimeGovernedToolRequest request, CancellationToken ct)
    {
        if (request.Tool.Continuation is not { } descriptor || request.Arguments is not { } arguments)
            return new(request.Arguments);

        var path = ToolRelayArguments.Segments(descriptor.InputPath);
        if (!TryRead(arguments, path, request.Tool, out var value) || value.ValueKind == JsonValueKind.Null)
            return new(arguments);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } handle)
            throw Unavailable(request.Tool);

        var knowledge = IsKnowledgeQuery(request.Tool);
        // Existing Knowledge callers can also pass a protected Query cursor directly.
        if (knowledge && !handle.StartsWith(Prefix, StringComparison.Ordinal)) return new(arguments);
        if (!IsHandle(handle)) throw Unavailable(request.Tool);

        ct.ThrowIfCancellationRequested();
        var key = Key(request, handle);
        CursorState? state = null;
        if (request.TransientPayloads)
        {
            transient.TryGetValue(key, out state);
        }
        else if (IsSlot(handle.AsSpan()[^2..]))
        {
            var stored = await states.GetExactAsync(key.Scope, key.RunId, StateType, handle[^2..], ct);
            if (stored?.ParentStateId == handle)
                state = ReadProtectedState(key, stored.Payload, request.Tool);
        }

        if (state is null && knowledge && !request.TransientPayloads)
        {
            var stored = await states.GetExactAsync(key.Scope, key.RunId, LegacyStateType, handle, ct);
            var legacy = stored?.Payload.Deserialize<LegacyCursorState>();
            if (legacy is not null && legacy.ExpiresAt > clock.GetUtcNow() && legacy.Owner == LegacyOwner(request))
                return new(Replace(arguments, path, legacy.Cursor), legacy.ExpiresAt);
        }

        if (state is null) throw Unavailable(request.Tool);
        if (state.Owner != Owner(request) || !knowledge && (state.Context is not { } original
            || !JsonElement.DeepEquals(original, CaptureContext(arguments, path))))
            throw Unavailable(request.Tool);
        if (state.ExpiresAt <= clock.GetUtcNow()) throw Unavailable(request.Tool, expired: true);
        return new(Replace(arguments, path, state.Cursor), state.ExpiresAt);
    }

    public async Task<JsonElement?> ShortenAsync(RuntimeGovernedToolRequest request, JsonElement? result, CancellationToken ct)
    {
        if (request.Tool.Continuation is not { } descriptor || result is not { } response) return result;
        var path = ToolRelayArguments.Segments(descriptor.ResultPath);
        if (!TryRead(response, path, request.Tool, out var next) || next.ValueKind == JsonValueKind.Null)
            return result;

        var now = clock.GetUtcNow();
        if (next.ValueKind != JsonValueKind.String || next.GetString() is not { Length: > 0 } cursor
            || Encoding.UTF8.GetByteCount(cursor) > MaximumCursorBytes)
            throw Unavailable(request.Tool);

        var expiresAt = GetExpiry(descriptor, response, request.Tool, now);
        if (request.RunDeadline is { } deadline && deadline < expiresAt) expiresAt = deadline;
        if (expiresAt <= now) throw Unavailable(request.Tool, expired: true);

        var context = IsKnowledgeQuery(request.Tool) ? (JsonElement?)null
            : CaptureContext(request.Arguments ?? JsonSerializer.SerializeToElement(new { }), ToolRelayArguments.Segments(descriptor.InputPath));
        if (context is { } pageContext && Encoding.UTF8.GetByteCount(pageContext.GetRawText()) > MaximumContextBytes)
            throw Unavailable(request.Tool);

        var state = new CursorState(Owner(request), cursor, expiresAt, context);
        var nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(15));
        var start = RandomNumberGenerator.GetInt32(MaximumSlots);
        if (request.TransientPayloads)
        {
            var handle = Handle(nonce, start);
            var key = Key(request, handle);
            ct.ThrowIfCancellationRequested();
            transient.Set(key, state, new MemoryCacheEntryOptions
            {
                Size = 1,
                Priority = CacheItemPriority.NeverRemove,
                AbsoluteExpirationRelativeToNow = expiresAt - now
            });
            if (!transient.TryGetValue(key, out _)) throw Capacity(request.Tool);
            return Replace(response, path, handle);
        }

        for (var index = 0; index < MaximumSlots; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (expiresAt <= clock.GetUtcNow()) throw Unavailable(request.Tool, expired: true);
            var handle = Handle(nonce, (start + index) % MaximumSlots);
            var key = Key(request, handle);
            var payload = JsonSerializer.SerializeToElement(Protector(key, request.Tool).Protect(JsonSerializer.Serialize(state)));
            if (!await states.TryCreateAsync(new(key.Scope, key.RunId, StateType, handle[^2..], payload, now, handle), ct))
                continue;
            ct.ThrowIfCancellationRequested();
            if (expiresAt <= clock.GetUtcNow()) throw Unavailable(request.Tool, expired: true);
            return Replace(response, path, handle);
        }

        throw Capacity(request.Tool);
    }

    public void Dispose() => transient.Dispose();

    private CursorState? ReadProtectedState(CursorKey key, JsonElement payload, RuntimeExecutionToolMaterial tool)
    {
        try { return JsonSerializer.Deserialize<CursorState>(Protector(key, tool).Unprotect(payload.GetString()!)); }
        catch (Exception exception) when (exception is CryptographicException or JsonException or InvalidOperationException or ArgumentNullException)
        { throw Unavailable(tool); }
    }

    private IDataProtector Protector(CursorKey key, RuntimeExecutionToolMaterial tool) =>
        protection?.CreateProtector("Agentstration.Runtime.ToolContinuation.v1", key.Scope.Value, key.RunId, key.Handle)
            ?? throw Unavailable(tool);

    private static DateTimeOffset GetExpiry(RuntimeToolContinuation descriptor, JsonElement response,
        RuntimeExecutionToolMaterial tool, DateTimeOffset now)
    {
        if (descriptor.LifetimeSeconds is { } seconds) return now.AddSeconds(seconds);
        if (!TryRead(response, ToolRelayArguments.Segments(descriptor.ExpiryPath!), tool, out var expiry)
            || expiry.ValueKind != JsonValueKind.String || !expiry.TryGetDateTimeOffset(out var value))
            throw Unavailable(tool);
        var limit = now.AddSeconds(ToolContinuationContract.MaximumLifetimeSeconds);
        return value <= limit ? value : limit;
    }

    private static bool TryRead(JsonElement document, string[] path, RuntimeExecutionToolMaterial tool, out JsonElement value)
    {
        value = document;
        foreach (var segment in path)
        {
            if (value.ValueKind != JsonValueKind.Object) return false;
            var found = false;
            foreach (var property in value.EnumerateObject())
            {
                if (!property.NameEquals(segment)) continue;
                if (found) throw Unavailable(tool);
                value = property.Value;
                found = true;
            }
            if (!found) return false;
        }
        return true;
    }

    private static JsonElement Replace(JsonElement document, string[] path, string replacement)
    {
        var root = JsonNode.Parse(document.GetRawText())!.AsObject();
        var parent = root;
        foreach (var segment in path[..^1])
            parent = parent[segment]!.AsObject();
        parent[path[^1]] = replacement;
        return JsonSerializer.SerializeToElement(root);
    }

    private static JsonElement CaptureContext(JsonElement arguments, string[] path)
    {
        var root = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        RemoveCursor(root, path);
        return JsonSerializer.SerializeToElement(root);

        static void RemoveCursor(JsonObject record, ReadOnlySpan<string> segments)
        {
            if (segments.Length == 1) record.Remove(segments[0]);
            else if (record[segments[0]] is JsonObject nested)
            {
                RemoveCursor(nested, segments[1..]);
                if (nested.Count == 0) record.Remove(segments[0]);
            }
        }
    }

    private static bool IsHandle(string value) =>
        value.Length == HandleLength && value.StartsWith(Prefix, StringComparison.Ordinal)
        && value.AsSpan(Prefix.Length).IndexOfAnyExcept(HandleCharacters) < 0;

    private static bool IsSlot(ReadOnlySpan<char> slot) => slot.IndexOfAnyExcept(SlotCharacters) < 0;

    private static string Handle(string nonce, int slot) => Prefix + nonce + slot.ToString("x2", CultureInfo.InvariantCulture);

    private static CursorKey Key(RuntimeGovernedToolRequest request, string handle) =>
        new(request.ExecutionScopeRef, request.RunId, handle);

    private static CursorOwner Owner(RuntimeGovernedToolRequest request) =>
        new(LegacyOwner(request), request.Agent.RevisionId, request.Agent.RevisionUid, request.ExecutionAssignmentId,
            request.VerifiedOrigin?.Occurrence.Uid,
            request.Tool.ScopeRef, request.Tool.Namespace, request.Tool.ProviderScopeRef, request.Tool.ProviderUid,
            request.Tool.ProviderGeneration, request.Tool.ContinuationPublicationUid, request.Tool.Continuation!);

    private static LegacyCursorOwner LegacyOwner(RuntimeGovernedToolRequest request) =>
        new(request.WorkspaceId, request.TenantId, request.PrincipalId, request.LogicalScopeRef ?? request.ExecutionScopeRef,
            request.Agent.AgentId, request.Agent.ParticipantId, request.StepExecutionId, request.Tool.Id, request.Tool.Uid, request.Tool.Generation);

    private static ToolDefinitionInvocationException Unavailable(RuntimeExecutionToolMaterial tool, bool expired = false) =>
        new(IsKnowledgeQuery(tool) ? "data_source_query_cursor_unavailable"
                : expired ? "tool_continuation_expired" : "tool_continuation_unavailable",
            expired ? "The Tool continuation has expired." : "The Tool continuation is unavailable.")
        { IsPublicDiagnostic = true };

    private static ToolDefinitionInvocationException Capacity(RuntimeExecutionToolMaterial tool) =>
        new(IsKnowledgeQuery(tool) ? "data_source_query_cursor_unavailable" : "tool_continuation_limit",
            "The execution has reached its Tool continuation limit.")
        { IsPublicDiagnostic = true };

    private sealed record CursorKey(ResourceScopeRef Scope, string RunId, string Handle);
    private sealed record LegacyCursorOwner(WorkspaceId Workspace, Guid Tenant, Guid Principal, ResourceScopeRef Consumer,
        Guid Agent, string Participant, Guid? Step, string Tool, Guid? ToolUid, long? ToolGeneration);
    private sealed record LegacyCursorState(LegacyCursorOwner Owner, string Cursor, DateTimeOffset ExpiresAt);
    private sealed record CursorOwner(LegacyCursorOwner Identity, string Revision, Guid RevisionUid, RuntimeAssignmentId? Assignment,
        Guid? Occurrence,
        ResourceScopeRef? ToolScope, ResourceNamespace ToolNamespace, ResourceScopeRef? ProviderScope, Guid? ProviderUid,
        long? ProviderGeneration, Guid? PublicationUid, RuntimeToolContinuation Descriptor);
    private sealed record CursorState(CursorOwner Owner, string Cursor, DateTimeOffset ExpiresAt, JsonElement? Context);
}

internal sealed record ResolvedToolContinuation(JsonElement? Arguments, DateTimeOffset? ExpiresAt = null);
