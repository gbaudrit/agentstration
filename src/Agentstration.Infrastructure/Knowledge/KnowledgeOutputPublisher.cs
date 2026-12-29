using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Artifacts.Contracts;
using Agentstration.Asc.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Knowledge;

public sealed class KnowledgeOutputPublisher(IStoragePublicationGateway publications, IResourceStore resources,
    IArtifactDurableStore durable, IAuthorizationService authorization, ICurrentRequestContext current, IRequestContextScopeFactory scopes,
    IStoredArtifactRegistrar artifacts, IRuntimeExecutionStateStore executionStates, TimeProvider? clock = null, StorageContentOptions? options = null,
    IStructuredIngestion? ingestion = null, IStorePublicationQuery? queries = null, AscStructuredIngestionLimits? ingestionLimits = null,
    ArtifactStorageReferenceLimits? referenceLimits = null, KnowledgeAccessOptions? knowledgeOptions = null,
    KnowledgeProtectedFragments? fragments = null) : IKnowledgeOutputPublisher
{
    private const string PublicationStateType = "knowledge-projection-publication";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static KnowledgeProjectionException WriteExpired() => new("knowledge_publication_write_expired",
        "The admitted publication write window expired before confirmation.");

    private static KnowledgeProjectionException DocumentLimit(int received, int maximum) => new(
        "knowledge_output_document_limit", FormattableString.Invariant(
            $"Knowledge publication: received {received} documents; the effective publication limit is {maximum}."));

    public async Task<KnowledgePublishedOutput> PublishAsync(ProjectionResource source,
        KnowledgeProjectionResource projection, KnowledgeProjectionManifest manifest,
        IProgress<(int Processed, int Total)>? progress, CancellationToken cancellationToken)
    {
        var output = projection.Output;
        var plan = projection.StructuredOutput;
        if (output is null && (plan is null || ingestion is null || queries is null))
            throw new KnowledgeProjectionException("knowledge_output_required", "An admitted output destination is required.");
        if (source.Definition.ProtectedFragments is not null && (plan is not null || output is null))
            throw new KnowledgeProjectionException("knowledge_protection_unsupported", "Protected output requires owned JSON records.");
        var consumer = current.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(current.Current.TenantId),
            _ => ResourceScopeRef.Workspace(current.Current.WorkspaceId)
        };
        var context = new StorageResolutionContext(consumer, source.Address);
        var target = output is null ? null : new StorageContentRequest(output.Storage, context,
            output.Rule with { Prefix = output.Rule.Prefix + "knowledge/" + source.Uid.ToString("N") + "/" });
        var prepared = new List<(KnowledgeProjectionArtifact Artifact, StructuredIngestionReceipt Receipt)>();
        var maximumRecords = StorageRecordSets.MaximumRecords;
        var structuredLimit = (ingestionLimits ?? new()).MaximumRecordsPerPublication;
        var documentLimit = plan is { Adaptation: null } ? new KnowledgeDocumentPublicationLimit(structuredLimit) : null;
        var accepted = 0;
        var publicationScope = ResourceScopeRef.Workspace(projection.WorkspaceId);
        var time = clock ?? TimeProvider.System;
        var deadline = projection.WriteNotAfter ?? time.GetUtcNow().Add((knowledgeOptions ?? new()).PublicationWriteTimeout);
        var result = new List<KnowledgeSnapshotArtifact>();
        foreach (var item in manifest.Artifacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var contract = item.DataContract;
            var recordContract = item.RecordContract;
            ReadOnlyMemory<byte> bytes;
            var mediaType = item.MediaType ?? "application/octet-stream";
            if (item.Kind == KnowledgeArtifactKind.Inline)
            {
                if (item.ContentBase64 is not { } encoded || encoded.Length > (((options ?? new()).MaximumObjectBytes + 2L) / 3) * 4)
                    throw new KnowledgeProjectionException("knowledge_output_invalid", "Inline content is required and must be bounded.");
                bytes = Convert.FromBase64String(encoded);
            }
            else
            {
                await authorization.EnsurePermissionAsync(current.Current, AuthorizationPermissions.ArtifactsReadContent, cancellationToken);
                FlowRunArtifactResource artifact;
                using (scopes.Push(current.Current))
                    artifact = (await resources.GetExactAsync<FlowRunArtifactResource>(ScopedResourceAddress.Create(
                    ResourceScopeRef.Workspace(current.Current.WorkspaceId), ResourceNamespace.Default,
                    ArtifactResourceKinds.FlowRunArtifact, FlowRunArtifactId.Parse(item.ArtifactId).ToString()), cancellationToken))?.Value
                    ?? throw new KnowledgeProjectionException("knowledge_output_artifact_missing", "The output Artifact is unavailable.");
                if (artifact.Receipt.Length > (options ?? new()).MaximumObjectBytes) throw new KnowledgeProjectionException("knowledge_output_too_large", "The output exceeds the publication limit.");
                bytes = await durable.ReadAsync(new(current.Current.WorkspaceId), artifact.Receipt.OpaqueReference, 0, (int)artifact.Receipt.Length, cancellationToken);
                if (bytes.Length != artifact.Receipt.Length) throw new KnowledgeProjectionException("knowledge_output_incomplete", "The output Artifact is incomplete.");
                if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes.Span)), artifact.Receipt.Sha256,
                    StringComparison.OrdinalIgnoreCase))
                    throw new KnowledgeProjectionException("knowledge_output_integrity", "The durable Artifact content differs from its receipt.");
                mediaType = artifact.Receipt.MediaType;
                contract = artifact.Receipt.DataContract ?? contract;
                recordContract = artifact.Receipt.Materialization?.RecordContract ?? recordContract;
            }
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes.Span));
            if (item.Digest is { } expected && !string.Equals(expected.Replace("sha256:", "", StringComparison.OrdinalIgnoreCase), digest, StringComparison.OrdinalIgnoreCase))
                throw new KnowledgeProjectionException("knowledge_output_integrity", "The output digest differs from the declared content.");
            if (plan is not null)
            {
                if (documentLimit is not null && mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
                {
                    var admitted = documentLimit.Select(bytes, plan.Mapping.GetProperty("sourcePointer").GetString()!, accepted);
                    if (admitted is null) continue;
                    bytes = admitted.Value;
                }
                var identity = StorageRecordSets.Digest(Encoding.UTF8.GetBytes(item.ArtifactId));
                try
                {
                    var publicationId = $"knowledge-{projection.Uid:N}-{identity}";
                    var inputDigest = StorageRecordSets.Digest(bytes.Span);
                    var saved = await ReadPreparedAsync(publicationId);
                    if (saved is null)
                    {
                        if (deadline <= time.GetUtcNow()) throw WriteExpired();
                        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
                        var preparedReceipt = progress is null
                            ? await ingestion!.PrepareAsync(plan, publicationId, mediaType, stream, deadline, cancellationToken)
                            : await ingestion!.PrepareWithProgressAsync(plan, publicationId, mediaType, stream, deadline,
                                new PublicationProgress(progress, accepted), cancellationToken);
                        saved = new(inputDigest, mediaType, preparedReceipt);
                        if (!await executionStates.TryCreateAsync(new(publicationScope, projection.ProjectionFlowRunId,
                            PublicationStateType, publicationId, JsonSerializer.SerializeToElement(saved, Json),
                            time.GetUtcNow()), cancellationToken))
                            saved = await ReadPreparedAsync(publicationId);
                    }
                    if (saved is null || saved.InputDigest != inputDigest || saved.MediaType != mediaType
                        || saved.Receipt.PublicationId != publicationId)
                        throw new KnowledgeProjectionException("knowledge_output_integrity", "The output differs from the prepared publication.");
                    var receipt = saved.Receipt;
                    accepted = checked(accepted + receipt.Count);
                    if (plan.Adaptation is not null && accepted > structuredLimit)
                        throw DocumentLimit(accepted, structuredLimit);
                    prepared.Add((item, receipt));
                }
                catch (StoreException exception) { throw PublicationError(exception); }
                continue;
            }

            KnowledgeFragmentReceipt? receiptEvidence = null;
            JsonElement[]? records = null;
            if (recordContract is null && mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                using var document = JsonDocument.Parse(bytes);
                JsonRecordProjection normalized;
                try { normalized = JsonRecordProjection.Normalize(document.RootElement, contract); }
                catch (ArgumentException) { throw new KnowledgeProjectionException("knowledge_output_records_required", "JSON publication requires an object or an explicit json.explode record collection."); }
                recordContract = normalized.RecordContract;
                bytes = StorageRecordSets.Encode(normalized.Value.EnumerateArray().ToArray(), maximumRecords);
            }
            if (recordContract is not null)
            {
                using var document = JsonDocument.Parse(bytes);
                var selected = document.RootElement;
                if (selected.ValueKind == JsonValueKind.Array && selected.GetArrayLength() > maximumRecords)
                    throw DocumentLimit(selected.GetArrayLength(), maximumRecords);
                if (source.Definition.ProtectedFragments is not null)
                {
                    if (fragments is null || !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
                        throw new KnowledgeProjectionException("knowledge_protection_unsupported", "Protected output requires JSON records.");
                    (selected, receiptEvidence) = await fragments.ProtectAsync(source, projection.WorkspaceId,
                        projection.Uid, item.ArtifactId, selected, cancellationToken);
                }
                var projectionRecords = new JsonRecordProjection { Value = selected, RecordContract = recordContract, SelectionPath = "" };
                projectionRecords.Validate(maximumRecords, cancellationToken);
                records = selected.EnumerateArray().Select(value => value.Clone()).ToArray();
                bytes = StorageRecordSets.Encode(records, maximumRecords);
                contract = JsonRecordProjection.Collection(recordContract, maximumRecords: maximumRecords);
                digest = StorageRecordSets.Digest(bytes.Span);
                mediaType = "application/json";
            }
            if (contract is not null)
            {
                var concrete = DataContracts.Declared(contract.Schema, contract.Origin, contract.MediaType)!;
                _ = DataContracts.ReadText(concrete, Encoding.UTF8.GetString(bytes.Span), "snapshot-output", projection.ProjectionFlowRunId);
                contract = concrete with { DeclaredMode = contract.DeclaredMode, Validated = true, SchemaEvidence = contract.SchemaEvidence };
            }
            if (source.Definition.ProtectedFragments is not null && receiptEvidence is null)
                throw new KnowledgeProjectionException("knowledge_protection_incomplete", "The protected publication is incomplete.");
            var reference = records is not null
                ? await publications.PrepareRecordsAsync(target!, projection.Name + ":" + item.ArtifactId, records, cancellationToken)
                : await publications.PrepareAsync(target!, projection.Name + ":" + item.ArtifactId, bytes, cancellationToken);
            result.Add(new()
            {
                Contribution = KnowledgeContributions.ForPublication(source.Uid, projection, item),
                ArtifactId = item.ArtifactId,
                Content = reference,
                ProtectedFragments = receiptEvidence,
                DataContract = contract,
                RecordContract = recordContract,
                Length = bytes.Length,
                Sha256 = digest,
                MediaType = mediaType,
                ProducerFlowRunId = projection.ProjectionFlowRunId,
                ProducerFlowStepId = string.Empty,
                StorageFlowRunId = string.Empty,
                Provenance = new Dictionary<string, string>(item.Provenance) { ["publication"] = projection.Name }
            });
        }
        if (plan is not null)
        {
            try
            {
                var schema = await queries!.DescribeRecordSchemaAsync(plan.Destination, plan.EntitySetUid, cancellationToken);
                var record = DataContracts.Declared(schema, $"store:{plan.Destination.Uid:N}/{plan.Destination.ModelRevisionUid:N}/{plan.EntitySetUid:N}", "application/json")!
                    with
                { Validated = true };
                foreach (var (_, receipt) in prepared)
                    await ingestion!.ValidateRetentionSizeAsync(plan, receipt, reference =>
                        ArtifactStorageReferences.ValidateSize(Materialization(projection.WorkspaceId, reference), referenceLimits), cancellationToken);

                var total = prepared.Sum(item => item.Receipt.Count);
                foreach (var (item, receipt) in prepared)
                {
                    // Only the completed Projection can advance the producer head, after every
                    // publication has been retained, registered and attached to its Snapshot.
                    var expired = deadline <= time.GetUtcNow();
                    if (!expired)
                        await ingestion!.SealAsync(plan, receipt, cancellationToken);
                    StoragePublicationReference reference;
                    try { reference = await ingestion!.RetainAsync(plan, receipt, cancellationToken); }
                    catch (StoreException exception) when (expired && exception.Code == "store_provider_version_unavailable")
                    { throw WriteExpired(); }
                    result.Add(new()
                    {
                        ArtifactId = item.ArtifactId,
                        Contribution = KnowledgeContributions.ForPublication(source.Uid, projection, item),
                        Content = reference,
                        DataContract = JsonRecordProjection.Collection(record, allowEmpty: true, maximumRecords: receipt.Count),
                        RecordContract = record,
                        Length = reference.Length,
                        Sha256 = reference.Sha256,
                        MediaType = "application/json",
                        ProducerFlowRunId = projection.ProjectionFlowRunId,
                        ProducerFlowStepId = string.Empty,
                        StorageFlowRunId = string.Empty,
                        Provenance = new Dictionary<string, string>(item.Provenance) { ["publication"] = projection.Name }
                    });
                }
                progress?.Report((total, total));
            }
            catch (StoreException exception) { throw PublicationError(exception); }
            catch (ArtifactValidationException exception) { throw new KnowledgeProjectionException(exception.Code, exception.Message, exception); }
        }
        // Validate and prepare the complete set before sealing any newly written output.
        try
        {
            var sealedPublications = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in result)
            {
                var reference = item.Content!;
                if (reference.Store is null && sealedPublications.Add(reference.Key))
                    await publications.SealAsync(reference, cancellationToken);
            }
        }
        catch (Agentstration.Storage.StorageException exception) when (exception.Code == "storage_publication_unavailable")
        {
            throw new KnowledgeProjectionException("knowledge_projection_publication_pending",
                "The prepared output will resume sealing with its original publication identity.", exception);
        }
        var catalogued = new List<KnowledgeSnapshotArtifact>(result.Count);
        try
        {
            foreach (var item in result)
            {
                var reference = item.Content!;
                FlowRunArtifactResource artifact;
                using (scopes.Push(current.Current))
                    artifact = await artifacts.RegisterStoredAsync(new(ArtifactStorageReferences.PublicationIdentity(reference),
                        projection.ProjectionFlowRunId, new(source.ScopeRef!.Value, source.Namespace, source.Kind, source.Name),
                        projection.Name, item.MediaType, Materialization(projection.WorkspaceId, reference) with { RecordContract = item.RecordContract },
                        ProducerUid: source.Uid, ProducerGeneration: source.Generation, DataContract: item.DataContract,
                        Provenance: item.Provenance), cancellationToken);
                catalogued.Add(item with
                {
                    PreparedArtifactId = projection.KnowledgeVersion is null ? null : item.ArtifactId,
                    ArtifactId = artifact.ArtifactId.ToString(),
                    ProducerFlowRunId = artifact.ProducerFlowRunId,
                    ProducerFlowStepId = artifact.ProducerFlowStepId,
                    StorageFlowRunId = artifact.Receipt.StorageFlowRunId
                });
            }
        }
        catch (ArtifactValidationException exception)
        {
            throw new KnowledgeProjectionException(exception.Code, exception.Message, exception);
        }
        catch (Exception exception) when (exception is ResourceConcurrencyException
            or StorageException { StatusCode: 503 or 504 } or StorageException { Code: "storage_publication_unavailable" })
        {
            throw new KnowledgeProjectionException("knowledge_projection_publication_pending",
                "Sealed output will resume Artifact registration with its original publication identities.", exception);
        }
        return new(catalogued, documentLimit?.GetWarning(accepted));

        async Task<PreparedPublication?> ReadPreparedAsync(string publicationId) =>
            (await executionStates.GetExactAsync(publicationScope, projection.ProjectionFlowRunId,
                PublicationStateType, publicationId, cancellationToken))?.Payload.Deserialize<PreparedPublication>(Json);
    }

    private sealed record PreparedPublication(string InputDigest, string MediaType, StructuredIngestionReceipt Receipt);

    private static ArtifactStorageMaterialization Materialization(Guid workspaceId, StoragePublicationReference reference) =>
        new(new(workspaceId), reference.Target, reference.Key, reference.Version, reference.Length, reference.Sha256, reference);

    private sealed class PublicationProgress(IProgress<(int Processed, int Total)> progress, int completed)
        : IProgress<(int Processed, int Total)>
    {
        public void Report((int Processed, int Total) value) =>
            progress.Report((completed + value.Processed, completed + value.Total));
    }

    private static KnowledgeProjectionException PublicationError(StoreException error) => error.Status is 503 or 504
        ? new("knowledge_projection_publication_pending", "The Store publication will resume with its original identity.", error)
        : new(error.Code, error.Message, error);
}
