using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.DataSources;

/// <summary>Projects an authoritative terminal Flow outcome without invoking providers or repairing content.</summary>
public sealed class DataSourceFlowOutcomeService(IResourceStore store, IRequestContextScopeFactory scopes,
    IAuthorizationService authorization, IStructuredIngestion ingestion, IDataSourceHistoryMaintenance? history = null, DataSourceContentOptions? contentOptions = null, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task ApplyAsync(Guid workspaceId, string runId, DataSourceAcquisitionState state,
        DateTimeOffset completedAt, string? code, JsonElement? output, DataSourceAcquisitionProgress progress, DataContractFailure? contractFailure, CancellationToken token)
    {
        using var system = scopes.PushSystem();
        var owner = ResourceScopeRef.Workspace(workspaceId);
        var records = await store.ListExactAsync<DataSourceAcquisitionResource>(owner, DataSourceResourceKinds.DataSourceAcquisition, 0, 10000, token);
        foreach (var original in records.Where(item => item.Value.FlowRunId == runId && (item.Value.Dataset?.DurablePublication == true || item.Value.Dataset is { Definition.Retained: false })))
        {
            var stored = original;
            for (var retry = 0; ; retry++)
            {
                var value = stored.Value;
                if (value.State == DataSourceAcquisitionState.Succeeded)
                {
                    if (value.ProducerPublicationPending) await CompletePublicationAsync(stored, token);
                    break;
                }
                var completionTime = value.CompletedAt ?? ResolveCompletedAt(value, completedAt);
                var finalState = state;
                var errorCode = code;
                if (state == DataSourceAcquisitionState.Succeeded && value.Dataset is { Definition.Retained: false } direct)
                {
                    try
                    {
                        if (output is not { } directOutput) throw new DataSourceAcquisitionException("data_source_output_missing", "No direct output is available.");
                        var expanded = direct.Composition is null ? null : DataSourceDatasetAcquisitionService.ExpandedOutput(directOutput);
                        var projection = expanded?.Records ?? (direct.Composition is null ? null : JsonRecordProjection.Parse(directOutput));
                        var valueToValidate = expanded is null ? projection?.Value ?? directOutput : directOutput;
                        if (direct.OutputSchemaSnapshot is not null)
                        {
                            if (JsonSerializer.SerializeToUtf8Bytes(valueToValidate).Length > (contentOptions ?? new()).MaximumValueBytes)
                                throw new DataSourceAcquisitionException("data_source_output_too_large", "The direct result exceeds its accepted limit.");
                            DataContracts.Validate(DataSourceDatasetCompositionService.Contract(direct, value.Name), valueToValidate, "acquisition-output", runId);
                        }
                        else DataSourceDatasetCompositionService.ValidateOutput(direct.OutputSchema, valueToValidate, (contentOptions ?? new()).MaximumValueBytes);
                        projection ??= DirectDataSourceRecords.Normalize(directOutput, DataSourceDatasetCompositionService.Contract(direct, value.Name));
                        var bytes = StorageRecordSets.Encode(projection.Value.EnumerateArray().ToArray());
                        value = value with { DirectResult = new(bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), value.DirectResult?.ExpiresAt ?? clock.GetUtcNow().AddMinutes(5), value.IdempotencyKey ?? value.Name), RecordContract = projection.RecordContract, ExpandedArtifacts = expanded?.Artifacts };
                    }
                    catch (Exception exception) when (exception is ArgumentException or DataContractException or DataSourceValidationException or DataSourceAcquisitionException)
                    {
                        finalState = DataSourceAcquisitionState.Failed;
                        contractFailure = (exception as DataContractException)?.Failure;
                        errorCode = exception switch
                        {
                            DataSourceValidationException invalid => invalid.Code,
                            DataSourceAcquisitionException invalid => invalid.Code,
                            DataContractException invalid => invalid.Code,
                            _ => "data_source_record_projection_invalid"
                        };
                    }
                }
                if (value.Dataset?.DurablePublication == true && state == DataSourceAcquisitionState.Succeeded && (value.Manifest is null || value.PublicationSealedAt is null))
                {
                    finalState = DataSourceAcquisitionState.Failed;
                    errorCode = "data_source_publication_unconfirmed";
                }
                var errorMessage = errorCode is not null && progress.ErrorCode == errorCode ? progress.ErrorMessage : null;
                try
                {
                    var completed = await store.PutExactAsync(owner, value with
                    {
                        Generation = checked(value.Generation + 1),
                        State = finalState,
                        ProducerPublicationPending = finalState == DataSourceAcquisitionState.Succeeded
                            && value.Dataset?.StructuredIngestion?.ProducerRevision is not null,
                        Progress = progress with { State = finalState.ToString(), ErrorCode = errorCode, ErrorMessage = errorMessage, CompletedAt = progress.CompletedAt ?? completedAt },
                        CompletedAt = completionTime,
                        ErrorCode = errorCode,
                        ErrorMessage = errorMessage ?? value.ErrorMessage ?? DataSourceDatasetAcquisitionService.StructuredIngestionErrorMessage(errorCode),
                        ContractFailure = contractFailure,
                        Status = new() { ProvisioningState = finalState == DataSourceAcquisitionState.Succeeded ? ProvisioningState.Succeeded : ProvisioningState.Failed }
                    }, stored.ETag, false, token);
                    if (finalState == DataSourceAcquisitionState.Succeeded)
                        await CompletePublicationAsync(completed, token);
                    break;
                }
                catch (ResourceConcurrencyException) when (retry < 3)
                {
                    stored = await store.GetExactAsync<DataSourceAcquisitionResource>(new(owner, value.Namespace, value.Kind, value.Name), token) ?? throw new DataSourceAcquisitionException("data_source_acquisition_not_found", "The accepted acquisition is unavailable.");
                }
            }
        }
    }

    internal async Task CompletePublicationAsync(StoredResource<DataSourceAcquisitionResource> completed, CancellationToken token)
    {
        var value = completed.Value;
        if (value.State != DataSourceAcquisitionState.Succeeded || value.VerifiedOrigin is not { IsValid: true }
            || value.ScopeRef != ResourceScopeRef.Workspace(value.WorkspaceId)) return;
        using var callerScope = DataSourceExecutionContext.Resume(scopes, value, out var caller);
        try
        {
            await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, token);
            if (value.ProducerPublicationPending)
            {
                if (value.Dataset?.StructuredIngestion is not { ProducerRevision: { } producer } plan
                    || producer.Uid != value.DataSourceUid || producer.Generation != value.DataSourceGeneration
                    || producer.Address != new ScopedResourceAddress(value.DataSourceScopeRef, value.DataSourceNamespace,
                        DataSourceResourceKinds.DataSource, value.DataSourceName)
                    || value.Manifest is null || value.StructuredReceipt is not { } receipt
                    || value.PublicationSealedAt is not { } sealedAt || value.Publication?.Store is not { } target
                    || target.StoreUid != plan.Destination.Uid || target.Address != plan.Destination.Address
                    || target.ModelRevisionUid != plan.Destination.ModelRevisionUid || target.EntitySetUid != plan.EntitySetUid
                    || target.PublicationId != receipt.PublicationId || target.PublicationDigest != receipt.Digest
                    || value.ContentRetiredAt is not null || value.ContentRetiringAt is not null)
                    return;

                // Both timestamps survive a delayed registration or replay. Advancing the Store
                // is idempotent even when its write succeeded but the acknowledgement below did not.
                await ingestion.RecordPublicationAsync(plan, new(value.Uid, receipt.PublicationId, receipt.Digest,
                    value.CreatedAt, sealedAt), token);
                using var workspace = scopes.Push(caller);
                completed = await store.PutExactAsync(value.ScopeRef.Value, value with
                {
                    Generation = checked(value.Generation + 1),
                    ProducerPublicationPending = false
                }, completed.ETag, false, token);
            }
            if (history is not null) await history.MaintainAsync(completed.Value, token);
        }
        catch (Exception exception) when (exception is StoreException or ResourceConcurrencyException
            or AuthorizationDeniedException or ResourceScopeAccessDeniedException)
        {
            // The durable outcome is final. Recovery rechecks the admitted authority before retrying.
        }
    }

    internal static DateTimeOffset ResolveCompletedAt(DataSourceAcquisitionResource value, DateTimeOffset? completedAt)
    {
        var boundary = value.CreatedAt;
        if (value.PublicationSealedAt is { } sealedAt && sealedAt > boundary) boundary = sealedAt;
        return completedAt is { } finished && finished > boundary ? finished : boundary;
    }
}
