using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Microsoft.OData.Edm;
using Npgsql;
using NpgsqlTypes;

namespace Agentstration.Extensions.PostgreSql;

/// <summary>Fixed extension-owned layout; every statement is partitioned independently of the query.</summary>
public sealed partial class PostgreSqlDocumentProvider : IAscDocumentProvider, IAscDocumentPublisher, IAscDocumentSubsetProvider, IAscStructuredMaterializer, IAscStoreWriter, IAscRelatedPublications
{
    private readonly string connectionString;
    private readonly JsonElement schema;
    private readonly TimeProvider clock;
    private readonly ODataDocumentProfile profile;
    private readonly CsdlDocumentModel? model;
    private readonly AscStoreTarget? adopted;
    private readonly string? publishedModelDigest;
    private readonly JsonElement? historicalDefaults;
    private readonly AscStructuredIngestionLimits limits;
    private readonly PostgreSqlOptions options;

    public PostgreSqlDocumentProvider(string connectionString, JsonElement schema, TimeProvider? timeProvider = null,
        AscStructuredIngestionLimits? limits = null, PostgreSqlOptions? options = null)
    {
        this.connectionString = connectionString;
        this.limits = limits ?? new();
        this.options = options ?? new();
        this.schema = schema.Clone();
        clock = timeProvider ?? TimeProvider.System;
        profile = new(schema, this.limits);
    }

    public PostgreSqlDocumentProvider(string connectionString, AscModelBinding binding, TimeProvider? timeProvider = null,
        AscStructuredIngestionLimits? limits = null, PostgreSqlOptions? options = null)
    {
        this.connectionString = connectionString;
        this.limits = limits ?? new();
        this.options = options ?? new();
        schema = binding.Model.Content.Clone();
        clock = timeProvider ?? TimeProvider.System;
        model = new(binding, limits);
        profile = model.Query;
        adopted = binding.Target;
        if (binding.PublishedModel is { } original)
        {
            var previous = new CsdlDocumentModel(binding with { Model = original, PublishedModel = null }, limits);
            model.EnsureAdditiveFrom(previous);
            publishedModelDigest = original.Digest;
            historicalDefaults = model.HistoricalDefaults();
        }
    }

    public IReadOnlyList<AscStructuredCapability> StructuredCapabilities => PostgreSqlStorageTypes.ModelCapabilities;

    public ValueTask<AscStructuredCheck> CheckModelAsync(AscDocumentContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AscStructuredEvidence.ValidateBinding(context.ModelBinding!, context.Selection, limits);
        AscValidation.Require(model is not null && adopted == context.Selection.Target, "forbidden", "The model binding is outside the provider target.");
        var binding = context.ModelBinding!;
        var supported = binding.IngestionProfile is null || binding.IngestionProfile == CsdlDocumentModel.Ingestion
            && binding.Source is { Format: "json-schema" }
            && binding.Mapping is { Format: "structural-selection", Dialect: "1" };
        return ValueTask.FromResult(new AscStructuredCheck(binding.Model.Digest, supported,
            supported ? [] : ["The selected source/mapping combination is unsupported."]));
    }

    public ValueTask<IReadOnlyList<AscDocumentInput>> MaterializeAsync(
        AscDocumentContext context, AscStructuredIngest input, CancellationToken ct)
    {
        AscDocumentValidation.Demand(context, "ingest");
        AscValidation.Require(model is not null && adopted == context.Selection.Target, "forbidden", "The selected model binding differs.");
        return ValueTask.FromResult(model.Materialize(context, input, ct));
    }
    public string ProviderId => "postgresql-jsonb";
    public string ProviderVersion => "1.0.0";
    public JsonElement ConfigurationSchema => PostgreSqlStorageTypes.ConfigurationSchema;
    public JsonElement DocumentSchema => schema;
    public IReadOnlyList<AscQueryProfileDescriptor> QueryProfiles => [profile.Descriptor];
    public override string ToString() => "[REDACTED]";

    /// <summary>Explicit operator provisioning only; never called by content/query arguments.</summary>
    public async Task InitializeAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            CREATE SCHEMA IF NOT EXISTS asc_jsonb;
            CREATE TABLE IF NOT EXISTS asc_jsonb.documents (
              store_id text NOT NULL, binding_id text NOT NULL, space_id text NOT NULL, collection_id text NOT NULL,
              publication_id text NOT NULL DEFAULT '', id text NOT NULL, revision text NOT NULL, body jsonb NOT NULL,
              PRIMARY KEY(store_id,binding_id,space_id,collection_id,publication_id,id));
            CREATE INDEX IF NOT EXISTS documents_body_gin ON asc_jsonb.documents USING gin(body jsonb_path_ops);
            CREATE TABLE IF NOT EXISTS asc_jsonb.publications (
              store_id text NOT NULL, binding_id text NOT NULL, space_id text NOT NULL, collection_id text NOT NULL, publication_id text NOT NULL,
              digest text NOT NULL, count integer NOT NULL, model_digest text NOT NULL, sealed boolean NOT NULL DEFAULT false,
              PRIMARY KEY(store_id,binding_id,space_id,collection_id,publication_id));
            CREATE TABLE IF NOT EXISTS asc_jsonb.related_groups (
              store_id text NOT NULL, binding_id text NOT NULL, space_id text NOT NULL, publication_id text NOT NULL,
              child_set text NOT NULL, parent_set text NOT NULL, digest text NOT NULL,
              PRIMARY KEY(store_id,binding_id,space_id,publication_id,digest));
            CREATE TABLE IF NOT EXISTS asc_jsonb.heads (
              store_id text NOT NULL, binding_id text NOT NULL, space_id text NOT NULL, collection_id text NOT NULL,
              publication_id text NOT NULL, digest text NOT NULL, model_digest text NOT NULL,
              PRIMARY KEY(store_id,binding_id,space_id,collection_id));
            CREATE TABLE IF NOT EXISTS asc_jsonb.receipts (
              authority text NOT NULL, request_id text NOT NULL, request_digest text NOT NULL, result jsonb NOT NULL,
              expires_at timestamptz NOT NULL, PRIMARY KEY(authority,request_id));
            CREATE INDEX IF NOT EXISTS receipts_expiry ON asc_jsonb.receipts(expires_at);
            CREATE OR REPLACE FUNCTION asc_jsonb.effective_object(body jsonb, shape jsonb) RETURNS jsonb
              LANGUAGE plpgsql IMMUTABLE STRICT
              SET search_path = pg_catalog, asc_jsonb
              AS $$
            DECLARE property record;
            DECLARE member jsonb;
            BEGIN
              IF jsonb_typeof(body) <> 'object' THEN RETURN body; END IF;
              FOR property IN SELECT key, value FROM jsonb_each(shape) LOOP
                member := body -> property.key;
                IF member IS NULL AND property.value ->> 'missing' = 'true' THEN
                  member := coalesce(property.value -> 'value', 'null'::jsonb);
                ELSIF property.value ? 'fields' AND jsonb_typeof(member) = 'object' THEN
                  member := asc_jsonb.effective_object(member, property.value -> 'fields');
                ELSIF property.value ? 'fields' AND property.value ->> 'array' = 'true'
                      AND jsonb_typeof(member) = 'array' THEN
                  SELECT coalesce(jsonb_agg(asc_jsonb.effective_object(value, property.value -> 'fields') ORDER BY ordinal), '[]'::jsonb)
                  INTO member FROM jsonb_array_elements(member) WITH ORDINALITY AS items(value, ordinal);
                END IF;
                IF member IS NOT NULL THEN
                  body := jsonb_set(body, ARRAY[property.key], member, true);
                END IF;
              END LOOP;
              RETURN body;
            END;
            $$;
            """, connection) { CommandTimeout = options.ProvisioningCommandTimeoutSeconds };
        try { await command.ExecuteNonQueryAsync(ct); }
        catch (NpgsqlException error) { throw PostgreSqlDocumentFailure.Translate(error); }
    }

    public async ValueTask<AscDocument> GetAsync(AscDocumentContext context, AscDocumentGet request, CancellationToken ct)
    {
        AscDocumentValidation.Demand(context, "get");
        AscValidation.Require(context.Policy.DocumentIds is null || context.Policy.DocumentIds.Contains(request.Id, StringComparer.Ordinal), "forbidden", "Document is outside the authorized selection.");
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await EnsurePublishedAsync(connection, transaction, context, ct);
        await using var command = Command(connection, transaction, context,
            "SELECT d.id,d.revision,d.body::text FROM asc_jsonb.documents d WHERE " + Partition + " AND d.id=@id");
        command.Parameters.AddWithValue("id", request.Id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        AscValidation.Require(await reader.ReadAsync(ct), "not_found", "The document is unavailable.");
        var result = ReadDocument(reader);
        AscValidation.Require(request.Revision is null || result.Revision == request.Revision,
            "version_unavailable", "The requested document revision is unavailable.");
        return result;
    }

    public ValueTask<AscDocument> PutAsync(AscDocumentContext context, AscDocumentPut request, CancellationToken ct) =>
        MutateAsync(context, "put", request.RequestId, request.NotAfter, request, async (connection, transaction) =>
        {
            AscDocumentValidation.Identity(request.Id); AscDocumentValidation.Document(request.Value, context.Policy.MaximumDocumentBytes, limits);
            DocumentModel.Validate(schema, request.Value, limits: limits);
            await using var count = Command(connection, transaction, context, "SELECT count(*) FROM asc_jsonb.documents d WHERE " + Partition);
            var total = (long)(await count.ExecuteScalarAsync(ct))!;
            AscValidation.Require(request.ExpectedRevision is not null || total < limits.MaximumRecordsPerLegacyCollection, "capacity_exceeded", "The collection document limit was reached.");
            var revision = Guid.NewGuid().ToString("N");
            var sql = request.ExpectedRevision is null
                ? "INSERT INTO asc_jsonb.documents(store_id,binding_id,space_id,collection_id,publication_id,id,revision,body) VALUES(@store,@binding,@space,@collection,@publication,@id,@revision,@body) ON CONFLICT DO NOTHING"
                : "UPDATE asc_jsonb.documents d SET revision=@revision,body=@body WHERE " + Partition + " AND d.id=@id AND d.revision=@expected";
            await using var command = Command(connection, transaction, context, sql);
            command.Parameters.AddWithValue("id", request.Id); command.Parameters.AddWithValue("revision", revision);
            command.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, request.Value.GetRawText());
            if (request.ExpectedRevision is not null) command.Parameters.AddWithValue("expected", request.ExpectedRevision);
            AscValidation.Require(await command.ExecuteNonQueryAsync(ct) == 1, "conflict", "The document already exists or its revision changed.");
            return new AscDocument(request.Id, revision, request.Value.Clone());
        }, ct);

    public ValueTask<AscDocumentDeleted> DeleteAsync(AscDocumentContext context, AscDocumentDelete request, CancellationToken ct) =>
        MutateAsync(context, "delete", request.RequestId, request.NotAfter, request, async (connection, transaction) =>
        {
            await using var command = Command(connection, transaction, context,
                "DELETE FROM asc_jsonb.documents d WHERE " + Partition + " AND d.id=@id AND d.revision=@revision");
            command.Parameters.AddWithValue("id", request.Id); command.Parameters.AddWithValue("revision", request.ExpectedRevision);
            AscValidation.Require(await command.ExecuteNonQueryAsync(ct) == 1, "conflict", "The document is unavailable or its revision changed.");
            return new AscDocumentDeleted(request.Id, request.ExpectedRevision);
        }, ct);

    public async ValueTask<AscDocumentProviderPage> QueryAsync(AscDocumentContext context, AscDocumentQuery request, string? position, CancellationToken ct)
    {
        AscDocumentValidation.Demand(context, "query");
        AscValidation.Require(request.Profile == profile.Descriptor.Reference && context.Policy.QueryProfiles!.Contains(request.Profile.Id, StringComparer.Ordinal),
            "unsupported_capability", "The exact query profile is unavailable.");
        AscValidation.Require(request.PageSize > 0 && request.PageSize <= context.Policy.MaximumPageSize, "limit_exceeded", "Page size exceeds its bound.");
        var query = profile.Parse(request.Query);
        var builder = new ODataJsonbSql();
        var filter = query.Filter is null ? "TRUE" : builder.Expression(query.Filter);
        if (context.Policy.DocumentIds is not null) filter = "d.id = ANY(@allowed_documents) AND (" + filter + ")";
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await EnsurePublishedAsync(connection, transaction, context, ct);
        var from = historicalDefaults is null ? "asc_jsonb.documents d WHERE " + Partition
            : "(SELECT d.id,d.revision,asc_jsonb.effective_object(d.body,@historical_shape) AS body FROM asc_jsonb.documents d WHERE "
                + Partition + ") d WHERE TRUE";
        if (query.IsAggregate) return await AggregateAsync(connection, transaction, context, request, position, query, builder, filter, from, ct);
        var after = position is null ? "TRUE" : builder.After(query,
            JsonSerializer.Deserialize<ODataDocumentPosition>(position, AscContract.JsonOptions) ?? throw new AscException("invalid_reference", "Invalid query position."));
        var order = builder.Order(query);
        await using var command = Command(connection, transaction, context,
            "SELECT d.id,d.revision,d.body::text FROM " + from
            + " AND (" + filter + ") AND (" + after + ") ORDER BY " + order + " LIMIT @limit");
        AddQueryParameters(command, builder, request.PageSize);
        var documents = new List<AscDocument>(); long bytes = 0;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            AscValidation.Require((bytes += reader.GetString(2).Length * 4L) <= context.Policy.MaximumResultBytes * 4L,
                "limit_exceeded", "The query result exceeds its memory bound; reduce the page.");
            documents.Add(ReadDocument(reader));
        }
        string? next = null;
        if (documents.Count > request.PageSize)
        {
            documents.RemoveAt(documents.Count - 1); var last = documents[^1];
            next = JsonSerializer.Serialize(new ODataDocumentPosition(last.Id,
                query.Sort.Select(s => JsonSerializer.SerializeToElement(ODataDocumentQuery.Evaluate(s.Expression, last.Value))).ToArray()), AscContract.JsonOptions);
        }
        return new(documents.Select(query.Project).ToArray(), [], next);
    }

    private void AddQueryParameters(NpgsqlCommand command, ODataJsonbSql builder, int pageSize)
    {
        command.Parameters.AddRange(builder.Parameters.ToArray());
        command.Parameters.AddWithValue("limit", pageSize + 1);
        if (historicalDefaults is { } shape)
            command.Parameters.AddWithValue("historical_shape", NpgsqlDbType.Jsonb, shape.GetRawText());
    }

    private async Task<AscDocumentProviderPage> AggregateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AscDocumentContext context,
        AscDocumentQuery request, string? position, ODataDocumentQuery query, ODataJsonbSql builder, string filter, string from, CancellationToken ct)
    {
        AscValidation.Require(position is null, "invalid_reference", "Bounded aggregate results have no continuation.");
        var fields = query.GroupBy.Select(g => builder.Expression(g.Expression)).ToList();
        var groups = fields.ToArray();
        foreach (var aggregate in query.Aggregates)
        {
            var flag = aggregate.Method != "VirtualPropertyCount" && ODataJsonbSql.Primitive(aggregate.Expression) == EdmPrimitiveTypeKind.Boolean;
            var function = aggregate.Method switch
            {
                "VirtualPropertyCount" => "count(*)",
                "Sum" => "sum",
                "Min" => flag ? "bool_and" : "min",
                "Max" => flag ? "bool_or" : "max",
                _ => throw new AscException("unsupported_query", "Unsupported aggregate.")
            };
            fields.Add(function == "count(*)" ? function : function + "(" + builder.Expression(aggregate.Expression) + ")");
        }
        var grouping = groups.Length == 0 ? "" : " GROUP BY " + string.Join(',', groups) + " ORDER BY " + string.Join(',', groups.Select(g => g + " ASC NULLS FIRST"));
        await using var command = Command(connection, transaction, context,
            "SELECT " + string.Join(',', fields) + " FROM " + from + " AND (" + filter + ")" + grouping + " LIMIT @limit");
        AddQueryParameters(command, builder, request.PageSize);
        var results = new List<JsonElement>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            AscValidation.Require(results.Count < request.PageSize, "limit_exceeded", "Too many aggregate groups; narrow the filter.");
            var row = new JsonObject(); var index = 0;
            foreach (var group in query.GroupBy)
            { ODataDocumentQuery.Set(row, group.Path, reader.IsDBNull(index) ? null : JsonSerializer.SerializeToNode(reader.GetValue(index))); index++; }
            // Advance for nullable grouping fields too.
            index = query.GroupBy.Count;
            foreach (var aggregate in query.Aggregates)
            { row[aggregate.Alias] = reader.IsDBNull(index) ? null : JsonSerializer.SerializeToNode(reader.GetValue(index)); index++; }
            results.Add(JsonSerializer.SerializeToElement(row));
        }
        return new([], results);
    }

    public ValueTask<AscDocumentPublication> PrepareAsync(AscDocumentContext context, AscDocumentPrepare request, CancellationToken ct) =>
        MutateAsync(context, "prepare", request.RequestId, request.NotAfter, request with { NotAfter = default }, async (connection, transaction) =>
        {
            AscDocumentValidation.Identity(request.PublicationId);
            if (request.Documents.Count > limits.MaximumRecordsPerPublication)
                throw limits.PublicationCountExceeded(request.Documents.Count, "PostgreSQL prepare");
            AscValidation.Require(request.Documents.Select(d => d.Id).Distinct(StringComparer.Ordinal).Count() == request.Documents.Count,
                "invalid_request", "Publication document identities must be unique.");
            var digest = AscStructuredEvidence.PublicationDigest(request, limits);
            var selection = context with { Selection = context.Selection with { Publication = request.PublicationId } };
            await using var existing = Command(connection, transaction, selection,
                "SELECT digest,count,model_digest FROM asc_jsonb.publications d WHERE " + PublicationPartition);
            await using (var reader = await existing.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct))
                {
                    AscValidation.Require(reader.GetString(0) == digest && reader.GetString(2) == profile.Descriptor.Reference.ModelDigest,
                        "conflict", "The publication identity already has different content/model evidence.");
                    return new AscDocumentPublication(request.PublicationId, digest, reader.GetInt32(1), reader.GetString(2));
                }
            }
            await using var capacity = Command(connection, transaction, context,
                "SELECT count(*) FROM asc_jsonb.publications d WHERE d.store_id=@store AND d.binding_id=@binding AND d.space_id=@space AND d.collection_id=@collection");
            AscValidation.Require((long)(await capacity.ExecuteScalarAsync(ct))! < limits.MaximumPublicationsPerEntitySet, "capacity_exceeded", "Retire old publications before publishing more.");
            var inserted = 0;
            var report = context.ReportPublicationProgress;
            if (report is not null) await report(inserted, request.Documents.Count, ct);
            var batchSize = Math.Clamp(request.Documents.Count / 16, 1, 128);
            foreach (var batch in request.Documents.Chunk(batchSize))
            {
                foreach (var item in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    AscDocumentValidation.Identity(item.Id); AscDocumentValidation.Document(item.Value, context.Policy.MaximumDocumentBytes, limits);
                    if (model is null) DocumentModel.Validate(schema, item.Value, limits: limits);
                }
                await using var insert = Command(connection, transaction, selection,
                    "INSERT INTO asc_jsonb.documents(store_id,binding_id,space_id,collection_id,publication_id,id,revision,body) "
                    + "SELECT @store,@binding,@space,@collection,@publication,docs.id,@revision,docs.body::jsonb FROM unnest(@ids,@bodies) AS docs(id,body)");
                insert.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Text, batch.Select(item => item.Id).ToArray());
                insert.Parameters.AddWithValue("revision", digest);
                insert.Parameters.AddWithValue("bodies", NpgsqlDbType.Array | NpgsqlDbType.Text, batch.Select(item => item.Value.GetRawText()).ToArray());
                inserted += await insert.ExecuteNonQueryAsync(ct);
                if (report is not null) await report(inserted, request.Documents.Count, ct);
            }
            await using var publication = Command(connection, transaction, selection,
                "INSERT INTO asc_jsonb.publications(store_id,binding_id,space_id,collection_id,publication_id,digest,count,model_digest) VALUES(@store,@binding,@space,@collection,@publication,@digest,@count,@model)");
            publication.Parameters.AddWithValue("digest", digest); publication.Parameters.AddWithValue("count", request.Documents.Count);
            publication.Parameters.AddWithValue("model", profile.Descriptor.Reference.ModelDigest); await publication.ExecuteNonQueryAsync(ct);
            return new AscDocumentPublication(request.PublicationId, digest, request.Documents.Count, profile.Descriptor.Reference.ModelDigest);
        }, ct);

    public async ValueTask<AscDocumentPublication> SealAsync(AscDocumentContext context, AscDocumentPublicationRequest request, CancellationToken ct)
    {
        try
        {
            AscDocumentValidation.Demand(context, "seal");
            AscDocumentValidation.Publication(context, request.PublicationId);
            AscStructuredEvidence.ValidateSelection(context.Selection);
            AscValidation.Require(adopted == context.Selection.Target && publishedModelDigest is null,
                "forbidden", "The seal requires the original publishing target.");
            AscValidation.Require(context.Selection.PublicationDigest is null || context.Selection.PublicationDigest == request.Digest,
                "invalid_reference", "The operation must use the exact retained publication fingerprint.");

            await using var connection = await OpenAsync(ct);
            await using var command = Command(connection, null, context,
                "UPDATE asc_jsonb.publications d SET sealed=true WHERE " + PublicationPartition
                + " AND d.digest=@digest AND d.model_digest=@model RETURNING d.count,d.model_digest");
            command.Parameters.AddWithValue("digest", request.Digest);
            command.Parameters.AddWithValue("model", profile.Descriptor.Reference.ModelDigest);
            await using var reader = await command.ExecuteReaderAsync(ct);
            AscValidation.Require(await reader.ReadAsync(ct), "version_unavailable", "The exact publication is unavailable.");
            return new(request.PublicationId, request.Digest, reader.GetInt32(0), reader.GetString(1));
        }
        catch (NpgsqlException error) { throw PostgreSqlDocumentFailure.Translate(error); }
    }
    public async ValueTask<AscDocumentPublication> InspectAsync(AscDocumentContext context, AscDocumentPublicationRequest request, CancellationToken ct)
    {
        try
        {
            AscDocumentValidation.Demand(context, "inspect"); AscDocumentValidation.Publication(context, request.PublicationId);
            var target = context with { Selection = context.Selection with { Publication = request.PublicationId } };
            await using var connection = await OpenAsync(ct);
            await using var command = Command(connection, null, target,
                "SELECT count,model_digest FROM asc_jsonb.publications d WHERE " + PublicationPartition + " AND digest=@digest AND sealed");
            command.Parameters.AddWithValue("digest", request.Digest); await using var reader = await command.ExecuteReaderAsync(ct);
            AscValidation.Require(await reader.ReadAsync(ct), "version_unavailable", "The sealed publication is unavailable.");
            AscValidation.Require(reader.GetString(1) == (publishedModelDigest ?? profile.Descriptor.Reference.ModelDigest), "version_unavailable", "The publication model is unavailable.");
            return new(request.PublicationId, request.Digest, reader.GetInt32(0), reader.GetString(1));
        }
        catch (NpgsqlException error) { throw PostgreSqlDocumentFailure.Translate(error); }
    }
    public async ValueTask RetireAsync(AscDocumentContext context, AscDocumentPublicationRequest request, CancellationToken ct)
    {
        AscDocumentValidation.Demand(context, "retire"); AscDocumentValidation.Publication(context, request.PublicationId);
        var target = context with { Selection = context.Selection with { Publication = request.PublicationId } };
        await using var connection = await OpenAsync(ct); await using var transaction = await connection.BeginTransactionAsync(ct);
        await LockAsync(connection, transaction, context, ct);
        await using (var group = Command(connection, transaction, target, """
            SELECT digest FROM asc_jsonb.related_groups
            WHERE store_id=@store AND binding_id=@binding AND space_id=@space AND publication_id=@publication
              AND (child_set=@collection OR parent_set=@collection)
            """))
            AscValidation.Require(await group.ExecuteScalarAsync(ct) is null,
                "unsupported_relation", "Related sets require group retention.");
        await using (var mutable = Command(connection, transaction, target,
            "SELECT publication_id FROM asc_jsonb.heads d WHERE " + Partition))
            AscValidation.Require(await mutable.ExecuteScalarAsync(ct) is null, "conflict", "A current mutable head cannot be retired.");
        await using var existing = Command(connection, transaction, target, "SELECT digest FROM asc_jsonb.publications d WHERE " + PublicationPartition);
        var retained = await existing.ExecuteScalarAsync(ct);
        AscValidation.Require(retained is null || retained is string digest && digest == request.Digest, "conflict", "The exact publication digest differs.");
        await using var command = Command(connection, transaction, target,
            "DELETE FROM asc_jsonb.publications d WHERE " + PublicationPartition + " AND digest=@digest RETURNING digest");
        command.Parameters.AddWithValue("digest", request.Digest);
        if (await command.ExecuteScalarAsync(ct) is not null)
        {
            await using var documents = Command(connection, transaction, target, "DELETE FROM asc_jsonb.documents d WHERE " + Partition);
            await documents.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    private async ValueTask<T> MutateAsync<T>(AscDocumentContext context, string operation, string requestId, DateTimeOffset notAfter,
        object request, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> mutate, CancellationToken ct)
    {
        try { return await MutateCoreAsync(context, operation, requestId, notAfter, request, mutate, ct); }
        catch (NpgsqlException error) { throw PostgreSqlDocumentFailure.Translate(error); }
    }

    private async ValueTask<T> MutateCoreAsync<T>(AscDocumentContext context, string operation, string requestId, DateTimeOffset notAfter,
        object request, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> mutate, CancellationToken ct)
    {
        AscDocumentValidation.Demand(context, operation); AscValidation.RequestId(requestId); AscValidation.Deadline(notAfter, clock, limits.DocumentRequestValidity);
        var authority = AscDocumentValidation.Digest(JsonSerializer.SerializeToElement(context, AscContract.JsonOptions));
        var digest = AscDocumentValidation.Digest(JsonSerializer.SerializeToElement(new { operation, request }, AscContract.JsonOptions));
        await using var connection = await OpenAsync(ct); await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockAsync(connection, transaction, context, ct);
        await using var find = new NpgsqlCommand("SELECT request_digest,result::text FROM asc_jsonb.receipts WHERE authority=@authority AND request_id=@id", connection, transaction);
        find.Parameters.AddWithValue("authority", authority); find.Parameters.AddWithValue("id", requestId);
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                AscValidation.Require(reader.GetString(0) == digest, "idempotency_conflict", "The request identity already has different arguments.");
                return JsonSerializer.Deserialize<T>(reader.GetString(1), AscContract.JsonOptions)!;
            }
        }
        await using var capacity = new NpgsqlCommand("SELECT count(*) FROM asc_jsonb.receipts WHERE authority=@authority", connection, transaction);
        capacity.Parameters.AddWithValue("authority", authority);
        AscValidation.Require((long)(await capacity.ExecuteScalarAsync(ct))! < limits.MaximumMutationReceiptsPerAuthority, "capacity_exceeded", "The mutation receipt capacity was reached.");
        var result = await mutate(connection, transaction);
        await using var receipt = new NpgsqlCommand("INSERT INTO asc_jsonb.receipts(authority,request_id,request_digest,result,expires_at) VALUES(@authority,@id,@digest,@result,@expires)", connection, transaction);
        receipt.Parameters.AddWithValue("authority", authority); receipt.Parameters.AddWithValue("id", requestId); receipt.Parameters.AddWithValue("digest", digest);
        receipt.Parameters.AddWithValue("result", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(result, AscContract.JsonOptions));
        receipt.Parameters.AddWithValue("expires", notAfter); await receipt.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct); return result;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(connectionString);
        try { await connection.OpenAsync(ct); return connection; }
        catch (NpgsqlException error)
        {
            await connection.DisposeAsync();
            throw PostgreSqlDocumentFailure.Translate(error);
        }
        catch { await connection.DisposeAsync(); throw; }
    }
    private async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AscDocumentContext context, CancellationToken ct)
    {
        var bytes = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            context.Store,
            StoreUid = context.Selection.Target?.StoreUid,
            context.Selection.Collection
        }, AscContract.JsonOptions));
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key); DELETE FROM asc_jsonb.receipts WHERE (authority,request_id) IN (SELECT authority,request_id FROM asc_jsonb.receipts WHERE expires_at < now() ORDER BY expires_at LIMIT @batch_size)", connection, transaction) { CommandTimeout = options.CommandTimeoutSeconds };
        command.Parameters.AddWithValue("batch_size", limits.MutationReceiptCleanupBatchSize);
        command.Parameters.AddWithValue("key", BitConverter.ToInt64(bytes)); await command.ExecuteNonQueryAsync(ct);
    }
    private const string Partition = "d.store_id=@store AND d.binding_id=@binding AND d.space_id=@space AND d.collection_id=@collection AND d.publication_id=@publication";
    private const string PublicationPartition = Partition;
    private NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, AscDocumentContext context, string sql)
    {
        var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = options.CommandTimeoutSeconds };
        command.Parameters.AddWithValue("store", context.Store.StoreId); command.Parameters.AddWithValue("binding", context.Store.BindingId);
        command.Parameters.AddWithValue("space", context.Selection.Target?.StoreUid ?? "");
        command.Parameters.AddWithValue("collection", context.Selection.Collection); command.Parameters.AddWithValue("publication", context.Selection.Publication ?? "");
        if (context.Policy.DocumentIds is not null)
            command.Parameters.AddWithValue("allowed_documents", context.Policy.DocumentIds.ToArray());
        return command;
    }
    private async Task EnsurePublishedAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, AscDocumentContext context, CancellationToken ct)
    {
        if (context.Selection.Publication is null) return;
        await using var command = Command(connection, transaction, context,
            "SELECT model_digest FROM asc_jsonb.publications d WHERE " + PublicationPartition + " AND sealed"
            + (context.Selection.Target is null ? "" : " AND digest=@exact_digest"));
        if (context.Selection.Target is not null)
            command.Parameters.AddWithValue("exact_digest", context.Selection.PublicationDigest ?? "");
        AscValidation.Require(await command.ExecuteScalarAsync(ct) is string model && model == (publishedModelDigest ?? profile.Descriptor.Reference.ModelDigest), "version_unavailable", "The exact sealed publication is unavailable.");
    }
    private static AscDocument ReadDocument(NpgsqlDataReader reader)
    {
        using var json = JsonDocument.Parse(reader.GetString(2));
        return new(reader.GetString(0), reader.GetString(1), json.RootElement.Clone());
    }
}
