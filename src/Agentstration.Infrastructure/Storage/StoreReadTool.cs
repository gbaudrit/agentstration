using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;

namespace Agentstration.Infrastructure.Storage;

internal sealed class StoreReadTool(InternalMcpToolDefinition definition) : IInternalMcpToolDefinitionProvider, IInternalMcpToolHandler
{
    internal static readonly StoreOperationRequirement LocalList = new("list", AscContract.Profile, "1.0.0");
    internal static readonly StoreOperationRequirement LocalReadText = new("read_text", AscContract.Profile, "1.0.0");
    private static readonly StoreOperationRequirement LocalReadBlob = new("read_blob", AscContract.Profile, "1.0.0");
    internal static readonly StoreOperationRequirement DocumentQuery = new("query", AscDocuments.Profile, "1.0.0");

    internal static readonly InternalMcpToolDefinition ListDefinition = new("store.content.list", "List Store objects",
        "List logical object names in the bound Store.",
        Schema("""
            {"type":"object","additionalProperties":false,"required":["storeUid"],
              "properties":{"storeUid":{"type":"string","format":"uuid"},"prefix":{"type":"string","maxLength":512},
                "limit":{"type":"integer","minimum":1,"maximum":25},"cursor":{"type":"string","maxLength":4096}}}
            """),
        Schema("""
            {"type":"object","additionalProperties":false,"required":["objects"],
              "properties":{"objects":{"type":"array","maxItems":25,"items":{"type":"object","additionalProperties":false,
                "required":["key","length"],"properties":{"key":{"type":"string"},"length":{"type":"integer","minimum":0}}}},
                "cursor":{"type":"string","maxLength":4096}}}
            """), ExposeThroughMcp: false);

    internal static readonly InternalMcpToolDefinition ReadTextDefinition = new("store.content.read_text", "Read Store text",
        "Read a bounded UTF-8 object by its logical name in the bound Store.",
        Schema("""
            {"type":"object","additionalProperties":false,"required":["storeUid","key"],
              "properties":{"storeUid":{"type":"string","format":"uuid"},"key":{"type":"string","minLength":1,"maxLength":512}}}
            """),
        Schema("""
            {"type":"object","additionalProperties":false,"required":["key","text"],
              "properties":{"key":{"type":"string"},"text":{"type":"string","maxLength":8192}}}
            """), ExposeThroughMcp: false);

    internal static readonly InternalMcpToolDefinition QueryDefinition = new("store.documents.query", "Query Store documents",
        "Query the bound entity set in the latest authorized producer publication.",
        Schema("""
            {"type":"object","additionalProperties":false,"required":["storeUid","query"],
              "properties":{"storeUid":{"type":"string","format":"uuid"},"query":{"type":"object"},
                "limit":{"type":"integer","minimum":1,"maximum":25}}}
            """),
        Schema("""
            {"type":"object","additionalProperties":false,"required":["documents","groups","hasMore"],
              "properties":{"documents":{"type":"array","maxItems":25},"groups":{"type":"array","maxItems":25},
                "hasMore":{"type":"boolean"}}}
            """), ExposeThroughMcp: false);

    internal static InternalMcpToolDefinition? LocalDefinition(StoreOperationRequirement operation,
        IReadOnlyList<StoreOperationRequirement> enabled) =>
        operation == LocalList && enabled.Contains(LocalList) ? ListDefinition
        : operation == LocalReadText && enabled.Contains(LocalReadText) && enabled.Contains(LocalList) && enabled.Contains(LocalReadBlob)
            ? ReadTextDefinition
            : null;

    public InternalMcpToolDefinition Definition => definition;

    public Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken ct) =>
        throw new ToolDefinitionInvocationException("store_tool_binding_required", "This Store Tool requires a protected Store binding.");

    internal static AepStorageOperationBinding Mapping(StoreOperationRequirement operation, InternalMcpToolDefinition tool) =>
        new(operation.Operation, new("internal", tool.Name), AepStorageProtocol.McpProtocolVersion,
            AepStorageOperationSchema.From(tool.InputSchema), AepStorageOperationSchema.From(tool.OutputSchema!.Value),
            [new("/storeUid", "target", StoreResourceKinds.Store)]);

    private static JsonElement Schema(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}

internal sealed class StoreReadToolExecution(IStorageContentGateway content, StructuredStoreStorage structured,
    StoreProducerRegistry producers, IStoreModelFormat models)
{
    internal bool SupportsDocumentQuery(StoreProfileSnapshot profile, CancellationToken ct) =>
        profile.ExpectedModel is { } model && model.Format == models.Format && models.EntitySets(model, ct).Count == 1
        && profile.Implementation.Operations.Any(operation => operation.Profile == AscDocuments.Profile && operation.Operation == "inspect");

    internal async Task<JsonElement> InvokeAsync(string tool, StoreResource store, StoreProfileSnapshot profile, StorageResolutionContext consumer,
        JsonElement arguments, Guid leaseUid, CancellationToken ct)
    {
        if (arguments.GetProperty("storeUid").GetGuid() != store.Uid)
            throw Unavailable("store_tool_binding_invalid");
        var address = new ScopedResourceAddress(store.ScopeRef!.Value, store.Namespace, store.Kind, store.Name);
        var limit = arguments.TryGetProperty("limit", out var requested) ? requested.GetInt32() : 10;
        if (tool == StoreReadTool.ListDefinition.Name)
        {
            var target = new StorageContentRequest(profile.Storage, consumer, new(Stat: false, Read: false))
            { ManagedStore = new(address, store.Uid) { OperationLeaseUid = leaseUid } };
            var prefix = arguments.TryGetProperty("prefix", out var filter) ? filter.GetString()! : string.Empty;
            var cursor = arguments.TryGetProperty("cursor", out var continuation) ? continuation.GetString() : null;
            var page = await content.ListAsync(target, prefix, limit, cursor, ct);
            var objects = page.Objects.Select(item => new { key = item.Key, length = item.Length }).ToArray();
            return page.Cursor is { } next ? JsonSerializer.SerializeToElement(new { objects, cursor = next })
                : JsonSerializer.SerializeToElement(new { objects });
        }
        if (tool == StoreReadTool.ReadTextDefinition.Name)
        {
            const int maximumBytes = 8192;
            var target = new StorageContentRequest(profile.Storage, consumer, new(Stat: false))
            { ManagedStore = new(address, store.Uid) { OperationLeaseUid = leaseUid } };
            var key = arguments.GetProperty("key").GetString()!;
            var listed = await content.ListAsync(target, key, 1, cancellationToken: ct);
            if (listed.Objects is not [var item] || item.Key != key)
                throw Unavailable("store_tool_content_unavailable");
            if (item.Length > maximumBytes) throw Unavailable("store_tool_content_limit");
            var read = await content.ReadAsync(target, item.Reference, 0, (int)Math.Max(1L, item.Length), ct);
            if (!read.EndOfObject) throw Unavailable("store_tool_content_limit");
            try
            {
                var value = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(read.ContentBase64));
                return JsonSerializer.SerializeToElement(new { key, text = value });
            }
            catch (Exception exception) when (exception is DecoderFallbackException or FormatException)
            {
                throw Unavailable("store_tool_content_encoding");
            }
        }
        if (tool != StoreReadTool.QueryDefinition.Name || profile.ExpectedModel is not { } expected)
            throw Unavailable("store_tool_not_supported");
        var revision = store.ModelRevisions.FirstOrDefault(item =>
            item.Model.DefinitionHash == expected.DefinitionHash && item.Model.Format == expected.Format && item.Model.Dialect == expected.Dialect);
        if (revision?.EntitySets is not [var entitySet])
            throw Unavailable("store_tool_target_unavailable");
        var bindings = store.Producers.Where(item => item.Configuration.Scope.EntitySetUid is null
            || item.Configuration.Scope.EntitySetUid == entitySet.Uid).Take(2).ToArray();
        if (bindings is not [{ Publication: { AdditionalReceipts.Count: 0 } publication } binding])
            throw Unavailable("store_tool_publication_unavailable");
        await producers.RequireProducerAsync(binding.Configuration.Producer, consumer.ConsumerScopeRef, ct);
        var result = await structured.ExecuteAsync(new(store, revision, entitySet), consumer, "query", null, null, false,
            async (client, token) =>
            {
                var confirmed = await client.InspectAsync(new("store-tool-inspect", publication.Reference, publication.Digest), token);
                var offered = client.Description.QueryProfiles.Where(item => item.Reference.Id == ODataDocumentProfile.Id).Take(2).ToArray();
                if (offered is not [var selected] || confirmed.SchemaDigest != client.Description.SchemaDigest)
                    throw Unavailable("store_tool_publication_unavailable");
                return await client.QueryAsync(new("store-tool-query", selected.Reference, arguments.GetProperty("query"), limit), token);
            }, ct, requiredOperation: "inspect", producerPublication: publication);
        await producers.RequireProducerAsync(binding.Configuration.Producer, consumer.ConsumerScopeRef, ct);
        return JsonSerializer.SerializeToElement(new
        {
            documents = result.Documents.Select(item => item.Value).ToArray(),
            groups = result.Groups,
            hasMore = result.Cursor is not null
        });
    }

    private static ToolResolutionException Unavailable(string code) =>
        new(code, "The exact, authorized Store Tool operation is unavailable.");
}
