using System.Security.Cryptography;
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

public sealed partial class DataSourceDatasetAcquisitionService(
    IResourceStore store,
    ICurrentRequestContext current,
    IRequestContextScopeFactory scopes,
    IAuthorizationService authorization,
    DataSourceManagementService sources,
    DataSourceDatasetCompositionService compositions,
    IDataSourceAcquisitionFlowGateway flows,
    TimeProvider clock,
    IStoredArtifactRegistrar artifacts, IDataSourceHistoryMaintenance? history = null,
    IStoragePublicationGateway? recordPublications = null,
    IStructuredIngestion? structuredIngestion = null, IStorePublicationQuery? storeQueries = null)
{
    private readonly DataSourceExecutionContext execution = new(current, scopes);
    private readonly SemaphoreSlim admission = new(1, 1);
    public const int MaximumActiveDirectAcquisitions = 32;

    public async Task ValidateInvocationAsync(string runId, JsonElement input, CancellationToken cancellationToken)
    {
        var context = execution.RequireContext("data_source_context_required");
        if (!input.TryGetProperty("acquisitionId", out var id) || id.ValueKind != JsonValueKind.String
            || !input.TryGetProperty("operation", out var operation) || !input.TryGetProperty("parameters", out var parameters))
            throw Invalid("data_source_invocation_invalid", "An operation Flow requires an accepted acquisition identity.");
        var acquisition = await GetExecutionAsync(id.GetString()!, runId, cancellationToken);
        if (acquisition?.Dataset is null || Terminal(acquisition.State)
            || context.PrincipalId != acquisition.CreatedBy || !JsonElement.DeepEquals(parameters, acquisition.Parameters)
            || !JsonElement.DeepEquals(operation, JsonSerializer.SerializeToElement(acquisition.Dataset.Definition.Acquisition.Operation, JsonSerializerOptions.Web))
            || !JsonElement.DeepEquals(input, InvocationInput(acquisition)))
            throw Invalid("data_source_invocation_invalid", "The Flow input does not match the accepted acquisition.");
    }

    public async Task<DataSourceAcquisitionResource> GetExecutionAsync(string id, string runId, CancellationToken cancellationToken)
    {
        var context = execution.RequireContext("data_source_context_required");
        var records = await execution.InWorkspaceAsync(() => store.ListExactAsync<DataSourceAcquisitionResource>(
            ResourceScopeRef.Workspace(context.WorkspaceId), DataSourceResourceKinds.DataSourceAcquisition, 0, 1000, cancellationToken));
        var acquisition = records.SingleOrDefault(item => item.Value.Name == id)?.Value;
        if (acquisition is not null && acquisition.FlowRunId != runId)
        {
            var child = await flows.GetAsync(acquisition.WorkspaceId, runId, acquisition.TenantId, acquisition.CreatedBy, cancellationToken);
            var native = acquisition.Dataset?.OperationFlow;
            if (child?.RootFlowRunId != acquisition.FlowRunId || native is null
                || child.FlowName != native.Name || child.FlowNamespace != native.Namespace
                || child.DefinitionScope != native.ScopeRef || child.DefinitionHash != native.DefinitionHash)
                throw Invalid("data_source_invocation_invalid", "The operation does not belong to this accepted acquisition.");
        }
        if (acquisition?.Dataset is null || Terminal(acquisition.State) || context.PrincipalId != acquisition.CreatedBy
            || acquisition.LogicalScopeRef != execution.ConsumerScope || context.TenantId != acquisition.TenantId)
            throw Invalid("data_source_invocation_invalid", "The invocation does not identify an accepted acquisition in this context.");
        await ValidateExecutionAsync(acquisition, cancellationToken);
        return acquisition;
    }

    public Task<StoredResource<DataSourceAcquisitionResource>> StartAsync(DataSourceResource source, JsonElement callerParameters,
        string? correlationId, string? idempotencyKey, CancellationToken cancellationToken) =>
        StartAsync(source, callerParameters, correlationId, idempotencyKey, null, cancellationToken);

    public async Task<StoredResource<DataSourceAcquisitionResource>> StartAsync(DataSourceResource source,
        JsonElement callerParameters, string? correlationId, string? idempotencyKey,
        Agentstration.Flows.FlowRunParent? parent, CancellationToken cancellationToken, string? reviewedDigest = null)
    {
        await admission.WaitAsync(cancellationToken);
        try { return await StartCoreAsync(source, callerParameters, correlationId, idempotencyKey, parent, reviewedDigest, cancellationToken); }
        finally { admission.Release(); }
    }

    internal static string RequestDigest(DataSourceResource source, ResolvedDataSourceDataset dataset) =>
        Digest(JsonSerializer.SerializeToUtf8Bytes(new { source.Uid, source.Generation, dataset }, JsonSerializerOptions.Web));

    private async Task<StoredResource<DataSourceAcquisitionResource>> StartCoreAsync(DataSourceResource source,
        JsonElement callerParameters, string? correlationId, string? idempotencyKey,
        Agentstration.Flows.FlowRunParent? parent, string? reviewedDigest, CancellationToken cancellationToken)
    {
        var context = execution.RequireContext("data_source_context_required");
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsExecute, cancellationToken);
        if (callerParameters.ValueKind != JsonValueKind.Object || callerParameters.EnumerateObject().Any())
            throw Invalid("data_source_parameters_fixed", "Dataset acquisitions use saved parameters; callers cannot override them.");
        var records = await execution.InWorkspaceAsync(() => store.ListExactAsync<DataSourceAcquisitionResource>(
            ResourceScopeRef.Workspace(context.WorkspaceId), DataSourceResourceKinds.DataSourceAcquisition, 0, 10000, cancellationToken));
        if (records.Count >= 10000) throw Invalid("data_source_acquisition_capacity", "The acquisition inventory exceeds the bounded admission scan.");
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var prior = records.SingleOrDefault(item => item.Value.DataSourceUid == source.Uid && item.Value.IdempotencyKey == idempotencyKey);
            if (prior is not null)
            {
                if (prior.Value.DataSourceGeneration != source.Generation || prior.Value.Dataset is null || prior.Value.ParentFlow != parent
                    || reviewedDigest is not null && reviewedDigest != prior.Value.RequestHash
                    || prior.Value.CreatedBy != context.PrincipalId || !ExecutionOriginEvidence.SameInvocation(
                        prior.Value.VerifiedOrigin, DataSourceExecutionContext.AdmissionOrigin(context, prior.Value.FlowRunId))
                    || !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(prior.Value.Dataset.Definition), JsonSerializer.SerializeToElement(source.Definition.Dataset))) throw Invalid("data_source_acquisition_idempotency_conflict", "The idempotency key identifies another configuration.");
                if (prior.Value.ParentFlow is not null && !Terminal(prior.Value.State))
                    await EnsureStartedAsync(prior.Value, cancellationToken);
                return await SynchronizeAsync(prior, cancellationToken);
            }
        }
        var dataset = await compositions.ResolveAsync(source, execution.ConsumerScope, cancellationToken);
        if (!dataset.Definition.Retained && records.Count(item => item.Value.Dataset is { Definition.Retained: false }
            && !Terminal(item.Value.State)) >= MaximumActiveDirectAcquisitions)
            throw Invalid("data_source_direct_capacity", "The Workspace direct acquisition capacity has been reached.");
        var hash = RequestDigest(source, dataset);
        if (reviewedDigest is not null && reviewedDigest != hash)
            throw Invalid("data_source_acquisition_source_changed", "The reviewed acquisition composition changed before dispatch.");
        foreach (var prior in records.Where(item => dataset.Definition.Retained && item.Value.DataSourceUid == source.Uid))
            if (!Terminal((await SynchronizeAsync(prior, cancellationToken)).Value.State))
                throw Invalid("data_source_acquisition_already_running", "An acquisition is already active for this dataset.");
        var id = string.IsNullOrWhiteSpace(idempotencyKey) ? $"acquisition-{Guid.NewGuid():N}"
            : $"acquisition-{Digest(System.Text.Encoding.UTF8.GetBytes($"{context.WorkspaceId}:{source.Uid}:{idempotencyKey}"))[..32]}";
        var runId = $"flowrun-dataset-{id[12..]}";
        var resource = new DataSourceAcquisitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceAcquisition,
            Metadata = new() { Name = id, Namespace = source.Namespace },
            ScopeRef = ResourceScopeRef.Workspace(context.WorkspaceId),
            Generation = 1,
            DataSourceScopeRef = source.ScopeRef!.Value,
            DataSourceUid = source.Uid,
            DataSourceName = source.Name,
            DataSourceNamespace = source.Namespace,
            DataSourceGeneration = source.Generation,
            Dataset = dataset,
            VerifiedOrigin = DataSourceExecutionContext.AdmissionOrigin(context, runId),
            FlowRunId = runId,
            State = DataSourceAcquisitionState.Pending,
            CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? id : correlationId,
            IdempotencyKey = idempotencyKey,
            RequestHash = hash,
            Parameters = dataset.Definition.Acquisition.Parameters.Clone(),
            CreatedBy = context.PrincipalId,
            TenantId = context.TenantId,
            WorkspaceId = context.WorkspaceId,
            LogicalScopeRef = execution.ConsumerScope,
            ParentFlow = parent,
            CreatedAt = clock.GetUtcNow()
        };
        var stored = await execution.InWorkspaceAsync(() => store.PutExactAsync(resource.ScopeRef.Value, resource, null, true, cancellationToken));
        await EnsureStartedAsync(stored.Value, cancellationToken);
        return stored;
    }

    public async Task EnsureStartedAsync(DataSourceAcquisitionResource acquisition, CancellationToken cancellationToken)
    {
        await ValidateExecutionAsync(acquisition, cancellationToken);
        var existing = await flows.GetAsync(acquisition.WorkspaceId, acquisition.FlowRunId, acquisition.TenantId,
            acquisition.CreatedBy, cancellationToken);
        if (existing is not null && (acquisition.ParentFlow is null || existing.State != DataSourceAcquisitionState.Pending)) return;
        var input = InvocationInput(acquisition);
        _ = await flows.StartAsync(new(acquisition.FlowRunId, acquisition.Dataset!.Flow, input,
            acquisition.CreatedBy.ToString("D"), acquisition.CorrelationId, acquisition.Name,
            acquisition.TenantId, acquisition.WorkspaceId, acquisition.CreatedBy)
        {
            VerifiedOrigin = acquisition.VerifiedOrigin,
            LogicalScopeRef = acquisition.LogicalScopeRef,
            Parent = acquisition.ParentFlow,
            CompositionDefinitionUseScopes = acquisition.Dataset!.Composition is not null
                ? new Dictionary<string, ResourceScopeRef> { ["acquisition"] = acquisition.Dataset.OperationFlow!.DefinitionUseScopeRef ?? acquisition.Dataset.Operation.ScopeRef!.Value }
                : new Dictionary<string, ResourceScopeRef>(),
            TransientPayloads = !acquisition.Dataset!.Definition.Retained,
            Compositions = acquisition.Dataset.Composition?.Receipt?.Bindings
            ?? new Dictionary<string, IReadOnlyList<Agentstration.Flows.FlowCompositionCall>>()
        }, cancellationToken);
    }

    public async Task ValidateExecutionAsync(DataSourceAcquisitionResource acquisition, CancellationToken cancellationToken)
    {
        var context = execution.RequireContext("data_source_context_required");
        if (context.WorkspaceId != acquisition.WorkspaceId || context.TenantId != acquisition.TenantId)
            throw Invalid("data_source_acquisition_not_found", "The acquisition is outside the execution Workspace.");
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsExecute, cancellationToken);
        var source = await sources.ResolveForUseAsync(acquisition.DataSourceNamespace, acquisition.DataSourceName,
            acquisition.DataSourceScopeRef, execution.ConsumerScope, cancellationToken);
        if (source.Value.Uid != acquisition.DataSourceUid || !source.Value.Definition.Enabled)
            throw Invalid("data_source_unavailable", "The original dataset is disabled or replaced.");
        // Revalidate the accepted dependency pins, rather than substituting an edited dataset definition.
        _ = await compositions.ResolveAsync(source.Value with
        {
            Definition = source.Value.Definition with
            { Dataset = acquisition.Dataset!.Definition }
        }, execution.ConsumerScope, cancellationToken, acquisition.Dataset);
    }

    public async Task<StoredResource<DataSourceAcquisitionResource>> SynchronizeAsync(
        StoredResource<DataSourceAcquisitionResource> stored, CancellationToken cancellationToken)
    {
        if (stored.Value.Dataset?.DurablePublication == true)
        {
            var observed = await ObserveCoreAsync(stored, true, cancellationToken);
            if (observed.Value.State == stored.Value.State) return stored;
            var observedValue = observed.Value with
            {
                Generation = checked(stored.Value.Generation + 1),
                ProducerPublicationPending = observed.Value.State == DataSourceAcquisitionState.Succeeded
                    && stored.Value.Dataset.StructuredIngestion?.ProducerRevision is not null,
                CompletedAt = Terminal(observed.Value.State)
                    ? stored.Value.CompletedAt ?? DataSourceFlowOutcomeService.ResolveCompletedAt(stored.Value, observed.Value.CompletedAt) : null,
                Progress = observed.Value.Progress is { } progress
                    ? progress with { State = observed.Value.State.ToString(), ErrorCode = observed.Value.ErrorCode } : null,
                Status = new()
                {
                    ProvisioningState = observed.Value.State == DataSourceAcquisitionState.Succeeded ? ProvisioningState.Succeeded
                        : Terminal(observed.Value.State) ? ProvisioningState.Failed : ProvisioningState.Accepted
                }
            };
            try { return await execution.InWorkspaceAsync(() => store.PutExactAsync(observedValue.ScopeRef!.Value, observedValue, stored.ETag, false, cancellationToken)); }
            catch (ResourceConcurrencyException) { return stored; }
        }
        if (Terminal(stored.Value.State))
        {
            if (stored.Value.State == DataSourceAcquisitionState.Succeeded && stored.Value.Manifest is null
                && execution.RequireContext("data_source_context_required").PrincipalId == stored.Value.CreatedBy)
            {
                try { return await ReconcileArtifactAsync(stored, cancellationToken); }
                // Catalogue repair must not make a successful history unreadable or prevent
                // an explicit new acquisition when older Storage content is unavailable.
                catch (Exception exception) when (exception is AuthorizationDeniedException
                    or DataSourceAcquisitionException or DataSourceValidationException
                    or ArtifactValidationException or Agentstration.Storage.StorageException
                    or ResourceConcurrencyException)
                { return stored; }
            }
            return stored;
        }
        var acquisition = stored.Value;
        if (execution.RequireContext("data_source_context_required").PrincipalId != acquisition.CreatedBy) return stored;
        var run = await flows.GetAsync(acquisition.WorkspaceId, acquisition.FlowRunId,
            acquisition.TenantId, acquisition.CreatedBy, cancellationToken);
        if (run is null) return stored;
        var state = run.TransientPayloadsAvailable ? run.State : DataSourceAcquisitionState.Failed;
        DataContractFailure? contractFailure = null;
        var code = run.TransientPayloadsAvailable ? run.ErrorCode : "data_source_direct_content_unavailable";
        StorageObject? result = null;
        DataSourceAcquisitionManifest? manifest = acquisition.Manifest;
        DirectDataSourceResult? directResult = acquisition.DirectResult;
        var publication = acquisition.Publication;
        var recordContract = acquisition.RecordContract;
        var expandedArtifacts = acquisition.ExpandedArtifacts;
        if (state == DataSourceAcquisitionState.Succeeded)
        {
            try
            {
                await ValidateExecutionAsync(acquisition, cancellationToken);
                if (run.Output is not { } output) throw Invalid("data_source_output_missing", "The operation returned no content.");
                var expanded = acquisition.Dataset!.Composition is null ? null : ExpandedOutput(output);
                expandedArtifacts = expanded?.Artifacts;
                JsonRecordProjection? recordProjection;
                try { recordProjection = expanded?.Records ?? (acquisition.Dataset.Composition is null ? null : JsonRecordProjection.Parse(output)); }
                catch (ArgumentException) { throw Invalid("data_source_record_projection_invalid", "The JSON record result or contract is invalid."); }
                if (recordProjection is not null)
                {
                    if (expanded is null) output = recordProjection.Value;
                    recordContract = recordProjection.RecordContract;
                }
                if (output.ValueKind == JsonValueKind.Undefined || JsonSerializer.SerializeToUtf8Bytes(output).Length > compositions.MaximumValueBytes)
                    throw Invalid("data_source_output_too_large", "The transformed output exceeds the bounded JSON payload limit.");
                if (acquisition.Dataset!.OutputSchemaSnapshot is not null)
                    DataContracts.Validate(DataSourceDatasetCompositionService.Contract(acquisition.Dataset, acquisition.Name), output,
                        "acquisition-output", acquisition.FlowRunId);
                else DataSourceDatasetCompositionService.ValidateOutput(acquisition.Dataset.OutputSchema, output, compositions.MaximumValueBytes);
                if (recordProjection is null)
                {
                    try
                    {
                        var contract = DataSourceDatasetCompositionService.Contract(acquisition.Dataset,
                            $"datasource:{acquisition.DataSourceName}/acquisition:{acquisition.Name}/output");
                        recordProjection = acquisition.Dataset.Definition.Retained
                            ? JsonRecordProjection.Normalize(output, contract) : DirectDataSourceRecords.Normalize(output, contract);
                    }
                    catch (ArgumentException) { throw Invalid("data_source_record_projection_invalid", "JSON storage requires objects; use json.explode for an array of records."); }
                }
                recordContract = recordProjection.RecordContract;
                output = recordProjection.Value;
                var bytes = StorageRecordSets.Encode(output.EnumerateArray().ToArray());
                if (bytes.Length > compositions.MaximumValueBytes)
                    throw Invalid("data_source_output_too_large", "The normalized output exceeds the bounded JSON payload limit.");
                if (!acquisition.Dataset.Definition.Retained)
                {
                    directResult = new(bytes.Length, Digest(bytes), clock.GetUtcNow().AddMinutes(5), acquisition.IdempotencyKey ?? acquisition.Name);
                }
                else
                {
                    var target = DataSourceDatasetCompositionService.Target(acquisition, execution.ConsumerScope);
                    if (bytes.Length > target.Policy.MaximumWriteBytes)
                        throw Invalid("data_source_output_too_large", "The operation output exceeds the dataset limit.");
                    var digest = Digest(bytes);
                    if (acquisition.WriteNotAfter is null)
                    {
                        var writing = acquisition with { Generation = checked(acquisition.Generation + 1), WriteNotAfter = clock.GetUtcNow().Add(compositions.PublicationWriteTimeout) };
                        try
                        {
                            stored = await execution.InWorkspaceAsync(() => store.PutExactAsync(writing.ScopeRef!.Value, writing, stored.ETag, false, cancellationToken));
                            acquisition = stored.Value;
                        }
                        catch (ResourceConcurrencyException)
                        {
                            var latest = await execution.InWorkspaceAsync(() => store.GetExactAsync<DataSourceAcquisitionResource>(
                                new(acquisition.ScopeRef!.Value, acquisition.Namespace, acquisition.Kind, acquisition.Name), cancellationToken));
                            return await SynchronizeAsync(latest ?? stored, cancellationToken);
                        }
                    }
                    if (recordPublications is null) throw Invalid("data_source_record_storage_unavailable", "JSON record publication is unavailable.");
                    if (publication is null)
                    {
                        if (acquisition.WriteNotAfter <= clock.GetUtcNow())
                            throw Invalid("data_source_write_outcome_unknown", "The publication deadline expired without a confirmed record set.");
                        publication = await recordPublications.PrepareRecordsAsync(target, acquisition.Name, output.EnumerateArray().ToArray(), cancellationToken, acquisition.WriteNotAfter);
                        // Persist immutable membership before sealing. A retry never reruns acquisition or changes its publication identity.
                        var prepared = acquisition with { Generation = checked(acquisition.Generation + 1), Publication = publication, RecordContract = recordContract, ExpandedArtifacts = expandedArtifacts };
                        stored = await execution.InWorkspaceAsync(() => store.PutExactAsync(prepared.ScopeRef!.Value, prepared, stored.ETag, false, cancellationToken));
                        acquisition = stored.Value;
                    }
                    if (publication.Length != bytes.Length || publication.Sha256 != digest)
                        throw Invalid("data_source_publication_conflict", "The prepared record publication differs from the accepted output.");
                    await recordPublications.SealAsync(publication, cancellationToken);
                    result = new(publication.Key, publication.Version, publication.Length, publication.Sha256, string.Empty);
                    manifest = await RegisterPublicationArtifactsAsync(acquisition with { ExpandedArtifacts = expandedArtifacts }, publication, recordContract, null, cancellationToken);
                }
            }
            catch (Agentstration.Storage.StorageException exception) when (exception.StatusCode is 503 or 504 || exception.Code == "storage_publication_unavailable")
            {
                // Keep the Flow and immutable publication evidence available for reconciliation.
                return stored;
            }
            catch (ResourceConcurrencyException)
            {
                return await execution.InWorkspaceAsync(() => store.GetExactAsync<DataSourceAcquisitionResource>(
                    new(acquisition.ScopeRef!.Value, acquisition.Namespace, acquisition.Kind, acquisition.Name), cancellationToken)) ?? stored;
            }
            catch (Exception exception) when (exception is ArtifactValidationException or DataSourceValidationException or DataSourceAcquisitionException or DataContractException
                or Agentstration.Storage.StorageException or Agentstration.ConnectedServices.ConnectedServiceOperationDiscoveryException
                or Agentstration.ConnectedServices.Contracts.ConnectedServiceExportInspectionException
                or Agentstration.ConnectedServices.ConnectedServiceOperationTypeValidationException
                or Agentstration.ConnectedServices.ConnectedServiceOperationTypeRevisionException)
            {
                state = DataSourceAcquisitionState.Failed;
                contractFailure = (exception as DataContractException)?.Failure;
                result = null;
                code = exception switch
                {
                    DataContractException invalid => invalid.Code,
                    ArtifactValidationException invalid => invalid.Code,
                    DataSourceValidationException invalid => invalid.Code,
                    DataSourceAcquisitionException invalid => invalid.Code,
                    Agentstration.Storage.StorageException unavailable => unavailable.Code,
                    Agentstration.ConnectedServices.ConnectedServiceOperationDiscoveryException unavailable => unavailable.Code,
                    _ => "data_source_publication_refused"
                };
            }
        }
        if (state == acquisition.State && !Terminal(state)) return stored;
        var updated = acquisition with
        {
            Generation = checked(acquisition.Generation + 1),
            State = state,
            Content = result,
            Publication = state == DataSourceAcquisitionState.Succeeded ? publication : null,
            RecordContract = state == DataSourceAcquisitionState.Succeeded ? recordContract : null,
            ExpandedArtifacts = state == DataSourceAcquisitionState.Succeeded ? expandedArtifacts : null,
            DirectResult = state == DataSourceAcquisitionState.Succeeded ? directResult : null,
            Manifest = state == DataSourceAcquisitionState.Succeeded ? manifest : null,
            CompletedAt = Terminal(state) ? clock.GetUtcNow() : null,
            ErrorCode = code,
            ContractFailure = contractFailure,
            ErrorMessage = code is null ? null : "The operation or dataset publication could not complete.",
            Status = new()
            {
                ProvisioningState = state == DataSourceAcquisitionState.Succeeded ? ProvisioningState.Succeeded
                : Terminal(state) ? ProvisioningState.Failed : ProvisioningState.Accepted
            }
        };
        try
        {
            var resultStored = await execution.InWorkspaceAsync(() => store.PutExactAsync(updated.ScopeRef!.Value, updated, stored.ETag, false, cancellationToken));
            if (state == DataSourceAcquisitionState.Succeeded && history is not null && resultStored.Value.VerifiedOrigin is { IsValid: true })
            {
                using var callerScope = DataSourceExecutionContext.Resume(scopes, resultStored.Value, out _);
                await history.MaintainAsync(resultStored.Value, cancellationToken);
            }
            return resultStored;
        }
        catch (ResourceConcurrencyException)
        {
            return await execution.InWorkspaceAsync(() => store.GetExactAsync<DataSourceAcquisitionResource>(
                new(updated.ScopeRef!.Value, updated.Namespace, updated.Kind, updated.Name), cancellationToken)) ?? stored;
        }
    }

    public async Task AcquireProjectionLeaseAsync(DataSourceAcquisitionResource acquisition, string requestId, CancellationToken cancellationToken)
    {
        await ValidateExecutionAsync(acquisition, cancellationToken);
        await ChangeProjectionLeaseAsync(acquisition, requestId, false, cancellationToken);
    }
    public Task ReleaseProjectionLeaseAsync(DataSourceAcquisitionResource acquisition, string requestId, CancellationToken cancellationToken) =>
        ChangeProjectionLeaseAsync(acquisition, requestId, true, cancellationToken);
    private async Task ChangeProjectionLeaseAsync(DataSourceAcquisitionResource acquisition, string requestId, bool release, CancellationToken ct)
    {
        if (requestId.Length is < 1 or > 256) throw Invalid("data_source_lease_invalid", "A bounded projection identity is required.");
        var context = execution.RequireContext("data_source_context_required");
        if (context.WorkspaceId != acquisition.WorkspaceId || context.TenantId != acquisition.TenantId)
            throw Invalid("data_source_acquisition_not_found", "The acquisition is outside this Workspace.");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var stored = await execution.InWorkspaceAsync(() => store.GetExactAsync<DataSourceAcquisitionResource>(
                new(acquisition.ScopeRef!.Value, acquisition.Namespace, acquisition.Kind, acquisition.Name), ct))
                ?? throw Invalid("data_source_acquisition_not_found", "The acquisition is unavailable.");
            if (stored.Value.Uid != acquisition.Uid || !release && (stored.Value.ContentRetiredAt is not null || stored.Value.ContentRetiringAt is not null))
                throw Invalid("data_source_content_unavailable", "The acquired content is retiring or unavailable.");
            var leases = stored.Value.ProjectionLeases.Where(pair => pair.Value > clock.GetUtcNow()).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            if (release) leases.Remove(requestId);
            else
            {
                if (!leases.ContainsKey(requestId) && leases.Count >= 32) throw Invalid("data_source_lease_capacity", "The projection input lease capacity has been reached.");
                leases[requestId] = clock.GetUtcNow().AddMinutes(15);
            }
            try
            {
                _ = await execution.InWorkspaceAsync(() => store.PutExactAsync(stored.Value.ScopeRef!.Value, stored.Value with
                { Generation = checked(stored.Value.Generation + 1), ProjectionLeases = leases }, stored.ETag, false, ct));
                return;
            }
            catch (ResourceConcurrencyException) when (attempt < 2) { }
        }
    }

    public async Task<JsonElement> ReadDirectAsync(DataSourceAcquisitionResource acquisition, string requestId, CancellationToken cancellationToken)
    {
        var context = execution.RequireContext("data_source_context_required");
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsRead, cancellationToken);
        if (acquisition.WorkspaceId != context.WorkspaceId || acquisition.TenantId != context.TenantId || acquisition.CreatedBy != context.PrincipalId
            || acquisition.LogicalScopeRef != execution.ConsumerScope || acquisition.State != DataSourceAcquisitionState.Succeeded
            || acquisition.Dataset?.Definition.Retained == true || acquisition.Dataset?.Definition.Lifecycle?.AllowDirect != true
            || acquisition.DirectResult is not { } receipt || receipt.RequestId != requestId || receipt.ExpiresAt <= clock.GetUtcNow())
            throw Invalid("data_source_direct_content_unavailable", "The direct result is unavailable outside its accepted projection handoff.");
        await ValidateExecutionAsync(acquisition, cancellationToken);
        var run = await flows.GetAsync(acquisition.WorkspaceId, acquisition.FlowRunId, acquisition.TenantId, acquisition.CreatedBy, cancellationToken);
        if (run?.Output is not { } output || run.State != DataSourceAcquisitionState.Succeeded)
            throw Invalid("data_source_direct_content_unavailable", "The ephemeral execution payload is no longer available.");
        var projection = (acquisition.Dataset.Composition is null ? null : ExpandedOutput(output)?.Records ?? JsonRecordProjection.Parse(output))
            ?? DirectDataSourceRecords.Normalize(output,
                DataSourceDatasetCompositionService.Contract(acquisition.Dataset, acquisition.Name));
        var bytes = StorageRecordSets.Encode(projection.Value.EnumerateArray().ToArray());
        if (bytes.Length != receipt.Length || !SameDigest(Digest(bytes), receipt.Sha256))
            throw Invalid("data_source_direct_content_unavailable", "The direct content no longer matches its accepted receipt.");
        using var decoded = JsonDocument.Parse(bytes);
        return decoded.RootElement.Clone();
    }

    public async Task<StorageObjectContent> ReadAsync(DataSourceAcquisitionResource acquisition, long offset,
        int maximumBytes, CancellationToken cancellationToken)
    {
        var context = execution.RequireContext("data_source_context_required");
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsRead, cancellationToken);
        var source = await sources.ResolveForUseAsync(acquisition.DataSourceNamespace, acquisition.DataSourceName,
            acquisition.DataSourceScopeRef, execution.ConsumerScope, cancellationToken);
        if (source.Value.Uid != acquisition.DataSourceUid || acquisition.WorkspaceId != context.WorkspaceId
            || acquisition.TenantId != context.TenantId || !source.Value.Definition.Enabled)
            throw Invalid("data_source_content_unavailable", "The dataset content is unavailable.");
        if (acquisition.ContentRetiredAt is not null || acquisition.Content is not { } item || acquisition.State != DataSourceAcquisitionState.Succeeded)
            throw Invalid("data_source_content_unavailable", "The acquisition has no published content.");
        if (recordPublications is null || acquisition.Publication is not { } publication
            || publication.Records?.DocumentPublication is not null || acquisition.RecordContract is null
            || publication.Key != item.Key || publication.Version != item.Version
            || publication.Length != item.Length || publication.Sha256 != item.Sha256)
            throw ContentVersionUnavailable();
        if (publication.Store is null)
        {
            var target = DataSourceDatasetCompositionService.Target(acquisition, execution.ConsumerScope);
            if (publication.Records is null || publication.Target.Storage != target.Storage || publication.Target.DocumentCollection is not null)
                throw ContentVersionUnavailable();
        }
        if (offset < 0 || offset > publication.Length || maximumBytes < 1 || publication.Target.Policy.MaximumReadBytes < 1)
            throw Invalid("data_source_content_range_invalid", "The acquired content read exceeds its bounds.");
        var bytes = await recordPublications.ReadAsync(publication, offset,
            Math.Min(maximumBytes, publication.Target.Policy.MaximumReadBytes), cancellationToken);
        return new(item, offset, Convert.ToBase64String(bytes.Span), offset + bytes.Length == item.Length);
    }

    public async Task<StoredResource<DataSourceAcquisitionResource>> ReconcileArtifactAsync(
        StoredResource<DataSourceAcquisitionResource> stored, CancellationToken cancellationToken)
    {
        var acquisition = stored.Value;
        if (acquisition.State != DataSourceAcquisitionState.Succeeded || acquisition.Manifest is not null
            || acquisition.Dataset is null || acquisition.Content is not { Sha256: not null }) return stored;
        if (execution.RequireContext("data_source_context_required").PrincipalId != acquisition.CreatedBy)
            throw Invalid("data_source_access_denied", "Artifact reconciliation requires the original acquisition caller.");
        _ = await ReadAsync(acquisition, 0, 1, cancellationToken);
        var manifest = await RegisterPublicationArtifactsAsync(acquisition, acquisition.Publication!, acquisition.RecordContract!,
            acquisition.Dataset.DurablePublication ? "publication-register" : null, cancellationToken);
        var updated = acquisition with { Generation = checked(acquisition.Generation + 1), Manifest = manifest };
        return await execution.InWorkspaceAsync(() => store.PutExactAsync(updated.ScopeRef!.Value, updated, stored.ETag, false, cancellationToken));
    }

    private static DataSourceAcquisitionException ContentVersionUnavailable() =>
        Invalid("data_source_content_version_unavailable", "The exact historical content version is unavailable.");

    private static bool SameDigest(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string Digest(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    private static JsonElement InvocationInput(DataSourceAcquisitionResource acquisition) => JsonSerializer.SerializeToElement(new
    {
        acquisitionId = acquisition.Name,
        operation = acquisition.Dataset!.Definition.Acquisition.Operation,
        parameters = acquisition.Parameters,
        caller = new DataSourceAcquisitionCaller(acquisition.CreatedBy, acquisition.TenantId, acquisition.WorkspaceId)
    }, JsonSerializerOptions.Web);
    private static bool Terminal(DataSourceAcquisitionState state) => state is DataSourceAcquisitionState.Succeeded
        or DataSourceAcquisitionState.Failed or DataSourceAcquisitionState.Cancelled or DataSourceAcquisitionState.TimedOut;
    private static DataSourceAcquisitionException Invalid(string code, string message) => new(code, message);
}
