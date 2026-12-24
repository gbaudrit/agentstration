using System.Text;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;

namespace Agentstration.Infrastructure.Runtime;

/// <summary>Keeps admitted page payloads and private continuations in exact-scoped Runtime state.</summary>
public sealed class RuntimeFlowCollectionTraversal(
    IRuntimeExecutionStateStore storage,
    IEnumerable<IFlowCollectionSourceReader> readers,
    TimeProvider clock)
{
    internal const string StateType = "flow-collection-traversal";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaximumTraversalDuration = TimeSpan.FromHours(1);
    private readonly Dictionary<string, IFlowCollectionSourceReader> readers = readers.ToDictionary(reader => reader.Kind, StringComparer.Ordinal);

    public async Task<RuntimeFlowCollectionPage> ReadAsync(FlowRun run, ForeachFlowStepDefinition step, int index,
        JsonElement arguments, CancellationToken token)
    {
        if (run.TransientPayloads)
            throw Error("foreach_source_requires_durability", "A collection source requires durable execution state.");
        if (step.Source is not { } source || !source.IsValid()
            || arguments.ValueKind != JsonValueKind.Object || SizeOf(arguments) > FlowCollectionSource.MaximumArgumentBytes)
            throw Error("foreach_source_invalid", "A collection source requires bounded query arguments.");
        if (index < 0 || index >= source.MaximumPages || index > 0 && source.Mode == FlowCollectionReadMode.SingleRead)
            throw Error("foreach_source_page_limit", "The requested collection page is outside the traversal limit.");
        if (!readers.TryGetValue(source.Kind, out var reader))
            throw Error("foreach_source_unavailable", "The declared collection source kind is unavailable.");
        if (source.Mode == FlowCollectionReadMode.Paged && !reader.SupportsDurableContinuation(source))
            throw Error("foreach_source_continuation_unsupported", "The source cannot reopen a durable collection position.");

        var id = TraversalId(run, step.Name);
        using var timeout = new CancellationTokenSource(ReadTimeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
        var ct = deadline.Token;
        try
        {
            var context = new FlowCollectionSourceContext(run, step.Name, source, arguments);
            var admitted = await GetAdmissionAsync(run, id, ct);
            if (admitted is null)
            {
                if (index != 0) throw PositionUnavailable();
                var bounded = clock.GetUtcNow() + MaximumTraversalDuration;
                var lease = await reader.AdmitAsync(context, ct);
                ct.ThrowIfCancellationRequested();
                ValidateLease(lease);
                admitted = new(arguments.Clone(), lease, lease.ExpiresAt < bounded ? lease.ExpiresAt : bounded);
                if (!await SaveAsync(run, id, admitted, parentId: null, ct))
                    admitted = await GetAdmissionAsync(run, id, ct) ?? throw PositionUnavailable();
            }
            if (!JsonElement.DeepEquals(arguments, admitted.Arguments))
                throw Error("foreach_source_arguments_changed", "The arguments of an admitted collection cannot change.");
            EnsureActive(admitted, ct);

            context = context with { Arguments = admitted.Arguments };
            await reader.AuthorizeAsync(context, admitted.Lease, ct);
            var pages = await GetPagesAsync(run, id, ct);
            EnsureActive(admitted, ct);
            if (index < pages.Length)
                return pages[index].ToPage();
            if (index != pages.Length || pages.LastOrDefault() is { NextPosition: null })
                throw PositionUnavailable();

            var next = await reader.ReadAsync(context, admitted.Lease, pages.LastOrDefault()?.NextPosition, ct);
            EnsureActive(admitted, ct);
            var receipt = AdmitPage(run, step, source, index, pages, next);
            EnsureActive(admitted, ct);
            if (!await SaveAsync(run, $"{id}/{index}", receipt, id, ct))
            {
                pages = await GetPagesAsync(run, id, ct);
                receipt = index < pages.Length ? pages[index] : throw PositionUnavailable();
            }
            EnsureActive(admitted, ct);
            return receipt.ToPage();
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw Error("foreach_source_read_timeout", "Collection page admission exceeded the read deadline.");
        }
    }

    public async Task VerifyItemAsync(FlowRun run, string stepName, int ordinal, JsonElement input, CancellationToken token)
    {
        var pages = await GetPagesAsync(run, TraversalId(run, stepName), token);
        var page = pages.FirstOrDefault(page => ordinal >= page.FirstOrdinal && ordinal - page.FirstOrdinal < page.Items.Length);
        if (page is null || !JsonElement.DeepEquals(page.Items[ordinal - page.FirstOrdinal], input))
            throw Error("foreach_source_item_not_admitted", "Processing requires an item from an admitted collection page.");
    }

    public async Task VerifyFinalPageAsync(FlowRun run, string stepName, CancellationToken token)
    {
        var pages = await GetPagesAsync(run, TraversalId(run, stepName), token);
        var final = pages.LastOrDefault();
        var step = run.Steps.Single(step => step.StepName == stepName);
        if (final is null || final.NextPosition is not null || (step.Process?.Units.Count ?? 0) != final.FirstOrdinal + final.Items.Length)
            throw Error("foreach_source_collection_incomplete", "Process admission can close after its final page and all items have been admitted.");
    }

    private static PageReceipt AdmitPage(FlowRun run, ForeachFlowStepDefinition step, FlowCollectionSource source, int index,
        IReadOnlyList<PageReceipt> pages, FlowCollectionSourcePage page)
    {
        var next = page.NextPosition;
        if (next is not null)
        {
            if (source.Mode != FlowCollectionReadMode.Paged || string.IsNullOrWhiteSpace(next)
                || next.Length > FlowCollectionSource.MaximumPositionLength || pages.Any(prior => prior.NextPosition == next))
                throw Error("foreach_source_no_progress", "The source did not advance to a new collection position.");
            if (index + 1 >= source.MaximumPages)
                throw Error("foreach_source_page_limit", "The collection exceeds the declared page limit.");
        }
        if (page.Value.ValueKind == JsonValueKind.Undefined || SizeOf(page.Value) > FlowCollectionSource.MaximumPageBytes)
            throw Error("foreach_source_page_size", "The collection response exceeds the page byte limit.");
        if (source.FindArray(page.Value) is not { } array)
            throw Error("foreach_source_array_missing", "The collection response has no array at the declared path.");

        var first = pages.Sum(prior => prior.Items.Length);
        if (first + array.GetArrayLength() > step.MaximumItems)
            throw Error("foreach_source_item_limit", "The collection exceeds the declared item limit.");

        var items = SelectItems(source, page.Value, array, out var bytes);
        if (bytes + pages.Sum(prior => prior.Bytes) > FlowCollectionSource.MaximumTraversalBytes)
            throw Error("foreach_source_collection_size", "The collection exceeds the admitted item byte limit.");

        var contract = DataContracts.Declared(step.ItemSchema, "foreach-item");
        foreach (var item in items)
            DataContracts.Validate(contract, item, "foreach-item", run.Id, step.Name);
        return new(index, first, items, bytes, next);
    }

    private static JsonElement[] SelectItems(FlowCollectionSource source, JsonElement page, JsonElement array, out int bytes)
    {
        if (source.PageContext is not { Count: > 0 } mapping)
        {
            bytes = SizeOf(array);
            return array.EnumerateArray().Select(item => item.Clone()).ToArray();
        }

        var context = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var contextBytes = 0;
        foreach (var field in mapping)
        {
            context[field.Key] = FlowCollectionSource.Select(page, field.Value)
                ?? throw Error("foreach_source_context_missing", "The collection response does not contain a declared page context field.");
            contextBytes += SizeOf(context[field.Key]);
            if (contextBytes > FlowCollectionSource.MaximumPageBytes)
                throw Error("foreach_source_page_size", "The collection page context exceeds the page byte limit.");
        }

        var items = new List<JsonElement>(array.GetArrayLength());
        bytes = 2;
        foreach (var item in array.EnumerateArray())
        {
            var envelope = JsonSerializer.SerializeToElement(new { item, context }, JsonOptions);
            bytes += SizeOf(envelope) + (items.Count == 0 ? 0 : 1);
            if (bytes > FlowCollectionSource.MaximumPageBytes)
                throw Error("foreach_source_page_size", "The admitted collection items exceed the page byte limit.");
            items.Add(envelope);
        }
        return items.ToArray();
    }

    private void EnsureActive(Admission admission, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (admission.ExpiresAt <= clock.GetUtcNow())
            throw Error("foreach_source_lease_expired", "The admitted collection lease expired.");
    }

    private void ValidateLease(FlowCollectionSourceLease lease)
    {
        if (string.IsNullOrWhiteSpace(lease.Identity) || lease.Identity.Length > 256
            || lease.State is { } state && SizeOf(state) > FlowCollectionSource.MaximumArgumentBytes
            || lease.ExpiresAt <= clock.GetUtcNow())
            throw Error("foreach_source_admission_invalid", "The source did not provide a valid durable collection lease.");
    }

    private async Task<Admission?> GetAdmissionAsync(FlowRun run, string id, CancellationToken token) =>
        (await storage.GetExactAsync(run.Scope.ScopeRef, run.Id, StateType, id, token))?.Payload.Deserialize<Admission>(JsonOptions);

    private async Task<PageReceipt[]> GetPagesAsync(FlowRun run, string id, CancellationToken token) =>
        (await storage.ListExactAsync(run.Scope.ScopeRef, run.Id, StateType, id, token))
            .Select(state => state.Payload.Deserialize<PageReceipt>(JsonOptions) ?? throw PositionUnavailable())
            .OrderBy(receipt => receipt.Index).ToArray();

    private Task<bool> SaveAsync<T>(FlowRun run, string id, T receipt, string? parentId, CancellationToken token) =>
        storage.TryCreateAsync(new(run.Scope.ScopeRef, run.Id, StateType, id,
            JsonSerializer.SerializeToElement(receipt, JsonOptions), clock.GetUtcNow(), parentId), token);

    private static int SizeOf(JsonElement value) => Encoding.UTF8.GetByteCount(value.GetRawText());

    private static string TraversalId(FlowRun run, string stepName) =>
        $"{stepName}/{Math.Max(1, run.Steps.Single(step => step.StepName == stepName).Attempt)}";

    private static RuntimeGovernedOperationException PositionUnavailable() =>
        Error("foreach_source_position_unavailable", "The admitted collection position is unavailable.");

    private static RuntimeGovernedOperationException Error(string code, string message) => new(code, message);

    private sealed record Admission(JsonElement Arguments, FlowCollectionSourceLease Lease, DateTimeOffset ExpiresAt);
    private sealed record PageReceipt(int Index, int FirstOrdinal, JsonElement[] Items, int Bytes, string? NextPosition)
    {
        public RuntimeFlowCollectionPage ToPage() => new(FirstOrdinal, Items, NextPosition is null);
    }
}
