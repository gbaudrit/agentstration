using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Security.Contracts;

namespace Agentstration.DataSources;

public sealed class DataSourceAcquisitionException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    internal static DataSourceAcquisitionException ForSample(string code) =>
        new(code, "The authorized authoring sample is unavailable or exceeds its bounds.");
}

public sealed record DataSourceFlowRunRequest(
    string RunId,
    ResolvedDataSourceFlowBinding Flow,
    JsonElement Input,
    string CallerId,
    string CorrelationId,
    string? IdempotencyKey,
    Guid TenantId,
    Guid WorkspaceId,
    Guid PrincipalId)
{
    [System.Text.Json.Serialization.JsonIgnore] public ExecutionOriginEvidence? VerifiedOrigin { get; init; }
    public IReadOnlyDictionary<string, ResourceScopeRef> CompositionDefinitionUseScopes { get; init; } = new Dictionary<string, ResourceScopeRef>();
    public bool TransientPayloads { get; init; }
    public FlowRunParent? Parent { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<FlowCompositionCall>> Compositions { get; init; } = new Dictionary<string, IReadOnlyList<FlowCompositionCall>>();
    public ResourceScopeRef? LogicalScopeRef { get; init; }
}

public sealed record DataSourceFlowRunSnapshot(
    string RunId,
    DataSourceAcquisitionState State,
    JsonElement? Output,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset? CompletedAt)
{
    public Agentstration.Schemas.DataContractFailure? ContractFailure { get; init; }
    public bool TransientPayloadsAvailable { get; init; } = true;
    public DataSourceAcquisitionProgress? Progress { get; init; }
    public JsonElement? ProcessingOutput { get; init; }
    public string? RootFlowRunId { get; init; }
    public string? FlowName { get; init; }
    public ResourceNamespace? FlowNamespace { get; init; }
    public ResourceScopeRef? DefinitionScope { get; init; }
    public string? DefinitionHash { get; init; }
}

public interface IDataSourceAcquisitionCompositionResolver
{
    Task<ResolvedDataSourceFlowBinding> ResolveOperationAsync(ResourceScopeRef consumerScope,
        Agentstration.ConnectedServices.Contracts.ConnectedServiceDiscoveryFlowReference flow,
        CancellationToken cancellationToken) => throw new DataSourceAcquisitionException(
            "data_source_operation_adapter_unavailable", "The operation execution adapter is unavailable.");

    Task<ResolvedDataSourceFlowBinding> ResolveFlowAsync(
        ResourceScopeRef ownerScope,
        ResourceNamespace ownerNamespace,
        DataSourceProfileProperties definition,
        CancellationToken cancellationToken);

    Task<ResolvedDataSourceProfileDependencies> ResolveDependenciesAsync(
        ResourceScopeRef ownerScope,
        ResourceNamespace ownerNamespace,
        DataSourceProfileProperties definition,
        CancellationToken cancellationToken);

    Task ValidatePinnedAsync(
        ResourceScopeRef ownerScope,
        ResolvedDataSourceProfile profile,
        CancellationToken cancellationToken);

    Task<ResolvedDataSourceDiscoveryComposition> ResolveDiscoveryAsync(
        ResourceScopeRef ownerScope,
        ResourceNamespace ownerNamespace,
        ResolvedDataSourceProfile profile,
        CancellationToken cancellationToken);
}

public interface IDataSourceAcquisitionFlowGateway
{
    Task<DataSourceFlowRunSnapshot> StartAsync(DataSourceFlowRunRequest request, CancellationToken cancellationToken);
    Task<DataSourceFlowRunSnapshot?> GetAsync(Guid workspaceId, string runId, Guid tenantId, Guid principalId, CancellationToken cancellationToken);
    Task<DataSourceFlowRunSnapshot?> ObserveAsync(Guid workspaceId, string runId, Guid tenantId, Guid principalId, CancellationToken cancellationToken) =>
        GetAsync(workspaceId, runId, tenantId, principalId, cancellationToken);
    Task<DataSourceFlowRunSnapshot> CancelAsync(Guid workspaceId, string runId, Guid tenantId, Guid principalId, CancellationToken cancellationToken);
    Task ResumePublicationAsync(Guid workspaceId, string runId, Guid tenantId, Guid principalId, CancellationToken cancellationToken) =>
        Task.FromException(new DataSourceAcquisitionException("data_source_publication_resume_unavailable", "Publication recovery is unavailable."));
}

public interface IDataSourceArtifactReferenceValidator
{
    Task ValidateAsync(Guid workspaceId, IReadOnlyList<DataSourceAcquisitionArtifact> artifacts, CancellationToken cancellationToken);
}

public sealed class DataSourceAcquisitionService(
    IResourceStore store,
    IResourceScopeOperations scopeOperations,
    ICurrentRequestContext requestContext,
    IRequestContextScopeFactory requestScopes,
    IAuthorizationService authorization,
    ISecurityAuditWriter audit,
    DataSourceManagementService sources,
    DataSourceProfileService profiles,
    DataSourceAcquisitionTargetService targets,
    IDataSourceAcquisitionCompositionResolver compositions,
    IDataSourceAcquisitionFlowGateway flowRuns,
    IDataSourceArtifactReferenceValidator artifacts,
    TimeProvider timeProvider,
    DataSourceDatasetAcquisitionService? datasets = null, DataSourceFlowOutcomeService? outcomes = null)
{
    private readonly DataSourceExecutionContext execution = new(requestContext, requestScopes);
    private readonly ConcurrentDictionary<(Guid WorkspaceId, Guid SourceUid), SemaphoreSlim> startGates = new();

    public const int MaximumManifestArtifacts = 100;
    public const int MaximumParametersBytes = 64 * 1024;
    public const int MaximumIdempotencyKeyLength = 200;

    public Task<StoredResource<DataSourceAcquisitionResource>> StartAsync(
        ResourceNamespace sourceNamespace, string sourceName, ResourceScopeRef? sourceScope,
        JsonElement parameters, string? correlationId, string? idempotencyKey, CancellationToken cancellationToken) =>
        StartAsync(sourceNamespace, sourceName, sourceScope, parameters, correlationId, idempotencyKey, null, cancellationToken);

    public Task<StoredResource<DataSourceAcquisitionResource>> StartAsync(
        ResourceNamespace sourceNamespace,
        string sourceName,
        ResourceScopeRef? sourceScope,
        JsonElement parameters,
        string? correlationId,
        string? idempotencyKey,
        string? targetName,
        CancellationToken cancellationToken) =>
        StartAsync(sourceNamespace, sourceName, sourceScope, parameters, correlationId, idempotencyKey, targetName, null, cancellationToken);

    public Task<StoredResource<DataSourceAcquisitionResource>> StartAsync(ResourceNamespace sourceNamespace, string sourceName,
        ResourceScopeRef? sourceScope, JsonElement parameters, string? correlationId, string? idempotencyKey,
        string? targetName, FlowRunParent? parent, CancellationToken cancellationToken) =>
        StartCoreAsync(sourceNamespace, sourceName, sourceScope, parameters, correlationId, idempotencyKey,
            targetName, null, parent, null, cancellationToken);

    internal Task<StoredResource<DataSourceAcquisitionResource>> StartContextAcquisitionAsync(
        DataSourceResource source, Guid preparationId, CancellationToken ct)
    {
        var key = ContextAcquisitionKey(preparationId);
        return StartCoreAsync(source.Namespace, source.Name, source.ScopeRef, JsonSerializer.SerializeToElement(new { }),
            key, key, null, null, null, source, ct);
    }

    internal static string ContextAcquisitionKey(Guid preparationId) => $"context-{preparationId:N}";

    public Task<StoredResource<DataSourceAcquisitionResource>> StartKnowledgeToolAcquisitionAsync(
        DataSourceResource source, string idempotencyKey, string correlationId, CancellationToken ct, string? reviewedDigest = null) =>
        StartCoreAsync(source.Namespace, source.Name, source.ScopeRef, JsonSerializer.SerializeToElement(new { }),
            correlationId, idempotencyKey, null, null, null, source, ct, reviewedDigest);

    public async Task<StoredResource<DataSourceAcquisitionResource>> StartFromSuccessfulAcquisitionAsync(
        ResourceNamespace templateNamespace,
        string templateId,
        string? correlationId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var context = RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsExecute, cancellationToken);
        var template = (await GetAsync(templateNamespace, templateId, cancellationToken)).Value;
        if (template.State != DataSourceAcquisitionState.Succeeded)
            throw Error("data_source_acquisition_template_not_successful", "Only a successful acquisition can be used as a template.");
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw Error("data_source_acquisition_idempotency_key_required", "Replaying an acquisition requires an idempotency key.");

        return await StartCoreAsync(template.DataSourceNamespace, template.DataSourceName, template.DataSourceScopeRef,
            template.Parameters, correlationId, idempotencyKey, template.Target?.Name, template, null, null, cancellationToken);
    }

    private async Task<StoredResource<DataSourceAcquisitionResource>> StartCoreAsync(
        ResourceNamespace sourceNamespace,
        string sourceName,
        ResourceScopeRef? sourceScope,
        JsonElement parameters,
        string? correlationId,
        string? idempotencyKey,
        string? targetName,
        DataSourceAcquisitionResource? template,
        FlowRunParent? parent, DataSourceResource? expectedSource, CancellationToken cancellationToken, string? reviewedDigest = null)
    {
        var context = RequireContext();
        var logicalScope = execution.ConsumerScope;
        ValidateRequest(parameters, idempotencyKey);
        var executionScope = ResourceScopeRef.Workspace(context.WorkspaceId);
        var source = await sources.ResolveForUseAsync(sourceNamespace, sourceName, sourceScope,
            execution.ConsumerScope, cancellationToken);
        var sourceOwnerScope = source.Value.ScopeRef
            ?? throw Error("data_source_scope_required", "The Data Source has no ownership scope.");
        execution.EnsureVisible(sourceOwnerScope);
        if (expectedSource is not null && (source.Value.Uid != expectedSource.Uid || source.Value.Generation != expectedSource.Generation))
            throw Error("data_source_acquisition_source_changed", "The selected source revision changed before acquisition.");
        if (template is not null && source.Value.Uid != template.DataSourceUid)
            throw Error("data_source_acquisition_template_source_changed", "The original Data Source was replaced.");
        var gate = startGates.GetOrAdd((context.WorkspaceId, source.Value.Uid), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!source.Value.Definition.Enabled)
                throw Error("data_source_disabled", $"Data Source '{source.Value.Address}' is disabled.");
            if (source.Value.Definition.Dataset is not null)
            {
                if (targetName is not null) throw Error("data_source_parameters_fixed", "Dataset acquisitions do not accept legacy targets.");
                if (template is not null && template.DataSourceGeneration != source.Value.Generation)
                    throw Error("data_source_acquisition_template_source_changed", "The fixed dataset composition has changed.");
                var datasetResult = await (datasets ?? throw Error("data_source_dataset_unavailable", "Dataset acquisition is unavailable."))
                    .StartAsync(source.Value, template is null ? parameters : JsonSerializer.SerializeToElement(new { }),
                        correlationId, idempotencyKey, parent, cancellationToken, reviewedDigest);
                await AuditAsync(SecurityAuditActions.DataSourceAcquisitionStarted, datasetResult.Value.Name, context, cancellationToken);
                return datasetResult;
            }
            var profileUid = source.Value.ProfileUid
                ?? throw Error("data_source_profile_pin_missing",
                    $"Data Source '{source.Value.Address}' does not pin an exact Data Source Profile identity.");
            var profile = await profiles.ResolveActiveAsync(sourceOwnerScope, source.Value.Namespace,
                source.Value.Definition.Profile!, profileUid, cancellationToken);
            if (reviewedDigest is not null && reviewedDigest != DataSourceManagementService.AcquisitionProfileDigest(source.Value, profile))
                throw Error("data_source_acquisition_source_changed", "The reviewed acquisition profile changed before dispatch.");
            var configurationIssues = DataSourceProfileService.ValidateConfiguration(
                profile.Definition.ConfigurationSchema, source.Value.Definition.Configuration);
            if (configurationIssues.Count != 0)
                throw Error("data_source_configuration_invalid", string.Join(' ', configurationIssues));

            DataSourceAcquisitionTargetResource? target = null;
            if (profile.Definition.DiscoveryFlow is not null)
            {
                if (string.IsNullOrWhiteSpace(targetName))
                    throw Error("data_source_acquisition_target_required", "This Data Source requires an explicit acquisition target.");
                var targetStored = await execution.InWorkspaceAsync(() => store.GetExactAsync<DataSourceAcquisitionTargetResource>(
                    ScopedResourceAddress.Create(executionScope, source.Value.Namespace,
                        DataSourceResourceKinds.DataSourceAcquisitionTarget, targetName), cancellationToken))
                    ?? throw Error("data_source_acquisition_target_not_found", $"Acquisition target '{targetName}' was not found.");
                target = targetStored.Value;
                if (target.DataSourceUid != source.Value.Uid || target.DataSourceScopeRef != sourceOwnerScope)
                    throw Error("data_source_acquisition_target_mismatch", $"Acquisition target '{targetName}' belongs to another Data Source.");
                if (template is not null && target.Uid != template.Target?.Uid)
                    throw Error("data_source_acquisition_template_target_changed", "The original acquisition target was replaced.");
                if (!target.Enabled)
                    throw Error("data_source_acquisition_target_disabled", $"Acquisition target '{targetName}' is disabled.");
                var targetViews = await targets.ListAsync(source.Value.Namespace,
                    source.Value.Name, sourceOwnerScope, cancellationToken);
                var view = targetViews.Single(value => value.Target.Uid == target.Uid);
                DataSourceTargetFreshness.EnsureCurrent(view);
                if (template?.Target is { } originalTarget
                    && (!string.Equals(target.ChoiceId, originalTarget.ChoiceId, StringComparison.Ordinal)
                        || !JsonElement.DeepEquals(target.Selector, originalTarget.Selector)))
                    throw Error("data_source_acquisition_template_target_changed",
                        "The original acquisition target now selects a different operation.");
            }
            else if (!string.IsNullOrWhiteSpace(targetName))
                throw Error("data_source_acquisition_target_not_supported", "This Data Source profile does not define discovery.");
            await compositions.ValidatePinnedAsync(sourceOwnerScope, profile, cancellationToken);
            var composition = new ResolvedDataSourceAcquisitionComposition
            {
                Profile = profile,
                Flow = profile.AcquisitionFlow,
                Tools = profile.ToolBindings,
                Limits = profile.Definition.Limits.ToDictionary(
                    item => item.Key, item => item.Value.Clone(), StringComparer.Ordinal),
                Policies = profile.Definition.Policies.ToDictionary(
                    item => item.Key, item => item.Value.Clone(), StringComparer.Ordinal)
            };
            ValidateContract(composition.Flow);
            var requestHash = Hash(JsonSerializer.SerializeToElement(new
            {
                sourceScope = sourceOwnerScope,
                source = new { source.Value.Uid, source.Value.Generation },
                profile = new
                {
                    composition.Profile.ScopeRef,
                    composition.Profile.Uid,
                    composition.Profile.Generation,
                    composition.Profile.Version,
                    composition.Profile.DefinitionHash,
                    composition.Profile.DependencyHash
                },
                flow = new
                {
                    composition.Flow.ScopeRef,
                    composition.Flow.Name,
                    composition.Flow.Namespace,
                    composition.Flow.Version,
                    composition.Flow.DefinitionHash
                },
                tools = composition.Tools,
                composition.Limits,
                composition.Policies,
                target = target is null ? null : new { target.Uid, target.Generation, target.DiscoveryUid, target.ChoiceId, target.Selector },
                parameters
            }));
            var existing = await execution.InWorkspaceAsync(() => store.ListExactAsync<DataSourceAcquisitionResource>(executionScope,
                DataSourceResourceKinds.DataSourceAcquisition, 0, 1000, cancellationToken));
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                var match = existing.SingleOrDefault(item => item.Value.DataSourceUid == source.Value.Uid
                    && string.Equals(item.Value.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
                if (match is not null)
                {
                    if (!string.Equals(match.Value.RequestHash, requestHash, StringComparison.Ordinal) || match.Value.ParentFlow != parent
                        || match.Value.CreatedBy != context.PrincipalId || !ExecutionOriginEvidence.SameInvocation(
                            match.Value.VerifiedOrigin, DataSourceExecutionContext.AdmissionOrigin(context, match.Value.FlowRunId)))
                        throw Error("data_source_acquisition_idempotency_conflict",
                            "The idempotency key is already bound to another acquisition request.");
                    return await SynchronizeAsync(match, context, cancellationToken);
                }
            }
            foreach (var active in existing.Where(item => item.Value.DataSourceUid == source.Value.Uid
                && item.Value.Target?.Uid == target?.Uid))
            {
                var synchronized = await SynchronizeAsync(active, context, cancellationToken);
                if (!IsTerminal(synchronized.Value.State))
                    throw Error("data_source_acquisition_already_running",
                        $"Acquisition '{synchronized.Value.Name}' is already active for this Data Source.");
            }

            var acquisitionId = string.IsNullOrWhiteSpace(idempotencyKey)
                ? $"acquisition-{Guid.NewGuid():N}"
                : $"acquisition-{HashText($"{context.WorkspaceId:D}:{source.Value.Uid:D}:{idempotencyKey}")[..32]}";
            var runId = $"flowrun-data-source-{acquisitionId[12..]}";
            var effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId) ? acquisitionId : correlationId.Trim();
            var resource = new DataSourceAcquisitionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceAcquisition,
                Metadata = new ResourceMetadata { Name = acquisitionId, Namespace = source.Value.Namespace },
                ScopeRef = executionScope,
                Generation = 1,
                Status = new ResourceStatus { ProvisioningState = ProvisioningState.Accepted },
                DataSourceScopeRef = sourceOwnerScope,
                DataSourceUid = source.Value.Uid,
                DataSourceName = source.Value.Name,
                DataSourceNamespace = source.Value.Namespace,
                DataSourceGeneration = source.Value.Generation,
                Target = target,
                Composition = composition,
                VerifiedOrigin = DataSourceExecutionContext.AdmissionOrigin(context, runId),
                FlowRunId = runId,
                State = DataSourceAcquisitionState.Pending,
                CorrelationId = effectiveCorrelationId,
                IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey,
                RequestHash = requestHash,
                SourceConfiguration = source.Value.Definition.Configuration.Clone(),
                Parameters = parameters.Clone(),
                CreatedBy = context.PrincipalId,
                TenantId = context.TenantId,
                WorkspaceId = context.WorkspaceId,
                LogicalScopeRef = logicalScope,
                ParentFlow = parent,
                CreatedAt = timeProvider.GetUtcNow()
            };
            var input = FlowInput(resource, context.WorkspaceId);
            var result = await execution.InWorkspaceAsync(() => scopeOperations.WriteAsync(resource, executionScope, AuthorizationPermissions.RunsExecute,
                async token =>
                {
                    var stored = await store.PutExactAsync(executionScope, resource, null, true, token);
                    try
                    {
                        _ = await flowRuns.StartAsync(new(runId, composition.Flow, input,
                            context.PrincipalId.ToString("D"), effectiveCorrelationId, idempotencyKey,
                            context.TenantId, context.WorkspaceId, context.PrincipalId)
                        { LogicalScopeRef = logicalScope, Parent = parent, VerifiedOrigin = resource.VerifiedOrigin }, token);
                        return stored;
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        var failed = resource with
                        {
                            Generation = 2,
                            State = DataSourceAcquisitionState.Failed,
                            CompletedAt = timeProvider.GetUtcNow(),
                            ErrorCode = "data_source_acquisition_start_failed",
                            ErrorMessage = exception.Message,
                            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Failed }
                        };
                        _ = await store.PutExactAsync(executionScope, failed, stored.ETag, false, token);
                        throw;
                    }
                }, cancellationToken));
            await AuditAsync(SecurityAuditActions.DataSourceAcquisitionStarted, result.Value.Name, context, cancellationToken);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<DataSourceAcquisitionResource>> ListAsync(
        ResourceNamespace? sourceNamespace,
        string? sourceName,
        ResourceScopeRef? sourceScope,
        CancellationToken cancellationToken)
    {
        var context = RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsRead, cancellationToken);
        var stored = await execution.InWorkspaceAsync(() => store.ListExactAsync<DataSourceAcquisitionResource>(ResourceScopeRef.Workspace(context.WorkspaceId),
            DataSourceResourceKinds.DataSourceAcquisition, 0, 1000, cancellationToken));
        IEnumerable<StoredResource<DataSourceAcquisitionResource>> selected = stored;
        if (sourceName is not null)
        {
            if (sourceScope is { } requestedScope)
                execution.EnsureVisible(requestedScope);
            var source = await sources.GetAsync(sourceNamespace ?? ResourceNamespace.Default, sourceName,
                sourceScope, cancellationToken)
                ?? throw Error("data_source_not_found",
                    $"Data Source '{sourceNamespace ?? ResourceNamespace.Default}/{sourceName}' was not found.");
            execution.EnsureVisible(source.Value.ScopeRef!.Value);
            selected = stored.Where(item => item.Value.DataSourceUid == source.Value.Uid
                && item.Value.DataSourceScopeRef == source.Value.ScopeRef);
        }
        var result = new List<DataSourceAcquisitionResource>();
        foreach (var item in selected.OrderByDescending(item => item.Value.CreatedAt))
        {
            // Native synchronization may publish/seal every record or repair Artifact metadata.
            // History reads leave that durable work to recovery, outside the HTTP lifetime.
            result.Add(item.Value.Dataset is not null ? (datasets is null ? item.Value : (await datasets.ObserveAsync(item, cancellationToken)).Value)
                : (await SynchronizeAsync(item, context, cancellationToken)).Value);
        }
        return result;
    }

    public async Task<StoredResource<DataSourceAcquisitionResource>> GetAsync(
        ResourceNamespace @namespace,
        string acquisitionId,
        CancellationToken cancellationToken)
    {
        var context = RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsRead, cancellationToken);
        return await GetCoreAsync(@namespace, acquisitionId, context, cancellationToken);
    }

    public async Task<StoredResource<DataSourceAcquisitionResource>> CancelAsync(
        ResourceNamespace @namespace,
        string acquisitionId,
        CancellationToken cancellationToken)
    {
        var context = RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsExecute, cancellationToken);
        var stored = await GetCoreAsync(@namespace, acquisitionId, context, cancellationToken);
        if (!IsTerminal(stored.Value.State))
            _ = await flowRuns.CancelAsync(context.WorkspaceId, stored.Value.FlowRunId,
                context.TenantId, context.PrincipalId, cancellationToken);
        var result = await SynchronizeAsync(stored, context, cancellationToken);
        await AuditAsync(SecurityAuditActions.DataSourceAcquisitionCancelled, acquisitionId, context, cancellationToken);
        return result;
    }

    public async Task<StoredResource<DataSourceAcquisitionResource>> RetryAsync(
        ResourceNamespace @namespace,
        string acquisitionId,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        var context = RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsExecute, cancellationToken);
        var original = await GetCoreAsync(@namespace, acquisitionId, context, cancellationToken);
        if (!IsTerminal(original.Value.State))
            throw Error("data_source_acquisition_retry_not_terminal", "Only a terminal acquisition can be retried.");
        var accepted = original.Value;
        if (accepted.CreatedBy != context.PrincipalId || accepted.TenantId != context.TenantId
            || accepted.WorkspaceId != context.WorkspaceId || accepted.LogicalScopeRef != execution.ConsumerScope
            || accepted.VerifiedOrigin is not { IsValid: true } origin
            || context.VerifiedOrigin is { } inherited && !ExecutionOriginEvidence.SameInvocation(origin, inherited)
            || context.Restriction is { } restriction && (origin.Delegation is not { } delegation
                || restriction.PersonalAccessTokenId != delegation.TokenUid || restriction.WorkspaceId != delegation.WorkspaceUid
                || !restriction.Permissions.SetEquals(delegation.PermissionCeiling)))
            throw Error("data_source_acquisition_retry_denied", "The original execution context cannot be resumed.");

        // Authorize the request above, then revalidate the original delegation independently.
        using var retryScope = DataSourceExecutionContext.Resume(requestScopes, accepted, out var caller);
        await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, cancellationToken);
        if (original.Value.Dataset?.DurablePublication == true && datasets is not null
            && await flowRuns.GetAsync(context.WorkspaceId, original.Value.FlowRunId, context.TenantId, original.Value.CreatedBy, cancellationToken) is { } interrupted
            && (interrupted.ProcessingOutput is not null || interrupted.ErrorCode is "worker_lost" or "worker_execution_failed"))
        {
            await datasets.ValidateExecutionAsync(original.Value, cancellationToken);
            // Admission stays pinned to the same root. Successful source/transform steps are authoritative checkpoints.
            if (original.Value.State != DataSourceAcquisitionState.Failed)
                throw Error("data_source_publication_resume_refused", "This accepted publication cannot be resumed.");
            var resumed = await execution.InWorkspaceAsync(() => store.PutExactAsync(original.Value.ScopeRef!.Value, original.Value with
            {
                Generation = checked(original.Value.Generation + 1),
                State = DataSourceAcquisitionState.Pending,
                CompletedAt = null,
                ErrorCode = null,
                ErrorMessage = null,
                ContractFailure = null,
                Attempt = checked(original.Value.Attempt + 1),
                Status = new() { ProvisioningState = ProvisioningState.Accepted }
            }, original.ETag, false, cancellationToken));
            try
            {
                await flowRuns.ResumePublicationAsync(context.WorkspaceId, original.Value.FlowRunId, context.TenantId, context.PrincipalId, cancellationToken);
            }
            catch
            {
                // A refused resume never turns into a new source invocation.
                _ = await datasets.SynchronizeAsync(resumed, cancellationToken);
                throw;
            }
            await AuditAsync(SecurityAuditActions.DataSourceAcquisitionRetried, acquisitionId, context, cancellationToken);
            return resumed;
        }
        if (original.Value.Dataset is not null)
        {
            var source = await sources.ResolveForUseAsync(original.Value.DataSourceNamespace, original.Value.DataSourceName,
                original.Value.DataSourceScopeRef, execution.ConsumerScope, cancellationToken);
            if (source.Value.Uid != original.Value.DataSourceUid || source.Value.Generation != original.Value.DataSourceGeneration)
                throw Error("data_source_acquisition_template_source_changed", "The original dataset configuration has changed. Start a new acquisition explicitly.");
        }
        var retried = await StartAsync(original.Value.DataSourceNamespace, original.Value.DataSourceName,
            original.Value.DataSourceScopeRef, original.Value.Dataset is null ? original.Value.Parameters : JsonSerializer.SerializeToElement(new { }), correlationId, null,
            original.Value.Target?.Name, cancellationToken);
        var updated = retried.Value with
        {
            RetriedFrom = original.Value.Name,
            Attempt = checked(original.Value.Attempt + 1),
            Generation = checked(retried.Value.Generation + 1)
        };
        var result = await execution.InWorkspaceAsync(() => store.PutExactAsync(updated.ScopeRef!.Value, updated, retried.ETag, false, cancellationToken));
        await AuditAsync(SecurityAuditActions.DataSourceAcquisitionRetried, acquisitionId, context, cancellationToken);
        return result;
    }

    internal static JsonElement FlowInput(DataSourceAcquisitionResource value, Guid workspaceId) =>
        JsonSerializer.SerializeToElement(new DataSourceAcquisitionInput
        {
            DataSourceId = $"{value.DataSourceNamespace}/{value.DataSourceName}",
            DataSourceUid = value.DataSourceUid,
            DataSourceGeneration = value.DataSourceGeneration,
            Profile = value.Composition!.Profile,
            SourceConfiguration = value.SourceConfiguration.Clone(),
            Parameters = value.Parameters.Clone(),
            Caller = new(value.CreatedBy, value.TenantId, workspaceId),
            CorrelationId = value.CorrelationId,
            AcquisitionId = value.Name,
            Target = value.Target
        }, JsonSerializerOptions.Web);

    public async Task RecoverPendingAsync(CancellationToken cancellationToken)
    {
        var pending = (await store.ListAllAsync<DataSourceAcquisitionResource>(
            DataSourceResourceKinds.DataSourceAcquisition, cancellationToken))
            .Where(item => item.Value.State == DataSourceAcquisitionState.Pending
                || item.Value.Dataset is not null && (!IsTerminal(item.Value.State) || item.Value.ProducerPublicationPending))
            .ToArray();
        foreach (var stored in pending)
        {
            var value = stored.Value;
            if (value.ScopeRef is not { Kind: ResourceScopeKind.Workspace, TargetId: { } workspaceId }) continue;
            if (value.WorkspaceId != workspaceId || value.VerifiedOrigin is not { IsValid: true }) continue;
            using var nativeScope = DataSourceExecutionContext.Resume(requestScopes, value, out var caller);
            if (value.Dataset is not null)
            {
                var synchronized = stored;
                if (!value.ProducerPublicationPending && datasets is not null)
                {
                    try
                    {
                        await datasets.EnsureStartedAsync(value, cancellationToken);
                        synchronized = await datasets.SynchronizeAsync(stored, cancellationToken);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        var failed = value with
                        {
                            Generation = checked(value.Generation + 1),
                            State = DataSourceAcquisitionState.Failed,
                            CompletedAt = timeProvider.GetUtcNow(),
                            ErrorCode = "data_source_recovery_refused",
                            ErrorMessage = "The accepted acquisition could not be recovered with its original authorized dependencies."
                        };
                        try { await execution.InWorkspaceAsync(() => store.PutExactAsync(value.ScopeRef.Value, failed, stored.ETag, false, cancellationToken)); }
                        catch (ResourceConcurrencyException) { /* Another observer already advanced the acquisition. */ }
                    }
                }
                // A successful acquisition may still need its Store update. A failed
                // promotion must never mark the accepted Flow as failed or re-run it.
                if (synchronized.Value.ProducerPublicationPending && outcomes is not null)
                    await outcomes.CompletePublicationAsync(synchronized, cancellationToken);
                continue;
            }
            if (await flowRuns.GetAsync(workspaceId, value.FlowRunId, value.TenantId, value.CreatedBy,
                    cancellationToken) is not null) continue;
            var input = FlowInput(value, workspaceId);
            try
            {
                await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, cancellationToken);
                _ = await flowRuns.StartAsync(new(value.FlowRunId, value.Composition!.Flow, input,
                    value.CreatedBy.ToString("D"), value.CorrelationId, value.IdempotencyKey,
                    value.TenantId, workspaceId, value.CreatedBy)
                { LogicalScopeRef = value.LogicalScopeRef, Parent = value.ParentFlow, VerifiedOrigin = value.VerifiedOrigin }, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                var failed = value with
                {
                    Generation = checked(value.Generation + 1),
                    State = DataSourceAcquisitionState.Failed,
                    CompletedAt = timeProvider.GetUtcNow(),
                    ErrorCode = "data_source_acquisition_recovery_failed",
                    ErrorMessage = exception.Message,
                    Status = new ResourceStatus { ProvisioningState = ProvisioningState.Failed }
                };
                try { _ = await execution.InWorkspaceAsync(() => store.PutExactAsync(value.ScopeRef.Value, failed, stored.ETag, false, cancellationToken)); }
                catch (ResourceConcurrencyException) { }
            }
        }
    }

    private async Task<StoredResource<DataSourceAcquisitionResource>> GetCoreAsync(
        ResourceNamespace @namespace,
        string acquisitionId,
        RequestContext context,
        CancellationToken cancellationToken)
    {
        var address = ScopedResourceAddress.Create(ResourceScopeRef.Workspace(context.WorkspaceId), @namespace,
            DataSourceResourceKinds.DataSourceAcquisition, acquisitionId);
        var stored = await execution.InWorkspaceAsync(() => store.GetExactAsync<DataSourceAcquisitionResource>(address, cancellationToken))
            ?? throw Error("data_source_acquisition_not_found", $"Data Source acquisition '{acquisitionId}' was not found.");
        return stored.Value.Dataset is not null && datasets is not null
            ? await datasets.ObserveAsync(stored, cancellationToken)
            : await SynchronizeAsync(stored, context, cancellationToken);
    }

    private async Task<StoredResource<DataSourceAcquisitionResource>> SynchronizeAsync(
        StoredResource<DataSourceAcquisitionResource> stored,
        RequestContext context,
        CancellationToken cancellationToken)
    {
        if (stored.Value.Dataset is not null)
            return await (datasets ?? throw Error("data_source_dataset_unavailable", "Dataset acquisition is unavailable."))
                .SynchronizeAsync(stored, cancellationToken);
        var run = await flowRuns.GetAsync(context.WorkspaceId, stored.Value.FlowRunId,
            context.TenantId, context.PrincipalId, cancellationToken);
        if (run is null || run.State == stored.Value.State && (!IsTerminal(run.State) || stored.Value.CompletedAt is not null))
            return stored;
        var state = run.State;
        var errorCode = run.ErrorCode;
        var errorMessage = run.ErrorMessage;
        DataSourceAcquisitionManifest? manifest = stored.Value.Manifest;
        if (state == DataSourceAcquisitionState.Succeeded)
        {
            try
            {
                manifest = ParseManifest(run.Output);
                await execution.InWorkspaceAsync(() => artifacts.ValidateAsync(context.WorkspaceId, manifest.Artifacts, cancellationToken));
            }
            catch (DataSourceAcquisitionException exception)
            {
                state = DataSourceAcquisitionState.Failed;
                errorCode = exception.Code;
                errorMessage = exception.Message;
            }
        }
        var updated = stored.Value with
        {
            Generation = checked(stored.Value.Generation + 1),
            State = state,
            Manifest = manifest,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            CompletedAt = IsTerminal(state) ? run.CompletedAt ?? timeProvider.GetUtcNow() : null,
            Status = new ResourceStatus
            {
                ProvisioningState = state switch
                {
                    DataSourceAcquisitionState.Succeeded => ProvisioningState.Succeeded,
                    DataSourceAcquisitionState.Failed or DataSourceAcquisitionState.Cancelled
                        or DataSourceAcquisitionState.TimedOut => ProvisioningState.Failed,
                    _ => ProvisioningState.Accepted
                }
            }
        };
        try
        {
            return await execution.InWorkspaceAsync(() => store.PutExactAsync(updated.ScopeRef!.Value, updated, stored.ETag, false, cancellationToken));
        }
        catch (ResourceConcurrencyException)
        {
            return await execution.InWorkspaceAsync(() => store.GetExactAsync<DataSourceAcquisitionResource>(ScopedResourceAddress.Create(
                    stored.Value.ScopeRef!.Value, stored.Value.Namespace, stored.Value.Kind, stored.Value.Name), cancellationToken))
                ?? stored;
        }
    }

    internal static DataSourceAcquisitionManifest ParseArtifactManifest(JsonElement? output, bool artifactsOptional = false)
    {
        if (output is not { ValueKind: JsonValueKind.Object }
            || !output.Value.TryGetProperty("artifacts", out var values))
        {
            if (artifactsOptional && output is { ValueKind: JsonValueKind.Object }) return new();
            throw Error("data_source_acquisition_manifest_invalid", "The acquisition Flow must return an artifacts array.");
        }
        if (values.ValueKind != JsonValueKind.Array)
            throw Error("data_source_acquisition_manifest_invalid", "The acquisition Flow must return an artifacts array.");
        var entries = values.EnumerateArray().ToArray();
        if (entries.Length > MaximumManifestArtifacts)
            throw Error("data_source_acquisition_manifest_too_large",
                $"An acquisition manifest cannot contain more than {MaximumManifestArtifacts} artifacts.");
        var result = new List<DataSourceAcquisitionArtifact>(entries.Length);
        foreach (var value in entries)
        {
            if (value.ValueKind != JsonValueKind.Object
                || !value.TryGetProperty("artifactId", out var id) || id.ValueKind != JsonValueKind.String
                || !value.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String
                || !Enum.TryParse<DataSourceArtifactKind>(kind.GetString(), true, out var parsedKind)
                || !value.TryGetProperty("disposition", out var disposition) || disposition.ValueKind != JsonValueKind.String
                || !Enum.TryParse<DataSourceArtifactDisposition>(disposition.GetString(), true, out var parsedDisposition))
                throw Error("data_source_acquisition_manifest_invalid",
                    "Each manifest item requires artifactId, kind and disposition.");
            result.Add(new()
            {
                ArtifactId = id.GetString()!,
                Kind = parsedKind,
                Disposition = parsedDisposition,
                Name = OptionalString(value, "name"),
                MediaType = OptionalString(value, "mediaType"),
                Digest = OptionalString(value, "digest")
            });
        }
        return new() { Artifacts = result };
    }

    private static DataSourceAcquisitionManifest ParseManifest(JsonElement? output) => ParseArtifactManifest(output);

    private static void ValidateContract(ResolvedDataSourceFlowBinding flow)
    {
        if (!string.Equals(flow.Contract, DataSourceFlowContracts.Acquisition, StringComparison.Ordinal))
            throw Error("data_source_acquisition_contract_required",
                $"Flow '{flow.Namespace}/{flow.Name}:{flow.Version}' must declare contract '{DataSourceFlowContracts.Acquisition}'.");
        RequireContractProperties(flow.InputSchema,
            ["dataSourceId", "dataSourceUid", "dataSourceGeneration", "profile", "sourceConfiguration",
                "parameters", "caller", "correlationId", "acquisitionId"], "input", DataSourceFlowContracts.Acquisition,
            "data_source_acquisition_contract_invalid");
        RequireContractProperties(flow.OutputSchema, ["artifacts"], "output", DataSourceFlowContracts.Acquisition,
            "data_source_acquisition_contract_invalid");
    }

    internal static void RequireContractProperties(JsonElement? schema, IReadOnlyList<string> names, string direction,
        string contract, string errorCode)
    {
        if (schema is not { ValueKind: JsonValueKind.Object }
            || !schema.Value.TryGetProperty("type", out var type) || type.GetString() != "object"
            || !schema.Value.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object
            || !schema.Value.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array)
            throw Error(errorCode, $"The {contract} {direction} schema must be an object with properties and required arrays.");
        var requiredNames = required.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
        foreach (var name in names)
            if (!properties.TryGetProperty(name, out _) || !requiredNames.Contains(name))
                throw Error(errorCode, $"The {contract} {direction} schema must require property '{name}'.");
    }

    internal static void ValidateBoundedRequest(JsonElement parameters, string? idempotencyKey, string label)
    {
        if (parameters.ValueKind is not JsonValueKind.Object and not JsonValueKind.Null)
            throw Error("data_source_request_parameters_invalid", $"{label} parameters must be a JSON object.");
        if (Encoding.UTF8.GetByteCount(parameters.GetRawText()) > MaximumParametersBytes)
            throw Error("data_source_request_parameters_too_large", $"{label} parameters cannot exceed {MaximumParametersBytes} bytes.");
        if (idempotencyKey?.Length > MaximumIdempotencyKeyLength)
            throw Error("data_source_acquisition_idempotency_key_too_long",
                $"Idempotency keys cannot exceed {MaximumIdempotencyKeyLength} characters.");
    }

    private static void ValidateRequest(JsonElement parameters, string? idempotencyKey) =>
        ValidateBoundedRequest(parameters, idempotencyKey, "Acquisition");

    private Task AuditAsync(string action, string reason, RequestContext context, CancellationToken cancellationToken) =>
        audit.WriteAsync(new(action, ActorPrincipalId: context.PrincipalId, TenantId: context.TenantId,
            WorkspaceId: context.WorkspaceId, ReasonCode: reason), cancellationToken);
    private RequestContext RequireContext() => execution.RequireContext("data_source_acquisition_context_required");
    private static bool IsTerminal(DataSourceAcquisitionState state) => state is DataSourceAcquisitionState.Succeeded
        or DataSourceAcquisitionState.Failed or DataSourceAcquisitionState.Cancelled or DataSourceAcquisitionState.TimedOut;
    private static string? OptionalString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    private static string Hash(JsonElement value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value.GetRawText())));
    private static string HashText(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static DataSourceAcquisitionException Error(string code, string message) => new(code, message);
}
