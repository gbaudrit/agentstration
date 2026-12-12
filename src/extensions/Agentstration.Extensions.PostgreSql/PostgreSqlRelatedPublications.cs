using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Microsoft.OData.Edm;
using Npgsql;
using NpgsqlTypes;

namespace Agentstration.Extensions.PostgreSql;

public sealed partial class PostgreSqlDocumentProvider
{
    public ValueTask<AscRelatedIngestReceipt> PublishRelatedAsync(AscDocumentContext context, AscStructuredIngest request, CancellationToken ct)
    {
        AscDocumentValidation.Demand(context, "ingest_related");
        var binding = context.ModelBinding!;
        AscStructuredEvidence.ValidateBinding(binding, context.Selection, limits);
        AscDocumentValidation.Identity(request.PublicationId);
        AscValidation.Require(model is not null && adopted == binding.Target && binding.RelatedSet is not null
            && request.Input is not null && AscStructuredEvidence.IsDigest(request.Input.Digest)
            && request.Input.AdaptationDigest == binding.Adaptation?.Digest, "invalid_input", "Invalid related ingestion evidence.");
        var related = binding.RelatedSet;
        var relation = model.RequiredReference(related.Navigation);
        AscValidation.Require(relation.ParentSet == related.EntitySetName, "invalid_mapping", "The related set differs from the model's navigation target.");
        var parentTarget = binding.Target with { EntitySetId = related.EntitySetId };
        var parentBinding = binding with
        {
            Target = parentTarget,
            EntitySetName = related.EntitySetName,
            Mapping = related.Mapping,
            RelatedSet = null
        };
        var parent = new CsdlDocumentModel(parentBinding, limits);
        var parentContext = context with
        {
            Selection = new(parentTarget.EntitySetId) { Target = parentTarget },
            ModelBinding = parentBinding,
            Policy = context.Policy with { Collection = parentTarget.EntitySetId }
        };
        var children = model.Materialize(context, request, ct);
        var parents = parent.Materialize(parentContext, request, ct);
        var parentIds = parents.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        AscValidation.Require(parentIds.Count == parents.Count && children.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() == children.Count
            && children.All(row => row.Value.TryGetProperty(relation.ForeignKey, out var key) && parentIds.Contains(AscStructuredEvidence.Digest(key))),
            "invalid_relation", "A related publication contains duplicate keys or a missing required target.");
        foreach (var record in children.Concat(parents)) AscDocumentValidation.Document(record.Value, context.Policy.MaximumDocumentBytes, limits);
        var digest = AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(new
        {
            context.Store,
            binding.Target,
            Related = parentTarget,
            Model = binding.Model.Digest,
            Source = binding.Source!.Digest,
            ChildMapping = binding.Mapping!.Digest,
            ParentMapping = related.Mapping.Digest,
            request.Input,
            Logical = AscStructuredEvidence.Digest(request.LogicalData),
            request.PublicationId
        }, AscContract.JsonOptions));
        return MutateAsync(context, "ingest_related", request.RequestId, request.NotAfter, request with { NotAfter = default },
            async (connection, transaction) =>
            {
                await LockAsync(connection, transaction, parentContext, ct);
                var child = await StoreRelatedAsync(connection, transaction, context, request.PublicationId, digest, children, ct);
                var ancestor = await StoreRelatedAsync(connection, transaction, parentContext, request.PublicationId, digest, parents, ct);
                var publication = context with { Selection = context.Selection with { Publication = request.PublicationId } };
                await using var group = Command(connection, transaction, publication, """
                    INSERT INTO asc_jsonb.related_groups(store_id,binding_id,space_id,publication_id,child_set,parent_set,digest)
                    VALUES(@store,@binding,@space,@publication,@collection,@parent,@digest) ON CONFLICT DO NOTHING
                    """);
                group.Parameters.AddWithValue("parent", parentTarget.EntitySetId);
                group.Parameters.AddWithValue("digest", digest);
                await group.ExecuteNonQueryAsync(ct);
                return new AscRelatedIngestReceipt(binding.Target, parentTarget, child, ancestor, request.Input.Digest,
                    children.Select(record => Member(binding.Target, record)).Concat(parents.Select(record => Member(parentTarget, record))).ToArray());
            }, ct);
    }

    public async ValueTask<AscRelatedRecord> FollowRelatedAsync(AscDocumentContext context, AscRelatedRead request, CancellationToken ct)
    {
        AscDocumentValidation.Demand(context, "follow_related");
        var binding = context.ModelBinding!;
        AscStructuredEvidence.ValidateBinding(binding, context.Selection, limits);
        AscValidation.Require(model is not null && adopted == binding.Target && binding.RelatedSet is not null
            && context.Selection.Publication is { } && AscStructuredEvidence.IsDigest(context.Selection.PublicationDigest),
            "forbidden", "The exact navigation is unavailable.");
        var related = binding.RelatedSet;
        var relation = model.RequiredReference(related.Navigation);
        AscValidation.Require(relation.ParentSet == related.EntitySetName, "forbidden", "The configured related set is outside the model.");
        var parentTarget = binding.Target with { EntitySetId = related.EntitySetId };
        var parentModel = new CsdlDocumentModel(binding with
        {
            Target = parentTarget,
            EntitySetName = related.EntitySetName,
            Mapping = related.Mapping,
            RelatedSet = null
        });
        var fields = related.ParentReadProperties!;
        AscValidation.Require(fields.All(field => parentModel.EntitySet.EntityType.FindProperty(field) is IEdmStructuralProperty),
            "forbidden", "A projected property is outside the authorized related set.");
        var child = await GetAsync(context with { Policy = context.Policy with { Get = true } }, new(request.RequestId, request.RecordId), ct);
        AscValidation.Require(child.Value.TryGetProperty(relation.ForeignKey, out var key), "invalid_relation", "The exact child reference is unavailable.");
        var parentSelection = context with
        {
            Selection = new(parentTarget.EntitySetId, context.Selection.Publication)
            { Target = parentTarget, PublicationDigest = context.Selection.PublicationDigest }
        };
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await EnsurePublishedAsync(connection, transaction, parentSelection, ct);
        await using var select = Command(connection, transaction, parentSelection,
            "SELECT d.id,d.revision,d.body::text FROM asc_jsonb.documents d WHERE " + Partition + " AND d.id=@id");
        select.Parameters.AddWithValue("id", AscStructuredEvidence.Digest(key));
        await using var reader = await select.ExecuteReaderAsync(ct);
        AscValidation.Require(await reader.ReadAsync(ct), "invalid_relation", "The exact related target is unavailable.");
        var row = ReadDocument(reader);
        var projected = row.Value.EnumerateObject().Where(field => fields.Contains(field.Name, StringComparer.Ordinal))
            .ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
        return new(parentTarget, context.Selection.Publication!, context.Selection.PublicationDigest!,
            row with { Value = JsonSerializer.SerializeToElement(projected) });
    }

    private static AscMaterializationReference Member(AscDataSpaceTarget target, AscDocumentInput record) =>
        new(target.EntitySetId, record.Id, AscStructuredEvidence.Digest(record.Value));

    private async Task<AscDocumentPublication> StoreRelatedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AscDocumentContext context, string id, string digest, IReadOnlyList<AscDocumentInput> records, CancellationToken ct)
    {
        var target = context with { Selection = context.Selection with { Publication = id, PublicationDigest = digest } };
        var modelDigest = context.Selection.Target!.ModelDigest;
        var proof = new AscDocumentPublication(id, digest, records.Count, modelDigest);
        await using var claim = Command(connection, transaction, target, """
            INSERT INTO asc_jsonb.publications(store_id,binding_id,space_id,collection_id,publication_id,digest,count,model_digest,sealed)
            VALUES(@store,@binding,@space,@collection,@publication,@digest,@count,@model,true)
            ON CONFLICT DO NOTHING RETURNING digest
            """);
        claim.Parameters.AddWithValue("digest", digest);
        claim.Parameters.AddWithValue("count", records.Count);
        claim.Parameters.AddWithValue("model", modelDigest);
        if (await claim.ExecuteScalarAsync(ct) is null)
        {
            await using var existing = Command(connection, transaction, target, "SELECT digest FROM asc_jsonb.publications d WHERE " + Partition + " AND sealed");
            AscValidation.Require(await existing.ExecuteScalarAsync(ct) is string value && value == digest,
                "conflict", "The exact related publication already names a different record set.");
            return proof;
        }
        foreach (var record in records)
        {
            await using var insert = Command(connection, transaction, target, """
                INSERT INTO asc_jsonb.documents(store_id,binding_id,space_id,collection_id,publication_id,id,revision,body)
                VALUES(@store,@binding,@space,@collection,@publication,@id,@revision,@body)
                """);
            insert.Parameters.AddWithValue("id", record.Id);
            insert.Parameters.AddWithValue("revision", digest);
            insert.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, record.Value.GetRawText());
            await insert.ExecuteNonQueryAsync(ct);
        }
        return proof;
    }
}
