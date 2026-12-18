using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Microsoft.Extensions.Caching.Memory;

namespace Agentstration.Infrastructure.Runtime;

internal sealed class RuntimeDataSourceQueryContinuations(IRuntimeExecutionStateStore states, TimeProvider clock) : IDisposable
{
    private const string StateType = "data-source-query-continuation";
    private const string Prefix = "p_";
    private readonly MemoryCache transient = new(new MemoryCacheOptions { SizeLimit = 1024 });

    public async Task<JsonElement?> ResolveAsync(RuntimeGovernedToolRequest request, CancellationToken ct)
    {
        if (request.Arguments is not { ValueKind: JsonValueKind.Object } arguments
            || !arguments.TryGetProperty("request", out var body) || body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("cursor", out var cursor) || cursor.ValueKind != JsonValueKind.String
            || cursor.GetString() is not { } handle || !handle.StartsWith(Prefix, StringComparison.Ordinal))
            return request.Arguments;

        if (handle.Length != Prefix.Length + 22) throw Unavailable();
        var key = Key(request, handle);
        CursorState? state;
        if (request.TransientPayloads)
            transient.TryGetValue(key, out state);
        else
            state = (await states.GetExactAsync(key.Scope, key.RunId, StateType, key.Handle, ct))?.Payload.Deserialize<CursorState>();
        if (state is null || state.ExpiresAt <= clock.GetUtcNow() || state.Owner != Owner(request))
            throw Unavailable();

        var expanded = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        expanded["request"]!["cursor"] = state.Cursor;
        return JsonSerializer.SerializeToElement(expanded);
    }

    public async Task<JsonElement?> ShortenAsync(RuntimeGovernedToolRequest request, JsonElement? result, CancellationToken ct)
    {
        if (result is not { ValueKind: JsonValueKind.Object } response
            || !response.TryGetProperty("nextCursor", out var next) || next.ValueKind == JsonValueKind.Null)
            return result;

        var now = clock.GetUtcNow();
        if (next.ValueKind != JsonValueKind.String || next.GetString() is not { Length: > 0 } cursor
            || !response.TryGetProperty("result", out var page) || page.ValueKind != JsonValueKind.Object
            || !page.TryGetProperty("cursorExpiresAt", out var expiry) || expiry.ValueKind != JsonValueKind.String
            || !expiry.TryGetDateTimeOffset(out var expiresAt) || expiresAt <= now)
            throw Unavailable();

        var handle = Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        var key = Key(request, handle);
        var state = new CursorState(Owner(request), cursor, expiresAt);
        if (request.TransientPayloads)
        {
            transient.Set(key, state, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = expiresAt - now });
            if (!transient.TryGetValue(key, out _)) throw Unavailable();
        }
        else if (!await states.TryCreateAsync(new(key.Scope, key.RunId, StateType, key.Handle,
            JsonSerializer.SerializeToElement(state), now), ct))
            throw Unavailable();

        var shortened = JsonNode.Parse(response.GetRawText())!.AsObject();
        shortened["nextCursor"] = handle;
        return JsonSerializer.SerializeToElement(shortened);
    }

    public void Dispose() => transient.Dispose();

    private static CursorKey Key(RuntimeGovernedToolRequest request, string handle) =>
        new(request.ExecutionScopeRef, request.RunId, handle);

    private static CursorOwner Owner(RuntimeGovernedToolRequest request) =>
        new(request.WorkspaceId, request.TenantId, request.PrincipalId, request.LogicalScopeRef ?? request.ExecutionScopeRef,
            request.Agent.AgentId, request.Agent.ParticipantId, request.StepExecutionId, request.Tool.Id, request.Tool.Uid, request.Tool.Generation);

    private static ToolDefinitionInvocationException Unavailable() =>
        new("data_source_query_cursor_unavailable", "This Query continuation is unavailable. Call the Tool again without a cursor.")
        { IsPublicDiagnostic = true };

    private sealed record CursorKey(ResourceScopeRef Scope, string RunId, string Handle);
    private sealed record CursorOwner(WorkspaceId Workspace, Guid Tenant, Guid Principal, ResourceScopeRef Consumer,
        Guid Agent, string Participant, Guid? Step, string Tool, Guid? ToolUid, long? ToolGeneration);
    private sealed record CursorState(CursorOwner Owner, string Cursor, DateTimeOffset ExpiresAt);
}
