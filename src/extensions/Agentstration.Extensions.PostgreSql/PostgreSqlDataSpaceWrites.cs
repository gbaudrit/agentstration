using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Microsoft.OData.Edm;
using Npgsql;
using NpgsqlTypes;

namespace Agentstration.Extensions.PostgreSql;

public sealed partial class PostgreSqlDocumentProvider
{
    public IReadOnlyList<string> WriteModes => model is null || model.EntitySet.EntityType.NavigationProperties().Any() ? [] : AscDataSpaceWriteModes.All;

    private const string HeadPartition = "d.store_id=@store AND d.binding_id=@binding AND d.space_id=@space AND d.collection_id=@collection";

    public ValueTask<AscDataSpaceWriteReceipt> WriteAsync(AscDocumentContext context, AscDataSpaceWrite request, CancellationToken ct)
    {
        AscDocumentValidation.Demand(context, "write");
        AscValidation.Require(model is not null && adopted == context.Selection.Target && publishedModelDigest is null
            && context.Policy.WriteModes!.Contains(request.Mode, StringComparer.Ordinal) && WriteModes.Contains(request.Mode, StringComparer.Ordinal),
            "forbidden", "The write target or operation is unavailable.");
        var unit = request.Mode is AscDataSpaceWriteModes.Create or AscDataSpaceWriteModes.Update or AscDataSpaceWriteModes.Delete;
        var existing = request.Mode is AscDataSpaceWriteModes.Update or AscDataSpaceWriteModes.Delete;
        AscValidation.Require(request.Records is not null && request.Records.Count <= limits.MaximumRecordsPerWrite && (!unit || request.Records.Count == (request.Mode == AscDataSpaceWriteModes.Delete ? 0 : 1))
            && (existing ? request.RecordId is not null && AscStructuredEvidence.IsDigest(request.ExpectedRevision)
                : request.RecordId is null && request.ExpectedRevision is null)
            && (request.ExpectedHead is null || AscStructuredEvidence.IsDigest(request.ExpectedHead)),
            "invalid_request", "The write does not satisfy its operation's records and preconditions.");
        if (request.RecordId is not null) AscDocumentValidation.Identity(request.RecordId);
        var records = request.Records.Select(value =>
        {
            AscDocumentValidation.Document(value, context.Policy.MaximumDocumentBytes, limits);
            return model!.ValidateTargetRecord(value);
        }).ToArray();
        AscValidation.Require(records.Select(record => record.Id).Distinct(StringComparer.Ordinal).Count() == records.Length
            && (!existing || records.All(record => record.Id == request.RecordId)), "invalid_input", "The write contains duplicate or changed keys.");
        return MutateAsync(context, "write", request.RequestId, request.NotAfter, request with { NotAfter = default },
            (connection, transaction) => WriteCoreAsync(connection, transaction, context, request, records, ct), ct);
    }

    private async Task<AscDataSpaceWriteReceipt> WriteCoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AscDocumentContext context, AscDataSpaceWrite request, IReadOnlyList<AscDocumentInput> records, CancellationToken ct)
    {
        string? head = null, previousDigest = null;
        await using (var command = Command(connection, transaction, context,
            "SELECT publication_id,digest,model_digest FROM asc_jsonb.heads d WHERE " + HeadPartition))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                head = reader.GetString(0);
                previousDigest = reader.GetString(1);
                AscValidation.Require(reader.GetString(2) == context.Selection.Target!.ModelDigest,
                    "incompatible_model", "This mutable head uses a different adoption model.");
            }
        }
        AscValidation.Require(request.ExpectedHead == previousDigest, "conflict", "The mutable head changed or its precondition is missing.");
        var values = new SortedDictionary<string, AscDocument>(StringComparer.Ordinal);
        if (head is not null)
        {
            var previous = context with { Selection = context.Selection with { Publication = head, PublicationDigest = previousDigest } };
            await using var query = Command(connection, transaction, previous,
                "SELECT d.id,d.revision,d.body::text FROM asc_jsonb.documents d WHERE " + Partition);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                AscValidation.Require(values.Count < limits.MaximumRecordsPerMutableHead, "limit_exceeded", "The mutable head exceeds the record limit.");
                var value = ReadDocument(reader);
                values.Add(value.Id, value);
            }
        }
        if (request.RecordId is { } id)
            AscValidation.Require(values.TryGetValue(id, out var current) && current.Revision == request.ExpectedRevision,
                "conflict", "The record changed or no longer exists.");
        var affected = records.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        if (request.Mode == AscDataSpaceWriteModes.Replace)
        {
            affected.UnionWith(values.Keys);
            values.Clear();
        }
        if (request.Mode == AscDataSpaceWriteModes.Delete)
        {
            affected.Add(request.RecordId!);
            values.Remove(request.RecordId!);
        }
        foreach (var record in records)
        {
            AscValidation.Require(request.Mode is not (AscDataSpaceWriteModes.Append or AscDataSpaceWriteModes.Create)
                || !values.ContainsKey(record.Id), "conflict", "A record with this key already exists.");
            var revision = AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(new
            {
                record.Id,
                record.Value,
                previousDigest,
                request.RequestId
            }, AscContract.JsonOptions));
            values[record.Id] = new(record.Id, revision, record.Value);
        }
        AscValidation.Require(values.Count <= limits.MaximumRecordsPerMutableHead && affected.Count <= limits.MaximumRecordsPerWrite, "limit_exceeded", "The write exceeds the reference provider's capacity.");
        var digest = AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(new
        {
            context.Store,
            context.Selection.Target,
            context.Subject,
            request.Mode,
            request.RequestId,
            Previous = previousDigest,
            Records = values.Values.Select(record => new { record.Id, record.Revision }).ToArray()
        }, AscContract.JsonOptions));
        var publication = new AscDocumentPublication("write-" + digest, digest, values.Count, context.Selection.Target!.ModelDigest);
        var target = context with { Selection = context.Selection with { Publication = publication.Id, PublicationDigest = digest } };
        foreach (var item in values.Values)
        {
            await using var insert = Command(connection, transaction, target,
                "INSERT INTO asc_jsonb.documents(store_id,binding_id,space_id,collection_id,publication_id,id,revision,body) VALUES(@store,@binding,@space,@collection,@publication,@id,@revision,@body)");
            insert.Parameters.AddWithValue("id", item.Id);
            insert.Parameters.AddWithValue("revision", item.Revision);
            insert.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, item.Value.GetRawText());
            await insert.ExecuteNonQueryAsync(ct);
        }
        await using (var seal = Command(connection, transaction, target, """
            INSERT INTO asc_jsonb.publications(store_id,binding_id,space_id,collection_id,publication_id,digest,count,model_digest,sealed)
            VALUES(@store,@binding,@space,@collection,@publication,@digest,@count,@model,true);
            INSERT INTO asc_jsonb.heads(store_id,binding_id,space_id,collection_id,publication_id,digest,model_digest)
            VALUES(@store,@binding,@space,@collection,@publication,@digest,@model)
            ON CONFLICT (store_id,binding_id,space_id,collection_id) DO UPDATE
            SET publication_id=excluded.publication_id,digest=excluded.digest,model_digest=excluded.model_digest
            """))
        {
            seal.Parameters.AddWithValue("digest", digest);
            seal.Parameters.AddWithValue("count", values.Count);
            seal.Parameters.AddWithValue("model", publication.SchemaDigest);
            await seal.ExecuteNonQueryAsync(ct);
        }
        return new(context.Selection.Target, request.Mode, previousDigest, publication, context.Subject,
            affected.Order(StringComparer.Ordinal).ToArray());
    }
}
