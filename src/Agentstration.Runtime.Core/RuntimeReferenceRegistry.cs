using System.Text;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed record RuntimeReferenceRun(
    ResourceScopeRef Scope, string RootRunId, RuntimeAssignmentId AssignmentId, Guid PrincipalId, bool TransientPayloads)
{
    internal RuntimeRunScope? Execution { get; init; }

    internal static RuntimeReferenceRun Authorized(RuntimeWorkerAssignment assignment, RuntimeExecutionMaterial material) =>
        new(assignment.ExecutionScopeRef, assignment.TargetRunId, assignment.Id, material.PrincipalId, assignment.TransientPayloads)
        {
            Execution = new(material.TenantId, material.WorkspaceId, material.PrincipalId)
            {
                LogicalScopeRef = material.LogicalScopeRef,
                Delegation = material.VerifiedOrigin?.Delegation
            }
        };
}

public sealed record RuntimeReferenceValue(string Origin, string Location, string Value);

/// <summary>Stores ordinary values in the exact Run and owner that supplied them.</summary>
public sealed partial class RuntimeReferenceRegistry(
    IRuntimeExecutionStateStore states, IRuntimeDeferredPayloadProtector protector, TimeProvider timeProvider,
    IRuntimeDocumentDisclosure? documents = null, IRuntimeRunExecutionScope? executionScopes = null,
    IRuntimeDirectQueryAuthority? queryAuthority = null)
{
    private const string StateType = "runtime-references";
    private const string StateId = "values";
    private const int MaximumEntries = 256;
    private const int MaximumValueBytes = 8192;
    private const int MaximumTransientRuns = 256;
    private const int MaximumTransientBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan DurableLifetime = TimeSpan.FromDays(2);
    private static readonly TimeSpan TransientLifetime = TimeSpan.FromMinutes(15);
    private readonly object transientLock = new();
    private readonly Dictionary<(ResourceScopeRef Scope, string RootRunId), TransientBag> transient = [];
    private int transientBytes;

    public Task<IReadOnlyList<string>> RegisterAsync(
        RuntimeReferenceRun run, IReadOnlyList<RuntimeReferenceValue> values, CancellationToken cancellationToken)
    {
        if (values.Any(value => value.Origin.StartsWith('@'))) throw Unavailable();
        return RegisterCoreAsync(run, values, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> RegisterCoreAsync(
        RuntimeReferenceRun run, IReadOnlyList<RuntimeReferenceValue> values, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Validate(run);
        if (values.Count == 0) return [];
        if (values.Count > MaximumEntries || values.Any(value => value.Value.Length == 0
            || Encoding.UTF8.GetByteCount(value.Value) > MaximumValueBytes
            || value.Origin.Length is 0 or > 64 || value.Location.Length is 0 or > 512))
            throw new RuntimeGovernedOperationException("reference_limit", "The values exceed the reference registry limits.");

        if (run.TransientPayloads)
        {
            lock (transientLock)
            {
                var now = timeProvider.GetUtcNow();
                PurgeTransient(now);
                var key = (run.Scope, run.RootRunId);
                var current = transient.GetValueOrDefault(key);
                var bag = current?.Bag ?? NewBag(run);
                VerifyOwner(run, bag);
                var (updated, handles) = Register(bag, values);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(updated).Length;
                var after = transientBytes - (current?.Bytes ?? 0) + bytes;
                if (after > MaximumTransientBytes || current is null && transient.Count >= MaximumTransientRuns)
                    throw Capacity();
                transient[key] = new(updated, bytes, current?.ExpiresAt ?? now + TransientLifetime);
                transientBytes = after;
                return handles;
            }
        }

        for (var attempt = 0; attempt < 12; attempt++)
        {
            var now = timeProvider.GetUtcNow();
            var stored = await states.GetExactAsync(run.Scope, run.RootRunId, StateType, StateId, cancellationToken);
            if (stored is { } record && record.CreatedAt + DurableLifetime <= now)
                throw Unavailable();
            var bag = stored is null ? NewBag(run) : Read(run, stored);
            VerifyOwner(run, bag);
            var (updated, handles) = Register(bag, values);
            if (ReferenceEquals(bag, updated)) return handles;
            var payload = protector.Protect(run.Scope, run.AssignmentId, Purpose(run), JsonSerializer.SerializeToElement(updated));
            var state = new RuntimeExecutionState(run.Scope, run.RootRunId, StateType, StateId,
                JsonSerializer.SerializeToElement(payload), stored?.CreatedAt ?? now);
            if (stored is null
                ? await states.TryCreateAsync(state, cancellationToken)
                : await states.TryReplaceAsync(state, stored.Payload.GetRawText(), cancellationToken))
                return handles;
        }

        throw new RuntimeGovernedOperationException("reference_registry_busy", "The reference registry is busy.");
    }

    public async Task<string?> ResolveAsync(RuntimeReferenceRun run, string alias, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(alias, "N", out _)) return null;
        var bag = await ReadBagAsync(run, cancellationToken);
        return bag?.Entries.FirstOrDefault(entry => entry.Alias == alias && !entry.Value.Origin.StartsWith('@'))?.Value.Value;
    }

    private async Task<ReferenceBag?> ReadBagAsync(RuntimeReferenceRun run, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Validate(run);
        var now = timeProvider.GetUtcNow();
        ReferenceBag? bag;
        if (run.TransientPayloads)
        {
            lock (transientLock)
            {
                PurgeTransient(now);
                bag = transient.GetValueOrDefault((run.Scope, run.RootRunId))?.Bag;
            }
        }
        else
        {
            var stored = await states.GetExactAsync(run.Scope, run.RootRunId, StateType, StateId, cancellationToken);
            bag = stored is null || stored.CreatedAt + DurableLifetime <= now ? null : Read(run, stored);
        }

        if (bag is null) return null;
        VerifyOwner(run, bag);
        return bag;
    }

    public async Task<bool> IsRegisteredAsync(ResourceScopeRef scope, string runId, bool transientPayloads,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (transientPayloads)
        {
            lock (transientLock)
                return transient.ContainsKey((scope, runId));
        }
        return await states.GetExactAsync(scope, runId, StateType, StateId, cancellationToken) is not null;
    }

    public async Task PurgeExpiredAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        lock (transientLock) PurgeTransient(now);
        await states.DeleteOlderThanAsync(StateType, now - DurableLifetime, cancellationToken);
    }

    public async Task DeleteAsync(ResourceScopeRef scope, string runId, CancellationToken cancellationToken)
    {
        lock (transientLock)
        {
            if (transient.Remove((scope, runId), out var removed))
                transientBytes -= removed.Bytes;
        }
        await states.DeleteExactAsync(scope, runId, StateType, cancellationToken);
    }

    private static (ReferenceBag Bag, IReadOnlyList<string> Handles) Register(
        ReferenceBag bag, IReadOnlyList<RuntimeReferenceValue> values)
    {
        var entries = bag.Entries.ToDictionary(entry => entry.Value);
        var handles = new string[values.Count];
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            if (!entries.TryGetValue(value, out var entry))
            {
                if (entries.Count == MaximumEntries) throw Capacity();
                entry = new(Guid.NewGuid().ToString("N"), value);
                entries.Add(value, entry);
            }
            handles[index] = $"[[v:{entry.Alias}]]";
        }
        return (entries.Count == bag.Entries.Length ? bag : bag with { Entries = entries.Values.ToArray() }, handles);
    }

    private void PurgeTransient(DateTimeOffset now)
    {
        foreach (var item in transient.Where(item => item.Value.ExpiresAt <= now).ToArray())
        {
            transientBytes -= item.Value.Bytes;
            transient.Remove(item.Key);
        }
    }

    private ReferenceBag Read(RuntimeReferenceRun run, RuntimeExecutionState stored)
    {
        try
        {
            return protector.Unprotect(run.Scope, run.AssignmentId, Purpose(run), stored.Payload.GetString()!)
                .Deserialize<ReferenceBag>() ?? throw Unavailable();
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException)
        {
            throw Unavailable();
        }
    }

    private static ReferenceBag NewBag(RuntimeReferenceRun run) => new(run.AssignmentId, run.PrincipalId, []);
    private static string Purpose(RuntimeReferenceRun run) => $"{StateType}:{run.RootRunId}";

    private static void VerifyOwner(RuntimeReferenceRun run, ReferenceBag bag)
    {
        if (bag.AssignmentId != run.AssignmentId || bag.PrincipalId != run.PrincipalId)
            throw Unavailable();
    }

    private static void Validate(RuntimeReferenceRun run)
    {
        if (string.IsNullOrWhiteSpace(run.RootRunId) || run.AssignmentId.Value == Guid.Empty || run.PrincipalId == Guid.Empty)
            throw Unavailable();
    }

    private static RuntimeGovernedOperationException Unavailable() =>
        new("reference_unavailable", "The reference is unavailable to this execution.");

    private static RuntimeGovernedOperationException Capacity() =>
        new("reference_limit", "The reference registry capacity has been reached.");

    private sealed record ReferenceBag(RuntimeAssignmentId AssignmentId, Guid PrincipalId, ReferenceEntry[] Entries);
    private sealed record ReferenceEntry(string Alias, RuntimeReferenceValue Value);
    private sealed record TransientBag(ReferenceBag Bag, int Bytes, DateTimeOffset ExpiresAt);
}
