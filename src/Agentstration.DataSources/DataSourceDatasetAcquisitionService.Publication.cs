using System.Text.Json;
using Agentstration.Artifacts.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.DataSources;

public sealed partial class DataSourceDatasetAcquisitionService
{
    /// <summary>Read durable execution evidence without running or repairing any operation.</summary>
    public Task<StoredResource<DataSourceAcquisitionResource>> ObserveAsync(
        StoredResource<DataSourceAcquisitionResource> stored, CancellationToken token) => ObserveCoreAsync(stored, false, token);

    private async Task<StoredResource<DataSourceAcquisitionResource>> ObserveCoreAsync(
        StoredResource<DataSourceAcquisitionResource> stored, bool includeTerminalOutcome, CancellationToken token)
    {
        var value = stored.Value;
        if (value.Dataset?.DurablePublication != true || Terminal(value.State)) return stored;
        var run = await flows.ObserveAsync(value.WorkspaceId, value.FlowRunId, value.TenantId, value.CreatedBy, token);
        if (run is null) return stored;
        // Only execution/recovery records the terminal acquisition outcome; readers cannot race that commit.
        var state = Terminal(run.State) && !includeTerminalOutcome ? value.State : run.State;
        if (state == DataSourceAcquisitionState.Succeeded && (value.Manifest is null || value.PublicationSealedAt is null))
            state = DataSourceAcquisitionState.Failed;
        var errorCode = run.ErrorCode ?? (state == DataSourceAcquisitionState.Failed
            ? value.ErrorCode ?? "data_source_publication_unconfirmed" : null);
        return stored with
        {
            Value = value with
            {
                State = state,
                Progress = run.Progress,
                ContractFailure = run.ContractFailure ?? value.ContractFailure,
                CompletedAt = Terminal(state) ? run.CompletedAt ?? value.CompletedAt : null,
                ErrorCode = errorCode,
                ErrorMessage = run.ErrorMessage ?? value.ErrorMessage ?? StructuredIngestionErrorMessage(errorCode)
            }
        };
    }

    internal static string? StructuredIngestionErrorMessage(string? code) => code switch
    {
        "store_provider_schema_validation" => "The logical input does not match the declared source schema.",
        "structured_ingestion_input_limit" => "The original input exceeds the configured ingestion size limit.",
        "structured_ingestion_logical_limit" => "The logical input exceeds the configured ingestion size limit.",
        "structured_ingestion_request_limit" => "The request exceeds the configured ingestion request size limit.",
        "structured_ingestion_records_limit" => "The projected collection exceeds the configured publication record limit.",
        "structured_ingestion_receipt_limit" => "The structured ingestion receipt exceeds the configured size limit.",
        "data_source_write_outcome_unknown" => "The publication deadline expired before Storage confirmed the write outcome.",
        _ => StoreProviderDiagnostics.Message(code)
    };

    /// <summary>Called exclusively by the accepted root's governed publication Tool steps.</summary>
    public async Task ExecutePublicationStepAsync(string id, string runId, string phase, CancellationToken token)
    {
        var acquisition = await GetExecutionAsync(id, runId, token);
        if (acquisition.FlowRunId != runId || acquisition.Dataset?.DurablePublication != true)
            throw Invalid("data_source_publication_execution_denied", "Publication requires its accepted durable root.");
        var address = new ScopedResourceAddress(acquisition.ScopeRef!.Value, acquisition.Namespace, acquisition.Kind, acquisition.Name);
        var stored = await execution.InWorkspaceAsync(() => store.GetExactAsync<DataSourceAcquisitionResource>(address, token))
            ?? throw Invalid("data_source_acquisition_not_found", "The accepted acquisition is unavailable.");
        acquisition = stored.Value;
        await ValidateExecutionAsync(acquisition, token);
        var dataset = acquisition.Dataset!;
        if (dataset.StructuredIngestion is { } ingestion)
        {
            await ExecuteStructuredPublicationAsync(stored, ingestion, phase, token);
            return;
        }
        var target = DataSourceDatasetCompositionService.Target(acquisition, execution.ConsumerScope);
        if (recordPublications is null) throw Invalid("data_source_record_storage_unavailable", "Record publication is unavailable.");
        switch (phase)
        {
            case "prepare":
                var run = await flows.GetAsync(acquisition.WorkspaceId, runId, acquisition.TenantId, acquisition.CreatedBy, token);
                if (run?.ProcessingOutput is not { } output)
                    throw Invalid("data_source_output_missing", "The accepted transformations have not completed.");
                var expanded = ExpandedOutput(output);
                var projection = expanded?.Records ?? JsonRecordProjection.Parse(output);
                var value = expanded is null ? projection?.Value ?? output : output;
                if (dataset.OutputSchemaSnapshot is not null)
                    DataContracts.Validate(DataSourceDatasetCompositionService.Contract(dataset, acquisition.Name), value, "acquisition-output", runId);
                else DataSourceDatasetCompositionService.ValidateOutput(dataset.OutputSchema, value, compositions.MaximumValueBytes);
                projection ??= JsonRecordProjection.Normalize(value,
                    DataSourceDatasetCompositionService.Contract(dataset, $"datasource:{acquisition.DataSourceName}/acquisition:{id}/output"));
                var records = projection.Value.EnumerateArray().ToArray();
                var bytes = StorageRecordSets.Encode(records);
                if (bytes.Length > compositions.MaximumValueBytes || bytes.Length > target.Policy.MaximumWriteBytes)
                    throw Invalid("data_source_output_too_large", "The normalized result exceeds the publication limit.");
                if (acquisition.Publication is { } prepared)
                {
                    if (prepared.Length != bytes.Length || !SameDigest(prepared.Sha256, Digest(bytes)))
                        throw Invalid("data_source_publication_conflict", "Prepared membership differs from the accepted output.");
                    return;
                }
                if (acquisition.WriteNotAfter is null)
                {
                    acquisition = acquisition with { Generation = checked(acquisition.Generation + 1), WriteNotAfter = clock.GetUtcNow().Add(compositions.PublicationWriteTimeout), State = DataSourceAcquisitionState.Running };
                    stored = await execution.InWorkspaceAsync(() => store.PutExactAsync(address.ScopeRef, acquisition, stored.ETag, false, token));
                }
                if (acquisition.WriteNotAfter <= clock.GetUtcNow())
                    throw Invalid("data_source_write_outcome_unknown", "The publication deadline expired without confirmation.");
                var publication = await recordPublications.PrepareRecordsAsync(target, id, records, token, acquisition.WriteNotAfter);
                acquisition = acquisition with { Generation = checked(acquisition.Generation + 1), Publication = publication, RecordContract = projection.RecordContract, ExpandedArtifacts = expanded?.Artifacts };
                break;
            case "seal":
                if (acquisition.Publication is null) throw Invalid("data_source_publication_not_prepared", "Publication must be prepared first.");
                if (acquisition.PublicationSealedAt is not null) return;
                await recordPublications.SealAsync(acquisition.Publication, token);
                acquisition = acquisition with { Generation = checked(acquisition.Generation + 1), PublicationSealedAt = clock.GetUtcNow() };
                break;
            case "register":
                if (acquisition.PublicationSealedAt is null || acquisition.Publication is not { } sealedPublication || acquisition.RecordContract is null)
                    throw Invalid("data_source_publication_not_sealed", "Artifact registration requires confirmed sealing.");
                if (acquisition.Manifest is not null) return;
                var content = new StorageObject(sealedPublication.Key, sealedPublication.Version, sealedPublication.Length, sealedPublication.Sha256, string.Empty);
                var manifest = await RegisterPublicationArtifactsAsync(acquisition, sealedPublication, acquisition.RecordContract, "publication-register", token);
                acquisition = acquisition with { Generation = checked(acquisition.Generation + 1), Content = content, Manifest = manifest };
                break;
            default: throw Invalid("data_source_publication_phase_invalid", "Unknown publication phase.");
        }
        _ = await execution.InWorkspaceAsync(() => store.PutExactAsync(address.ScopeRef, acquisition, stored.ETag, false, token));
    }

    private async Task ExecuteStructuredPublicationAsync(
        StoredResource<DataSourceAcquisitionResource> stored, AcceptedStructuredIngestion plan, string phase, CancellationToken ct)
    {
        var acquisition = stored.Value;
        var address = new ScopedResourceAddress(acquisition.ScopeRef!.Value, acquisition.Namespace, acquisition.Kind, acquisition.Name);
        var ingestion = structuredIngestion ?? throw Invalid("data_source_structured_storage_unavailable", "Structured ingestion is unavailable.");
        try
        {
            switch (phase)
            {
                case "prepare":
                    if (acquisition.StructuredReceipt is not null) return;
                    var run = await flows.GetAsync(acquisition.WorkspaceId, acquisition.FlowRunId, acquisition.TenantId, acquisition.CreatedBy, ct);
                    if (run?.ProcessingOutput is not { } output)
                        throw Invalid("data_source_output_missing", "The acquisition did not return input for ingestion.");
                    var deadline = acquisition.WriteNotAfter;
                    if (deadline is null)
                    {
                        deadline = clock.GetUtcNow().Add(compositions.PublicationWriteTimeout);
                        acquisition = acquisition with { Generation = checked(acquisition.Generation + 1), WriteNotAfter = deadline, State = DataSourceAcquisitionState.Running };
                        stored = await execution.InWorkspaceAsync(() => store.PutExactAsync(address.ScopeRef, acquisition, stored.ETag, false, ct));
                    }
                    if (deadline <= clock.GetUtcNow())
                        throw Invalid("data_source_write_outcome_unknown", "The publication deadline expired without confirmation.");
                    var (mediaType, bytes) = StructuredInput(output, plan.Adaptation is not null);
                    if (bytes.Length > compositions.MaximumValueBytes)
                        throw Invalid("structured_ingestion_input_limit", FormattableString.Invariant(
                            $"The original input exceeds the acquisition limit of {compositions.MaximumValueBytes} bytes."));
                    using (var stream = new MemoryStream(bytes, writable: false))
                    {
                        var receipt = await ingestion.PrepareAsync(plan, acquisition.Name, mediaType, stream, deadline.Value, ct);
                        acquisition = acquisition with { Generation = checked(acquisition.Generation + 1), StructuredReceipt = receipt };
                    }
                    break;
                case "seal":
                    if (acquisition.PublicationSealedAt is not null) return;
                    if (acquisition.StructuredReceipt is not { } prepared)
                        throw Invalid("data_source_publication_not_prepared", "Publication must be prepared first.");
                    await ingestion.SealAsync(plan, prepared, acquisition.Uid, acquisition.CreatedAt, ct);
                    acquisition = acquisition with { Generation = checked(acquisition.Generation + 1), PublicationSealedAt = clock.GetUtcNow() };
                    break;
                case "register":
                    if (acquisition.Manifest is not null) return;
                    if (acquisition.PublicationSealedAt is null || acquisition.StructuredReceipt is not { } sealedReceipt)
                        throw Invalid("data_source_publication_not_sealed", "Artifact registration requires confirmed sealing.");
                    var publication = await ingestion.RetainAsync(plan, sealedReceipt, ct);
                    var schema = await (storeQueries ?? throw Invalid("data_source_structured_storage_unavailable",
                        "Structured query contracts are unavailable.")).DescribeRecordSchemaAsync(
                            plan.Destination, plan.EntitySetUid, ct);
                    var recordContract = DataContracts.Declared(schema,
                        $"store:{plan.Destination.Uid:N}/{plan.Destination.ModelRevisionUid:N}/{plan.EntitySetUid:N}", "application/json")!
                        with
                    { Validated = true };
                    var manifest = await RegisterPublicationArtifactsAsync(acquisition, publication, recordContract, "publication-register", ct);
                    acquisition = acquisition with
                    {
                        Generation = checked(acquisition.Generation + 1),
                        Publication = publication,
                        RecordContract = recordContract,
                        Content = new(publication.Key, publication.Version, publication.Length, publication.Sha256, string.Empty),
                        Manifest = manifest
                    };
                    break;
                default:
                    throw Invalid("data_source_publication_phase_invalid", "Unknown publication phase.");
            }
            _ = await execution.InWorkspaceAsync(() => store.PutExactAsync(address.ScopeRef, acquisition, stored.ETag, false, ct));
        }
        catch (StoreException error)
        {
            throw TranslatePublicationError(error);
        }
    }

    internal static Exception TranslatePublicationError(StoreException error) =>
        error.IsPublicDiagnostic || error.Status is 503 or 504
            ? new Agentstration.Storage.StorageException(error.Code, error.Message, error.Status) { IsPublicDiagnostic = error.IsPublicDiagnostic }
            : Invalid(error.Code, error.Message);

    private static (string MediaType, byte[] Bytes) StructuredInput(JsonElement output, bool hasAdaptation)
    {
        if (output.ValueKind == JsonValueKind.Object && output.TryGetProperty("mediaType", out var media)
            && media.ValueKind == JsonValueKind.String && output.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.String)
        {
            var mediaType = media.GetString()!;
            if (hasAdaptation || mediaType == "application/json" || mediaType.EndsWith("+json", StringComparison.Ordinal))
                return (mediaType, System.Text.Encoding.UTF8.GetBytes(content.GetString()!));
        }
        return ("application/json", JsonSerializer.SerializeToUtf8Bytes(output));
    }

}
