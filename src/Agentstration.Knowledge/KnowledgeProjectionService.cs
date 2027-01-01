using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Security.Contracts;
using Agentstration.Storage;
using Agentstration.Stores;

namespace Agentstration.Knowledge;

public sealed class KnowledgeProjectionException(string code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
}

public interface IKnowledgeProjectionInputResolver
{
    Task ReleaseAsync(KnowledgeProjectionInputEvidence evidence, CancellationToken cancellationToken) => Task.CompletedTask;
    Task AuthorizeDeliveryAsync(ResourceScopeRef scope, KnowledgeProjectionInputEvidence evidence, CancellationToken ct) => Task.CompletedTask;

    Task<ResolvedKnowledgeDataSourceBinding> ResolveDependencyAsync(
        ResourceScopeRef ownerScope,
        ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding,
        CancellationToken cancellationToken);

    Task<KnowledgeDataSourceBindingReadiness> GetReadinessAsync(
        ResourceScopeRef executionScope,
        ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding,
        ResolvedKnowledgeDataSourceBinding dependency,
        CancellationToken cancellationToken);

    Task RevalidateAsync(ResourceScopeRef executionScope, ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding, ResolvedKnowledgeDataSourceBinding dependency,
        KnowledgeProjectionInputEvidence evidence, CancellationToken cancellationToken);

    Task<KnowledgeProjectionInputEvidence> ResolveAsync(
        ResourceScopeRef executionScope,
        ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding,
        ResolvedKnowledgeDataSourceBinding dependency,
        string? acquisitionId,
        string requestId,
        CancellationToken cancellationToken);

    Task<KnowledgeProjectionInputEvidence> ResolveForProjectionAsync(ResourceScopeRef executionScope,
        ResourceNamespace ownerNamespace, KnowledgeDataSourceBinding binding, ResolvedKnowledgeDataSourceBinding dependency,
        string? acquisitionId, string requestId, string correlationId, FlowRunParent? parent, CancellationToken token) =>
        ResolveAsync(executionScope, ownerNamespace, binding, dependency, acquisitionId, requestId, token);
}

public interface IKnowledgeArtifactReferenceValidator
{
    Task ValidateAsync(
        Guid workspaceId,
        IReadOnlyList<KnowledgeProjectionArtifact> references,
        CancellationToken cancellationToken);
}

public sealed record KnowledgeProjectionFlowRunRequest(
    string RunId,
    ResolvedKnowledgeFlowBinding Flow,
    JsonElement Input,
    string CallerId,
    string CorrelationId,
    Guid TenantId,
    Guid WorkspaceId,
    Guid PrincipalId)
{
    public required ResourceAddress PayloadOwner { get; init; }
    [JsonIgnore] public ExecutionOriginEvidence? VerifiedOrigin { get; init; }
    public ResourceScopeRef? LogicalScopeRef { get; init; }
    public bool TransientPayloads { get; init; }
    public FlowRunParent? Parent { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<FlowCompositionCall>> Compositions { get; init; } = new Dictionary<string, IReadOnlyList<FlowCompositionCall>>();
}

public sealed record KnowledgeProjectionFlowRunResult(
    string RunId,
    KnowledgeProjectionState State,
    JsonElement? Output,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset? CompletedAt);

public interface IKnowledgeProjectionFlowGateway
{
    bool CoordinatesSnapshot => false;
    Task EnsureOrchestrationAsync(KnowledgeProjectionResource projection, CancellationToken token) => Task.CompletedTask;
    Task ReportOrchestrationAsync(KnowledgeProjectionResource projection, KnowledgeProjectionStage? stage,
        FlowStepRunStatus status, FlowRunError? error, FlowOperationProgress? progress, JsonElement? output,
        CancellationToken token) => Task.CompletedTask;

    Task<KnowledgeProjectionFlowRunResult> ExecuteAsync(
        KnowledgeProjectionFlowRunRequest request,
        CancellationToken cancellationToken);
}

public sealed partial class KnowledgeProjectionService(
    IResourceStore store,
    IResourceScopeOperations scopeOperations,
    ICurrentRequestContext requestContext,
    IRequestContextScopeFactory requestScopes,
    IAuthorizationService authorization,
    ProjectionCompositionService sources,
    IKnowledgeFlowResolver flows,
    IKnowledgeProjectionInputResolver inputs,
    IKnowledgeProjectionFlowGateway flowRuns,
    IKnowledgeArtifactReferenceValidator artifactReferences,
    IKnowledgeSnapshotArtifactResolver artifacts,
    ISecurityAuditWriter audit,
    TimeProvider timeProvider,
    IKnowledgeOutputPublisher outputPublisher, IKnowledgeHistoryMaintenance? history = null, IStructuredIngestion? ingestion = null,
    ProjectionManagementService? projectionDefinitions = null, StoreService? stores = null,
    KnowledgeDefinitionService? knowledgeDefinitions = null, KnowledgeAccessOptions? publicationOptions = null)
{
    public const string OrchestrationFlowName = "knowledge-snapshot-orchestration-builtin";
    public const string OrchestrationVersion = "1.0.0";

    private static readonly JsonSerializerOptions FlowContractJsonOptions = CreateFlowContractJsonOptions();
    private readonly ConcurrentDictionary<(Guid WorkspaceId, Guid SourceUid), SemaphoreSlim> gates = new();
    private readonly SemaphoreSlim admission = new(32, 32);

    private readonly SemaphoreSlim durableAdmission = new(1, 1);
    private readonly Channel<bool> pending = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public async Task WaitForPendingAsync(CancellationToken token) => _ = await pending.Reader.ReadAsync(token);

    public Task<StoredResource<KnowledgeProjectionResource>> AdmitAsync(ProjectionId sourceId,
        StartKnowledgeProjectionRequest request, CancellationToken token) => StartCoreAsync(sourceId, request, true, null, token);

    public const int MaximumInputs = 32;
    public const int MaximumArtifacts = 100;
    public const int MaximumParametersBytes = 64 * 1024;

    public Task<StoredResource<KnowledgeProjectionResource>> StartAsync(
        ProjectionId sourceId,
        StartKnowledgeProjectionRequest request,
        CancellationToken cancellationToken) => StartCoreAsync(sourceId, request, false, null, cancellationToken);

    public Task<StoredResource<KnowledgeProjectionResource>> AdmitProjectionAsync(ProjectionReference projection,
        StartKnowledgeProjectionRequest request, CancellationToken ct) =>
        StartCoreAsync(new(projection.Address.Name, projection.Address.Namespace, projection.Address.ScopeRef), request, true, projection, ct);

    private async Task<StoredResource<KnowledgeProjectionResource>> StartCoreAsync(
        ProjectionId sourceId,
        StartKnowledgeProjectionRequest request,
        bool admissionOnly, ProjectionReference? specification, CancellationToken cancellationToken)
    {
        var context = RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsExecute, cancellationToken);
        ValidateParameters(request.Parameters);
        if (request.IdempotencyKey is { Length: > 200 })
            throw Error("knowledge_projection_idempotency_invalid", "The idempotency key exceeds 200 characters.");
        var executionScope = ResourceScopeRef.Workspace(context.WorkspaceId);
        var callerScope = KnowledgeOperationalRead.AdministrativeScope(requestContext);
        StoredResource<ProjectionResource> source;
        try
        {
            var consumer = KnowledgeOperationalRead.AdministrativeScope(requestContext) ?? executionScope;
            if (specification is null)
                source = await sources.ResolveForUseAsync(sourceId, consumer, cancellationToken);
            else
            {
                var definitions = projectionDefinitions ?? throw Error("projection_definitions_unavailable", "Projection definitions are unavailable.");
                var projection = await definitions.ResolveAsync(specification, consumer, cancellationToken);
                source = new(projection, projection.ETag ?? "", timeProvider.GetUtcNow());
            }
            if (source.Value.Kind != ProjectionKinds.Projection)
                throw Error("projection_reference_invalid", "The execution requires a Projection definition.");
            if (specification is null && projectionDefinitions is not null
                && source.Value.Definition is { Output: null, RetrievalFlow: null }
                && (source.Value.Definition.StructuredOutput is null || source.Value.Definition.StructuredOutput.Materialization is not null))
                specification = ProjectionManagementService.Reference(source.Value);
        }
        catch (KnowledgeSourceNotFoundException)
        { throw Error("knowledge_projection_source_not_found", $"KnowledgeSource '{sourceId}' was not found."); }
        catch (KnowledgeSourceValidationException exception)
        { throw Error(exception.Code, exception.Message, exception); }
        if (!source.Value.Definition.Enabled)
            throw Error("knowledge_projection_source_disabled", $"KnowledgeSource '{source.Value.Address}' is disabled.");
        if (source.Value.Definition.DataSources.Count is < 1 or > MaximumInputs)
            throw Error("knowledge_projection_inputs_invalid", $"A KnowledgeSource requires 1 to {MaximumInputs} Data Source bindings.");
        if (source.Value.Definition.ProjectionFlow is null)
            throw Error("knowledge_projection_flow_required", "A KnowledgeSource projection Flow is required.");
        if (request.ExpectedSourceUid is { } expectedUid && source.Value.Uid != expectedUid
            || request.ExpectedSourceGeneration is { } expectedGeneration && source.Value.Generation != expectedGeneration)
            throw Error("knowledge_projection_configuration_changed", "The accepted Source configuration changed.");

        var idempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? Guid.NewGuid().ToString("N") : request.IdempotencyKey;
        var projectionId = "projection-" + Hash(JsonSerializer.SerializeToElement(new { source.Value.Uid, IdempotencyKey = idempotencyKey }))[..32];
        var projectionFlowId = $"flowrun-knowledge-{projectionId[11..]}";
        var orchestrationFlowId = flowRuns.CoordinatesSnapshot ? $"flowrun-knowledge-orchestration-{projectionId[11..]}" : null;
        var origin = context.VerifiedOrigin ?? ExecutionOriginEvidence.User(context.PrincipalId,
            orchestrationFlowId ?? projectionFlowId, LogicalContextKind.FlowRun);
        if (!origin.IsValid)
            throw Error("knowledge_projection_origin_invalid", "The Projection requires a verified execution origin.");

        var requestHash = Hash(JsonSerializer.SerializeToElement(new
        { source.Value.Uid, source.Value.Generation, request.Parameters, request.AcquisitionIds, context.PrincipalId }));

        bool MatchesOrigin(KnowledgeProjectionResource existing) => ExecutionOriginEvidence.SameInvocation(existing.VerifiedOrigin, origin)
            || existing.State != KnowledgeProjectionState.Running && existing.VerifiedOrigin is null && context.VerifiedOrigin is null;

        if (gates.Count >= 1024 && !gates.ContainsKey((context.WorkspaceId, source.Value.Uid)))
            throw Error("knowledge_projection_capacity", "The projection admission capacity has been reached.");
        var gate = gates.GetOrAdd((context.WorkspaceId, source.Value.Uid), _ => new SemaphoreSlim(1, 1));
        if (!await admission.WaitAsync(0, cancellationToken))
            throw Error("knowledge_projection_capacity", "The projection admission capacity has been reached.");
        try
        {
            if (admissionOnly && !await gate.WaitAsync(0, cancellationToken))
            {
                if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
                {
                    var existing = await InWorkspaceAsync(() => store.GetExactAsync<KnowledgeProjectionResource>(new(executionScope, source.Value.Namespace, KnowledgeResourceKinds.KnowledgeProjection, projectionId), cancellationToken));
                    if (existing?.Value.RequestHash == requestHash && MatchesOrigin(existing.Value))
                    {
                        var delivered = await AuthorizeDeliveryAsync(existing, context, callerScope, cancellationToken);
                        admission.Release();
                        return delivered;
                    }
                    if (existing is not null) throw Error("knowledge_projection_idempotency_conflict", "This request identity belongs to a different projection configuration.");
                }
                throw Error("knowledge_projection_capacity", "Another projection is executing for this Source. Follow its persisted status.");
            }
            if (!admissionOnly) await gate.WaitAsync(cancellationToken);
        }
        catch { admission.Release(); throw; }
        var leasedInputs = new List<KnowledgeProjectionInputEvidence>(source.Value.Definition.DataSources.Count);
        try
        {
            var admittedContext = context with { VerifiedOrigin = origin };
            using var execution = callerScope?.Kind switch
            {
                ResourceScopeKind.Instance => requestScopes.PushInstance(admittedContext),
                ResourceScopeKind.Tenant => requestScopes.PushTenantAdministration(admittedContext),
                _ => requestScopes.Push(admittedContext)
            };
            var scopeRef = executionScope;
            var composition = source.Value.Composition
                ?? throw Error("knowledge_source_composition_missing",
                    "The KnowledgeSource does not retain an exact dependency composition and must be recreated.");
            var projectionFlow = await ResolveFlowAsync(composition.ProjectionFlow,
                KnowledgeFlowContracts.Projection, "projection", cancellationToken);
            // Preserve optional historical retrieval provenance without executing it during preparation.
            var retrievalFlow = composition.RetrievalFlow;
            var previous = await InWorkspaceAsync(() => store.GetExactAsync<KnowledgeProjectionResource>(ScopedResourceAddress.Create(
                scopeRef, source.Value.Namespace, KnowledgeResourceKinds.KnowledgeProjection, projectionId), cancellationToken));
            if (previous is not null)
            {
                if (previous.Value.RequestHash != requestHash || !MatchesOrigin(previous.Value)
                    || previous.Value.KnowledgeVersion != source.Value.Definition.KnowledgeVersion)
                    throw Error("knowledge_projection_idempotency_conflict", "This request identity belongs to a different projection configuration.");
                previous = await AuthorizeDeliveryAsync(previous, context, callerScope, cancellationToken);
                if (previous.Value.State != KnowledgeProjectionState.Running) return previous;
                if (admissionOnly)
                {
                    pending.Writer.TryWrite(true);
                    await EnsureOrchestrationAsync(previous.Value, cancellationToken);
                    return previous;
                }
            }
            await RequireFeedAsync(source.Value.Definition.KnowledgeVersion, source.Value.Uid, callerScope ?? executionScope, cancellationToken);
            var correlationId = previous?.Value.CorrelationId ?? (string.IsNullOrWhiteSpace(request.CorrelationId) ? projectionId : request.CorrelationId.Trim());
            var resolvedInputs = leasedInputs;
            var inputIssues = new List<KnowledgeProjectionInputIssue>();
            if (previous is not null)
            {
                try
                {
                    foreach (var evidence in previous.Value.Inputs)
                    {
                        var binding = source.Value.Definition.DataSources.Single(value => value.Name == evidence.BindingName);
                        var dependency = composition.DataSources.Single(value => value.BindingName == evidence.BindingName);
                        await inputs.RevalidateAsync(KnowledgeOperationalRead.AdministrativeScope(requestContext) ?? scopeRef,
                            source.Value.Namespace, binding, dependency, evidence, cancellationToken);
                        resolvedInputs.Add(evidence.DirectInput is null ? evidence : await inputs.ResolveAsync(
                            KnowledgeOperationalRead.AdministrativeScope(requestContext) ?? scopeRef, source.Value.Namespace, binding,
                            dependency, evidence.AcquisitionId, projectionId + ":" + binding.Name, cancellationToken));
                    }
                }
                catch (KnowledgeProjectionException exception)
                {
                    // A lost direct handoff is terminal for this accepted attempt. Never replay its acquisition.
                    var failed = previous.Value with
                    {
                        Generation = checked(previous.Value.Generation + 1),
                        State = KnowledgeProjectionState.Failed,
                        CompletedAt = timeProvider.GetUtcNow(),
                        ErrorCode = exception.Code,
                        FailureStage = KnowledgeProjectionStage.Acquisition,
                        ErrorMessage = "The accepted input is no longer available.",
                        Status = new() { ProvisioningState = ProvisioningState.Failed }
                    };
                    await ReportStageAsync(failed, null, FlowStepRunStatus.Failed, cancellationToken,
                        new(failed.ErrorCode!, failed.ErrorMessage!));
                    try { _ = await InWorkspaceAsync(() => store.PutExactAsync(scopeRef, failed, previous.ETag, false, cancellationToken)); }
                    catch (ResourceConcurrencyException) { }
                    throw;
                }
            }
            var structuredOutput = previous?.Value.StructuredOutput;
            if (previous is null && source.Value.Definition.StructuredOutput is { } design)
            {
                if (ingestion is null) throw Error("knowledge_documents_unavailable", "Structured ingestion is unavailable.");
                try
                {
                    structuredOutput = await ingestion.AdmitAsync(design,
                    new(source.Value.ScopeRef!.Value, source.Value.Namespace, ProjectionKinds.Projection, source.Value.Name), cancellationToken);
                }
                catch (StoreException exception) { throw Error(exception.Code, exception.Message, exception); }
            }
            var destinationEvidence = previous?.Value.DestinationEvidence;
            if (previous is null && specification is not null && structuredOutput is { } target)
            {
                var address = target.Destination.Address;
                var destination = await (stores ?? throw Error("projection_destination_unavailable", "Store resolution is unavailable."))
                    .GetAsync(address.ScopeRef, address.Namespace, address.Name, cancellationToken);
                if (destination.Value.Uid != target.Destination.Uid || destination.Value.Definition.ProfileVersion is not { } exact
                    || target.Materialization is not { } mapping)
                    throw Error("projection_destination_invalid", "The destination must retain its exact Store profile and producer mapping.");
                destinationEvidence = new(address, target.Destination.Uid, exact, target.Destination.ModelRevisionUid, target.EntitySetUid, mapping);
            }
            var resource = new KnowledgeProjectionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeResourceKinds.KnowledgeProjection,
                Metadata = new() { Name = projectionId, Namespace = source.Value.Namespace },
                VerifiedOrigin = origin,
                ScopeRef = scopeRef,
                Generation = 1,
                Status = new() { ProvisioningState = ProvisioningState.Accepted },
                RequestHash = requestHash,
                IdempotencyKey = idempotencyKey,
                LogicalScopeRef = KnowledgeOperationalRead.AdministrativeScope(requestContext),
                AcquisitionIds = request.AcquisitionIds,
                Output = previous is null ? source.Value.Definition.Output : previous.Value.Output,
                StructuredOutput = structuredOutput,
                Projection = specification,
                KnowledgeVersion = source.Value.Definition.KnowledgeVersion,
                DestinationEvidence = destinationEvidence,
                OutputRetention = source.Value.Definition.Lifecycle,
                KnowledgeSourceUid = source.Value.Uid,
                KnowledgeSourceScopeRef = source.Value.ScopeRef,
                KnowledgeSourceName = source.Value.Name,
                KnowledgeSourceNamespace = source.Value.Namespace,
                KnowledgeSourceGeneration = source.Value.Generation,
                ProjectionFlow = projectionFlow,
                ProjectionComposition = composition.ProjectionComposition,
                RetrievalFlow = retrievalFlow,
                Inputs = RetainedEvidence(resolvedInputs),
                InputIssues = inputIssues.ToArray(),
                ProjectionFlowRunId = projectionFlowId,
                OrchestrationFlowRunId = previous is null && flowRuns.CoordinatesSnapshot
                    ? orchestrationFlowId : previous?.Value.OrchestrationFlowRunId,
                State = KnowledgeProjectionState.Running,
                CorrelationId = correlationId,
                Parameters = request.Parameters.Clone(),
                CreatedBy = context.PrincipalId,
                TenantId = context.TenantId,
                WorkspaceId = context.WorkspaceId,
                CreatedAt = timeProvider.GetUtcNow()
            };
            var stored = previous ?? await PersistAdmissionAsync(resource, scopeRef, admissionOnly, cancellationToken);
            resource = stored.Value;
            if (admissionOnly)
            {
                pending.Writer.TryWrite(true);
                await EnsureOrchestrationAsync(resource, cancellationToken);
                return stored;
            }
            StoredResource<KnowledgeSnapshotResource>? published = null;
            var stage = KnowledgeProjectionStage.Acquisition;

            try
            {
                await EnsureOrchestrationAsync(resource, cancellationToken);
                foreach (var binding in resolvedInputs.Count == 0 ? source.Value.Definition.DataSources : [])
                {
                    request.AcquisitionIds.TryGetValue(binding.Name, out var acquisitionId);
                    var dependency = composition.DataSources.SingleOrDefault(value =>
                        string.Equals(value.BindingName, binding.Name, StringComparison.Ordinal))
                        ?? throw Error("knowledge_projection_dependency_missing",
                            $"Binding '{binding.Name}' has no exact Data Source dependency pin.");
                    try
                    {
                        resolvedInputs.Add(await inputs.ResolveForProjectionAsync(KnowledgeOperationalRead.AdministrativeScope(requestContext) ?? scopeRef,
                            source.Value.Namespace, binding, dependency, acquisitionId, projectionId + ":" + binding.Name,
                            correlationId, ParentFor(resource, stage), cancellationToken));
                    }
                    catch (KnowledgeProjectionException exception) when (!binding.Required)
                    {
                        inputIssues.Add(new(binding.Name, exception.Code, exception.Message));
                    }
                }
                if (resolvedInputs.Count == 0)
                    throw Error("knowledge_projection_no_ready_input", "No configured Data Source input is ready for projection.");

                if (stored.Value.Inputs.Count == 0)
                    stored = await InWorkspaceAsync(() => store.PutExactAsync(scopeRef, stored.Value with
                    { Generation = checked(stored.Value.Generation + 1), Inputs = RetainedEvidence(resolvedInputs), InputIssues = inputIssues.ToArray() }, stored.ETag, false, cancellationToken));
                var transformationInputs = resolvedInputs.Where(evidence =>
                    composition.TransformationFlows.ContainsKey(evidence.BindingName)
                    || composition.InputCompositions.ContainsKey(evidence.BindingName)).ToArray();
                if (transformationInputs.Length > 0 && stored.Value.TransformationInputAccess is null)
                    stored = await InWorkspaceAsync(() => store.PutExactAsync(scopeRef, stored.Value with
                    {
                        Generation = checked(stored.Value.Generation + 1),
                        TransformationInputAccess = transformationInputs.ToDictionary(
                            evidence => TransformationRunId(resource.Name, evidence.BindingName), ProjectionInputAccessEvidence.From,
                            StringComparer.Ordinal)
                    }, stored.ETag, false, cancellationToken));
                await ReportStageAsync(resource, stage, FlowStepRunStatus.Succeeded, cancellationToken);
                stage = KnowledgeProjectionStage.Transformation;
                await ReportStageAsync(resource, stage, FlowStepRunStatus.Running, cancellationToken);
                var transformation = await TransformAsync(source.Value, resolvedInputs, resource, context, cancellationToken);
                var prepared = transformation.Inputs;
                inputIssues.AddRange(transformation.Issues);
                if (prepared.Count == 0)
                    throw Error("knowledge_projection_no_ready_input", "No configured Data Source input is ready for projection.");
                await ReportStageAsync(resource, stage, FlowStepRunStatus.Succeeded, cancellationToken);
                stage = KnowledgeProjectionStage.Projection;
                await ReportStageAsync(resource, stage, FlowStepRunStatus.Running, cancellationToken);
                var projectionInput = JsonSerializer.SerializeToElement(new KnowledgeProjectionFlowInput
                {
                    ProjectionDefinitionId = $"{source.Value.Namespace}/{source.Value.Name}",
                    KnowledgeSourceUid = source.Value.Uid,
                    KnowledgeSourceGeneration = source.Value.Generation,
                    Inputs = prepared,
                    Artifacts = prepared.SelectMany(value => value.PreparedArtifacts).ToArray(),
                    Parameters = request.Parameters.Clone(),
                    Caller = new(context.PrincipalId, context.TenantId, context.WorkspaceId),
                    CorrelationId = correlationId,
                    ProjectionId = projectionId
                }, FlowContractJsonOptions);
                var run = await flowRuns.ExecuteAsync(new(resource.ProjectionFlowRunId, composition.ProjectionComposition is { } plan ? CompositionBinding(plan, "knowledge.orchestration/v1") : projectionFlow, projectionInput,
                    context.PrincipalId.ToString("D"), correlationId, context.TenantId, context.WorkspaceId,
                    context.PrincipalId)
                {
                    LogicalScopeRef = KnowledgeOperationalRead.AdministrativeScope(requestContext),
                    PayloadOwner = resource.Address,
                    VerifiedOrigin = resource.VerifiedOrigin,
                    Parent = ParentFor(resource, stage),
                    TransientPayloads = prepared.Any(value => value.DirectInput is not null),
                    Compositions = composition.ProjectionComposition?.Receipt?.Bindings ?? new Dictionary<string, IReadOnlyList<FlowCompositionCall>>()
                }, cancellationToken);
                if (run.State != KnowledgeProjectionState.Succeeded)
                    throw Error(run.ErrorCode ?? "knowledge_projection_flow_failed",
                        run.ErrorMessage ?? $"Projection Flow ended with state '{run.State}'.");
                var manifest = ParseManifest(run.Output, "projection");
                if (manifest.Artifacts.Any(value => value.Kind is not (KnowledgeArtifactKind.Durable or KnowledgeArtifactKind.Inline)
                    || value.Disposition != KnowledgeArtifactDisposition.Publishable))
                    throw Error("knowledge_projection_output_not_publishable",
                        "Every projected Snapshot output must be a durable publishable Artifact.");
                await ReportStageAsync(resource, stage, FlowStepRunStatus.Succeeded, cancellationToken);
                stage = KnowledgeProjectionStage.Publication;
                await ReportStageAsync(resource, stage, FlowStepRunStatus.Running, cancellationToken);
                if (specification is not null && resource.Output is null && resource.StructuredOutput is null
                    && composition.DataSources.All(dependency => dependency.Store is null))
                {
                    if (manifest.Artifacts.Any(value => value.Kind == KnowledgeArtifactKind.Inline) && prepared.Any(value => value.DirectInput is not null))
                        throw Error("projection_transient_output_unavailable", "A transient input requires an authorized Store for retained inline output.");
                    await InWorkspaceAsync(() => artifactReferences.ValidateAsync(context.WorkspaceId,
                        manifest.Artifacts.Where(value => value.Kind == KnowledgeArtifactKind.Durable).ToArray(), cancellationToken));
                    await ReportStageAsync(resource, stage, FlowStepRunStatus.Succeeded, cancellationToken);
                    return await InWorkspaceAsync(() => store.PutExactAsync(scopeRef, stored.Value with
                    {
                        Generation = checked(stored.Value.Generation + 1),
                        Inputs = RetainedEvidence(prepared),
                        InputIssues = inputIssues.ToArray(),
                        State = KnowledgeProjectionState.Succeeded,
                        CompletedAt = timeProvider.GetUtcNow(),
                        Manifest = manifest,
                        Status = new() { ProvisioningState = ProvisioningState.Succeeded }
                    }, stored.ETag, false, cancellationToken));
                }
                if (stored.Value is { StructuredOutput: not null, WriteNotAfter: null } writing)
                {
                    stored = await InWorkspaceAsync(() => store.PutExactAsync(scopeRef, writing with
                    {
                        Generation = checked(writing.Generation + 1),
                        WriteNotAfter = timeProvider.GetUtcNow().Add((publicationOptions ?? new()).PublicationWriteTimeout)
                    }, stored.ETag, false, cancellationToken));
                }
                var snapshot = await PublishWithProgressAsync(source.Value, stored.Value with { Inputs = prepared },
                    manifest, context, cancellationToken);
                published = snapshot;
                await audit.WriteAsync(new(SecurityAuditActions.KnowledgeSnapshotPublished,
                    ActorPrincipalId: context.PrincipalId, TenantId: context.TenantId,
                    WorkspaceId: context.WorkspaceId, ReasonCode: projectionId), cancellationToken);
                var historyAddress = HistoryAddress(stored.Value);
                await SaveObservedAsync(historyAddress ?? KnowledgeSnapshotService.DefaultHistoryAddress(scopeRef, source.Value.Namespace, source.Value.Uid),
                    source.Value.Uid, snapshot.Value, cancellationToken);
                var warning = snapshot.Value.PublicationWarning;
                await ReportStageAsync(resource, stage, FlowStepRunStatus.Succeeded, cancellationToken,
                    progress: warning is null ? null : new FlowOperationProgress("Succeeded", 1, timeProvider.GetUtcNow())
                    {
                        ProcessedItems = warning.PublishedDocuments,
                        TotalItems = warning.MaximumDocuments,
                        OmittedItems = warning.OmittedDocuments
                    },
                    output: warning is null ? JsonSerializer.SerializeToElement(new { snapshot = snapshot.Value.Name })
                        : JsonSerializer.SerializeToElement(new { snapshot = snapshot.Value.Name, publicationWarning = warning }, FlowContractJsonOptions));
                var completed = stored.Value with
                {
                    Generation = checked(stored.Value.Generation + 1),
                    Inputs = RetainedEvidence(prepared),
                    InputIssues = inputIssues.ToArray(),
                    State = KnowledgeProjectionState.Succeeded,
                    CompletedAt = timeProvider.GetUtcNow(),
                    Manifest = source.Value.Definition.ProtectedFragments is not null || prepared.Any(value => value.DirectInput is not null)
                        ? manifest with { Artifacts = manifest.Artifacts.Select(value => value with { ContentBase64 = null }).ToArray() } : manifest,
                    SnapshotName = snapshot.Value.Name,
                    ProducerPublicationPending = stored.Value.StructuredOutput?.ProducerRevision is not null
                        && snapshot.Value.Artifacts.Any(artifact => !artifact.BorrowedPublication),
                    PublicationWarning = warning,
                    Status = new() { ProvisioningState = ProvisioningState.Succeeded }
                };
                var result = await InWorkspaceAsync(() => store.PutExactAsync(scopeRef, completed, stored.ETag, false, cancellationToken));
                if (completed.ProducerPublicationPending)
                    result = await RecordProducerPublicationAsync(result, snapshot.Value, cancellationToken);
                if (history is not null)
                {
                    if (historyAddress is null) await history.MaintainAsync(source.Value, cancellationToken);
                    else await history.MaintainAsync(result.Value, cancellationToken);
                }
                return result;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (published is not null || exception is KnowledgeProjectionException { Code: "knowledge_projection_publication_pending" })
                {
                    await ReportStageAsync(resource, KnowledgeProjectionStage.Publication, FlowStepRunStatus.Running, cancellationToken,
                        progress: new("WaitingForPublication", 1, timeProvider.GetUtcNow()));
                    throw Error("knowledge_projection_publication_pending", "The Snapshot publication will resume with the same request identity.", exception);
                }
                var mapped = exception as KnowledgeProjectionException
                    ?? (exception is StorageException storage ? Error(storage.Code, storage.Message, storage)
                        : Error("knowledge_projection_failed", exception.Message, exception));
                if (resolvedInputs.Any(value => value.DirectInput is not null)
                    && mapped.Code != "knowledge_output_document_limit"
                    && exception is not StorageException { IsPublicDiagnostic: true })
                    mapped = Error(mapped.Code, "The projection could not complete.", mapped);
                await ReportStageAsync(resource, stage, FlowStepRunStatus.Failed, cancellationToken,
                    new(mapped.Code, mapped.Message));
                var failed = stored.Value with
                {
                    Generation = checked(stored.Value.Generation + 1),
                    State = KnowledgeProjectionState.Failed,
                    CompletedAt = timeProvider.GetUtcNow(),
                    ErrorCode = mapped.Code,
                    FailureStage = stage,
                    Inputs = RetainedEvidence(resolvedInputs),
                    InputIssues = inputIssues.ToArray(),
                    ErrorMessage = mapped.Message,
                    Status = new() { ProvisioningState = ProvisioningState.Failed }
                };
                try { _ = await InWorkspaceAsync(() => store.PutExactAsync(scopeRef, failed, stored.ETag, false, cancellationToken)); }
                catch (ResourceConcurrencyException) { }
                throw mapped;
            }
        }
        finally
        {
            try
            {
                foreach (var evidence in leasedInputs)
                    try { await inputs.ReleaseAsync(evidence, CancellationToken.None); }
                    catch (Exception exception) when (exception is KnowledgeProjectionException or ResourceConcurrencyException or AuthorizationDeniedException) { }
            }
            finally { gate.Release(); admission.Release(); }
        }
    }

    private async Task EnsureOrchestrationAsync(KnowledgeProjectionResource projection, CancellationToken token)
    {
        if (projection.OrchestrationFlowRunId is null) return;
        await flowRuns.EnsureOrchestrationAsync(projection, token);
        await ReportStageAsync(projection, KnowledgeProjectionStage.Acquisition, FlowStepRunStatus.Running, token);
    }

    private Task ReportStageAsync(KnowledgeProjectionResource projection, KnowledgeProjectionStage? stage,
        FlowStepRunStatus status, CancellationToken token, FlowRunError? error = null,
        FlowOperationProgress? progress = null, JsonElement? output = null) =>
        projection.OrchestrationFlowRunId is null ? Task.CompletedTask :
            flowRuns.ReportOrchestrationAsync(projection, stage, status, error, progress, output, token);

    private static FlowRunParent? ParentFor(KnowledgeProjectionResource projection, KnowledgeProjectionStage stage) =>
        projection.OrchestrationFlowRunId is { } runId ? new(runId, stage.ToString().ToLowerInvariant()) : null;

    private async Task<StoredResource<KnowledgeProjectionResource>> PersistAdmissionAsync(KnowledgeProjectionResource resource,
        ResourceScopeRef scope, bool admissionOnly, CancellationToken token)
    {
        if (admissionOnly) await durableAdmission.WaitAsync(token);
        try
        {
            if (admissionOnly)
            {
                var active = 0;
                for (var skip = 0; ; skip += 200)
                {
                    var page = await InWorkspaceAsync(() => store.ListExactAsync<KnowledgeProjectionResource>(scope,
                        KnowledgeResourceKinds.KnowledgeProjection, skip, 200, token));
                    active += page.Count(item => item.Value.State == KnowledgeProjectionState.Running);
                    if (active >= 32) throw Error("knowledge_projection_capacity", "The Workspace already has 32 pending or running projections.");
                    if (page.Count < 200) break;
                }
            }
            return await InWorkspaceAsync(() => scopeOperations.WriteAsync(resource, scope, AuthorizationPermissions.RunsExecute,
                write => store.PutExactAsync(scope, resource, null, true, write), token));
        }
        finally { if (admissionOnly) durableAdmission.Release(); }
    }

    public async Task RecoverPendingAsync(CancellationToken cancellationToken)
    {
        var pending = await store.ListAllAsync<KnowledgeProjectionResource>(KnowledgeResourceKinds.KnowledgeProjection, cancellationToken);
        var running = pending.Where(value => value.Value.State == KnowledgeProjectionState.Running
            && value.Value.IdempotencyKey is not null).OrderBy(value => value.Value.CreatedAt).Take(32);
        var publications = pending.Where(value => value.Value.State == KnowledgeProjectionState.Succeeded
            && value.Value.ProducerPublicationPending).OrderBy(value => value.Value.Uid).ToArray();
        var page = Interlocked.Increment(ref publicationSweep) % Math.Max(1, (publications.Length + 31) / 32);
        foreach (var item in running.Concat(publications.Skip((int)page * 32).Take(32)))
        {
            var value = item.Value;
            if (gates.TryGetValue((value.WorkspaceId, value.KnowledgeSourceUid), out var activeGate) && activeGate.CurrentCount == 0)
                continue;
            var caller = RequestContext.Resume(value.CreatedBy, value.TenantId, value.WorkspaceId, value.VerifiedOrigin);
            using var callerScope = value.LogicalScopeRef?.Kind switch
            {
                ResourceScopeKind.Instance => requestScopes.PushInstance(caller),
                ResourceScopeKind.Tenant => requestScopes.PushTenantAdministration(caller),
                _ => requestScopes.Push(caller)
            };
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                if (value.ProducerPublicationPending)
                {
                    await RecoverProducerPublicationAsync(item, caller, timeout.Token);
                    continue;
                }
                _ = await StartCoreAsync(new(value.KnowledgeSourceName, value.KnowledgeSourceNamespace, value.KnowledgeSourceScopeRef),
                    new()
                    {
                        ExpectedSourceUid = value.KnowledgeSourceUid,
                        ExpectedSourceGeneration = value.KnowledgeSourceGeneration,
                        IdempotencyKey = value.IdempotencyKey,
                        AcquisitionIds = value.AcquisitionIds,
                        Parameters = value.Parameters,
                        CorrelationId = value.CorrelationId
                    }, false, value.Projection, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (KnowledgeProjectionException exception) when (exception.Code == "knowledge_projection_publication_pending") { }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                var latest = await InWorkspaceAsync(() => store.GetExactAsync<KnowledgeProjectionResource>(new(value.ScopeRef!.Value,
                    value.Namespace, value.Kind, value.Name), cancellationToken));
                if (latest?.Value.State != KnowledgeProjectionState.Running) continue;
                try
                {
                    const string code = "knowledge_projection_recovery_refused";
                    const string message = "The original projection dependencies or authorization are unavailable.";
                    await ReportStageAsync(latest.Value, null, FlowStepRunStatus.Failed, cancellationToken, new(code, message));
                    _ = await InWorkspaceAsync(() => store.PutExactAsync(value.ScopeRef!.Value, latest.Value with
                    {
                        Generation = checked(latest.Value.Generation + 1),
                        State = KnowledgeProjectionState.Failed,
                        CompletedAt = timeProvider.GetUtcNow(),
                        ErrorCode = code,
                        ErrorMessage = message
                    }, latest.ETag, false, cancellationToken));
                }
                catch (ResourceConcurrencyException) { }
            }
        }
    }

    public async Task<IReadOnlyList<KnowledgeProjectionResource>> ListAsync(
        ProjectionId? sourceId,
        CancellationToken cancellationToken)
    {
        var administrative = KnowledgeOperationalRead.AdministrativeContext(requestContext);
        var callerScope = KnowledgeOperationalRead.AdministrativeScope(requestContext);
        var context = administrative ?? RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsRead, cancellationToken);
        var scopeRef = ResourceScopeRef.Workspace(context.WorkspaceId);
        Guid? sourceUid = null;
        if (sourceId is { } requested)
        {
            try
            {
                sourceUid = (await sources.ResolveForUseAsync(requested,
                callerScope ?? scopeRef, cancellationToken)).Value.Uid;
            }
            catch (KnowledgeSourceNotFoundException)
            { throw Error("knowledge_projection_source_not_found", $"KnowledgeSource '{requested}' was not found."); }
        }
        const int pageSize = 1000;
        var visible = new List<KnowledgeProjectionResource>();
        for (var skip = 0; ; skip += pageSize)
        {
            IReadOnlyList<StoredResource<KnowledgeProjectionResource>> page;
            using (administrative is null ? null : requestScopes.Push(context))
                page = await store.ListExactAsync<KnowledgeProjectionResource>(scopeRef,
                    KnowledgeResourceKinds.KnowledgeProjection, skip, pageSize, cancellationToken);
            foreach (var run in page.Where(run => sourceUid is null || run.Value.KnowledgeSourceUid == sourceUid))
            {
                try { visible.Add((await AuthorizeDeliveryAsync(run, context, callerScope, cancellationToken)).Value); }
                catch (KnowledgeProjectionException exception) when (exception.Code == "projection_access_denied") { }
            }
            if (page.Count < pageSize) break;
        }
        return visible.OrderByDescending(run => run.CreatedAt).ToArray();
    }

    public async Task<StoredResource<KnowledgeProjectionResource>> GetAsync(
        string id,
        ResourceNamespace @namespace,
        CancellationToken cancellationToken)
    {
        var administrative = KnowledgeOperationalRead.AdministrativeContext(requestContext);
        var callerScope = KnowledgeOperationalRead.AdministrativeScope(requestContext);
        var context = administrative ?? RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsRead, cancellationToken);
        var workspace = ResourceScopeRef.Workspace(context.WorkspaceId);
        StoredResource<KnowledgeProjectionResource> stored;
        using (administrative is null ? null : requestScopes.Push(context))
            stored = await InWorkspaceAsync(() => store.GetExactAsync<KnowledgeProjectionResource>(ScopedResourceAddress.Create(
                workspace, @namespace, KnowledgeResourceKinds.KnowledgeProjection, id),
                cancellationToken)) ?? throw Error("knowledge_projection_not_found", $"Knowledge projection '{id}' was not found.");
        return await AuthorizeDeliveryAsync(stored, context, callerScope, cancellationToken);
    }

    private async Task<StoredResource<KnowledgeProjectionResource>> AuthorizeDeliveryAsync(
        StoredResource<KnowledgeProjectionResource> stored, RequestContext context, ResourceScopeRef? callerScope, CancellationToken ct)
    {
        var projection = stored.Value;
        if ((projection.Projection is not null || projection.StructuredOutput is not null)
            && (projection.CreatedBy != context.PrincipalId || projection.LogicalScopeRef != callerScope))
            throw Error("projection_access_denied", "The Projection run is unavailable to this caller.");
        if (projection.Inputs.Count == 0 && projection.Manifest is { Artifacts.Count: > 0 })
            throw Error("projection_access_denied", "The original Projection inputs cannot be authorized.");
        foreach (var evidence in projection.Inputs)
            await inputs.AuthorizeDeliveryAsync(callerScope ?? ResourceScopeRef.Workspace(context.WorkspaceId), evidence, ct);
        using var workspace = requestScopes.Push(context);
        var state = await ReadOutputLifecycleAsync(store, projection, ct);
        if (state == KnowledgeSnapshotLifecycleState.Unavailable)
            throw Error("projection_access_denied", "The exact Projection output history is unavailable.");
        return state is { } lifecycle ? WithoutOutput(lifecycle) : stored;

        StoredResource<KnowledgeProjectionResource> WithoutOutput(KnowledgeSnapshotLifecycleState state) =>
            stored with
            {
                Value = projection with
                {
                    Manifest = null,
                    Inputs = projection.Inputs.Select(WithoutInlineContent).ToArray(),
                    OutputLifecycleState = state
                }
            };
    }

    public static async Task<KnowledgeSnapshotLifecycleState?> ReadOutputLifecycleAsync(
        IResourceStore store, KnowledgeProjectionResource projection, CancellationToken ct)
    {
        if (projection.State != KnowledgeProjectionState.Succeeded || projection.SnapshotName is not { } name)
            return null;
        if (projection.WorkspaceId == Guid.Empty) return KnowledgeSnapshotLifecycleState.Unavailable;
        var scope = ResourceScopeRef.Workspace(projection.WorkspaceId);
        if (projection.ScopeRef != scope) return KnowledgeSnapshotLifecycleState.Unavailable;
        var partition = HistoryAddress(projection);
        var address = partition ?? KnowledgeSnapshotService.DefaultHistoryAddress(scope, projection.KnowledgeSourceNamespace, projection.KnowledgeSourceUid);
        var observed = (await store.GetExactAsync<KnowledgeSnapshotObservedResource>(address, ct))?.Value;
        var snapshot = (await store.GetExactAsync<KnowledgeSnapshotResource>(
            new(scope, projection.Namespace, KnowledgeResourceKinds.KnowledgeSnapshot, name), ct))?.Value;
        if (observed is null || snapshot is null || snapshot.ProjectionUid != projection.Uid
            || snapshot.PublicationPartition != partition || observed.KnowledgeSourceUid != projection.KnowledgeSourceUid)
            return KnowledgeSnapshotLifecycleState.Unavailable;
        if (observed.RetiredSnapshots.ContainsKey(snapshot.Uid))
            return KnowledgeSnapshotLifecycleState.Retired;
        if (observed.RetiringSnapshots.Contains(snapshot.Uid) || observed.RetirementPendingSnapshots.Contains(snapshot.Uid))
            return KnowledgeSnapshotLifecycleState.Retiring;
        return null;
    }

    public static ScopedResourceAddress? HistoryAddress(KnowledgeProjectionResource run)
    {
        if ((run.KnowledgeSourceScopeRef ?? run.Projection?.Address.ScopeRef) is not { } owner
            || run.WorkspaceId == Guid.Empty || run.CreatedBy == Guid.Empty)
            return null;
        var scope = ResourceScopeRef.Workspace(run.WorkspaceId);
        if (run.ScopeRef != scope) return null;
        var source = new ScopedResourceAddress(owner, run.KnowledgeSourceNamespace, ProjectionKinds.Projection, run.KnowledgeSourceName);
        if (run.StructuredOutput is { } output)
            return StructuredHistoryAddress(scope, source, run.KnowledgeSourceUid, run.LogicalScopeRef, run.CreatedBy, output.Destination, output.EntitySetUid);
        return run.DestinationEvidence is { } evidence ? StructuredHistoryAddress(scope, source, run.KnowledgeSourceUid,
            run.LogicalScopeRef, run.CreatedBy, new(evidence.Address, evidence.StoreUid, evidence.ModelRevisionUid), evidence.EntitySetUid) : null;
    }

    internal static ScopedResourceAddress StructuredHistoryAddress(ResourceScopeRef scope, ScopedResourceAddress source,
        Guid uid, ResourceScopeRef? logicalScope, Guid principal, StoreReference destination, Guid entitySetUid)
    {
        var partition = Hash(JsonSerializer.SerializeToElement(new
        {
            Address = source,
            Uid = uid,
            LogicalScopeRef = logicalScope,
            CreatedBy = principal,
            Destination = destination.Address,
            StoreUid = destination.Uid,
            destination.ModelRevisionUid,
            EntitySetUid = entitySetUid
        }));
        return new(scope, source.Namespace, KnowledgeResourceKinds.KnowledgeSnapshotObservedState, $"projection-state-{partition}");
    }

    private async Task<(List<KnowledgeProjectionInputEvidence> Inputs, List<KnowledgeProjectionInputIssue> Issues)> TransformAsync(
        ProjectionResource source,
        IReadOnlyList<KnowledgeProjectionInputEvidence> resolved,
        KnowledgeProjectionResource projection,
        RequestContext context,
        CancellationToken cancellationToken)
    {
        var result = new List<KnowledgeProjectionInputEvidence>(resolved.Count);
        var issues = new List<KnowledgeProjectionInputIssue>();
        foreach (var evidence in resolved)
        {
            var binding = source.Definition.DataSources.Single(value => value.Name == evidence.BindingName);
            var sequence = source.Composition?.InputCompositions.GetValueOrDefault(binding.Name);
            if (binding.TransformationFlow is null && sequence is null)
            {
                result.Add(evidence with { PreparedArtifacts = evidence.AcquiredArtifacts });
                continue;
            }
            try
            {
                var pinned = sequence is not null ? CompositionBinding(sequence, "artifact.sequence/v1")
                    : source.Composition?.TransformationFlows.GetValueOrDefault(binding.Name)
                    ?? throw Error("knowledge_projection_dependency_missing",
                        $"Binding '{binding.Name}' has no exact transformation Flow pin.");
                var flow = await ResolveFlowAsync(pinned,
                    sequence is null ? KnowledgeFlowContracts.ArtifactTransformation : "artifact.sequence/v1", "transformation", cancellationToken);
                var runId = TransformationRunId(projection.Name, binding.Name);
                var input = JsonSerializer.SerializeToElement(new KnowledgeArtifactTransformationInput
                {
                    BindingName = binding.Name,
                    DataSource = evidence,
                    Artifacts = evidence.AcquiredArtifacts,
                    Configuration = binding.Configuration.Clone(),
                    Caller = new(context.PrincipalId, context.TenantId, context.WorkspaceId),
                    CorrelationId = projection.CorrelationId,
                    TransformationId = $"{source.Name}:{binding.Name}:{evidence.AcquisitionId}"
                }, FlowContractJsonOptions);
                if (sequence is not null) input = JsonSerializer.SerializeToElement(new KnowledgeProjectionManifest { Artifacts = evidence.AcquiredArtifacts }, FlowContractJsonOptions);
                var run = await flowRuns.ExecuteAsync(new(runId, flow, input, context.PrincipalId.ToString("D"),
                    projection.CorrelationId, context.TenantId, context.WorkspaceId, context.PrincipalId)
                {
                    LogicalScopeRef = KnowledgeOperationalRead.AdministrativeScope(requestContext),
                    PayloadOwner = projection.Address,
                    VerifiedOrigin = projection.VerifiedOrigin,
                    Parent = ParentFor(projection, KnowledgeProjectionStage.Transformation),
                    TransientPayloads = evidence.DirectInput is not null,
                    Compositions = sequence?.Receipt?.Bindings ?? new Dictionary<string, IReadOnlyList<FlowCompositionCall>>()
                }, cancellationToken);
                if (run.State != KnowledgeProjectionState.Succeeded)
                    throw Error(run.ErrorCode ?? "knowledge_projection_transformation_failed",
                        $"Transformation for binding '{binding.Name}' failed: {run.ErrorMessage ?? run.State.ToString()}.");
                var manifest = ParseManifest(run.Output, $"transformation '{binding.Name}'");
                await InWorkspaceAsync(() => artifactReferences.ValidateAsync(context.WorkspaceId, manifest.Artifacts, cancellationToken));
                result.Add(evidence with
                {
                    TransformationFlow = flow,
                    TransformationFlowRunId = run.RunId,
                    TransformationComposition = sequence,
                    PreparedArtifacts = manifest.Artifacts
                });
            }
            catch (KnowledgeProjectionException exception) when (!binding.Required)
            {
                issues.Add(new(binding.Name, exception.Code, exception.Message));
            }
        }
        return (result, issues);
    }

    private static IReadOnlyList<KnowledgeProjectionInputEvidence> RetainedEvidence(IEnumerable<KnowledgeProjectionInputEvidence> values) =>
        values.Select(value => value.DirectInput is null ? value : WithoutInlineContent(value)).ToArray();

    private static string TransformationRunId(string projectionId, string name) =>
        "flowrun-transform-" + Hash(JsonSerializer.SerializeToElement(new { projectionId, Name = name }))[..32];

    private static KnowledgeProjectionInputEvidence WithoutInlineContent(KnowledgeProjectionInputEvidence evidence) =>
        evidence with
        {
            AcquiredArtifacts = evidence.AcquiredArtifacts.Select(artifact => artifact with { ContentBase64 = null }).ToArray(),
            PreparedArtifacts = evidence.PreparedArtifacts.Select(artifact => artifact with { ContentBase64 = null }).ToArray()
        };

    private static ResolvedKnowledgeFlowBinding CompositionBinding(ResolvedFlowComposition plan, string contract) =>
        new(plan.Orchestration.ResourceId, plan.Orchestration.Namespace ?? ResourceNamespace.Default,
            plan.Orchestration.Version!, false, plan.InputSchema, plan.OutputSchema, contract, DefinitionHash: plan.Orchestration.DefinitionHash)
        { ScopeRef = plan.Orchestration.ScopeRef };

    private async Task<ResolvedKnowledgeFlowBinding> ResolveFlowAsync(
        ResolvedKnowledgeFlowBinding resolved,
        string requiredContract,
        string role,
        CancellationToken cancellationToken)
    {
        try { await flows.ValidatePinnedAsync(resolved, cancellationToken); }
        catch (KnowledgeSourceValidationException exception)
        { throw Error(exception.Code, exception.Message, exception); }
        if (!string.Equals(resolved.Contract, requiredContract, StringComparison.Ordinal))
            throw Error($"knowledge_projection_{role}_contract_invalid",
                $"Flow '{resolved.Namespace}/{resolved.Name}:{resolved.Version}' must declare flow.contract '{requiredContract}'.");
        RequireContract(resolved, role, requiredContract);
        return resolved;
    }

    private sealed class PublicationProgress(TimeProvider clock) : IProgress<(int Processed, int Total)>
    {
        private FlowOperationProgress? latest;

        public void Report((int Processed, int Total) value) =>
            Interlocked.Exchange(ref latest, new FlowOperationProgress("Active", 1, clock.GetUtcNow())
            { ProcessedItems = value.Processed, TotalItems = value.Total });

        public FlowOperationProgress? Take() => Interlocked.Exchange(ref latest, null);
    }

    private async Task<StoredResource<KnowledgeSnapshotResource>> PublishWithProgressAsync(ProjectionResource source,
        KnowledgeProjectionResource projection, KnowledgeProjectionManifest manifest, RequestContext context, CancellationToken token)
    {
        if (projection.OrchestrationFlowRunId is null || projection.StructuredOutput is null)
            return await PublishSnapshotAsync(source, projection, manifest, context, null, token);
        var progress = new PublicationProgress(timeProvider);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var publication = PublishSnapshotAsync(source, projection, manifest, context, progress, operation.Token);
        async Task FlushAsync()
        {
            if (progress.Take() is { } update)
                await ReportStageAsync(projection, KnowledgeProjectionStage.Publication, FlowStepRunStatus.Running,
                    token, progress: update);
        }
        try
        {
            while (await Task.WhenAny(publication, Task.Delay(TimeSpan.FromMilliseconds(400), timeProvider, token)) != publication)
            {
                token.ThrowIfCancellationRequested();
                await FlushAsync();
            }
            await FlushAsync();
            return await publication;
        }
        catch
        {
            await operation.CancelAsync();
            try { await publication; }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
            throw;
        }
    }

    private async Task<StoredResource<KnowledgeSnapshotResource>> PublishSnapshotAsync(
        ProjectionResource source,
        KnowledgeProjectionResource projection,
        KnowledgeProjectionManifest manifest,
        RequestContext context,
        IProgress<(int Processed, int Total)>? progress,
        CancellationToken cancellationToken)
    {
        var consumer = projection.LogicalScopeRef ?? ResourceScopeRef.Workspace(context.WorkspaceId);
        await RequireFeedAsync(projection.KnowledgeVersion, source.Uid, consumer, cancellationToken);
        var ids = manifest.Artifacts.Where(value => value.Kind != KnowledgeArtifactKind.Inline).Select(value => value.ArtifactId).ToArray();
        var evidence = await InWorkspaceAsync(() => artifacts.ResolveAsync(context.WorkspaceId, ids, cancellationToken));
        var byId = manifest.Artifacts.ToDictionary(value => value.ArtifactId, StringComparer.Ordinal);
        IReadOnlyList<KnowledgeSnapshotArtifact> normalized = evidence.Select(value =>
        {
            var declared = byId[value.ArtifactId];
            if (!string.IsNullOrWhiteSpace(declared.Digest) && !SameDigest(declared.Digest, value.Sha256))
                throw Error("knowledge_projection_artifact_integrity_invalid",
                    $"Artifact '{value.ArtifactId}' does not match its declared digest.");
            return new KnowledgeSnapshotArtifact
            {
                Contribution = KnowledgeContributions.ForPublication(source.Uid, projection, declared),
                ArtifactId = value.ArtifactId,
                DataContract = value.DataContract ?? declared.DataContract,
                RecordContract = value.RecordContract ?? declared.RecordContract,
                Content = value.Content,
                BorrowedPublication = value.Content?.Store is not null,
                ProducerFlowRunId = value.ProducerFlowRunId,
                ProducerFlowStepId = value.ProducerFlowStepId,
                StorageFlowRunId = value.StorageFlowRunId,
                MediaType = value.MediaType,
                Length = value.Length,
                Sha256 = value.Sha256,
                Provenance = new Dictionary<string, string>(value.Provenance, StringComparer.Ordinal)
            };
        }).ToArray();
        KnowledgePublicationLimitWarning? warning = null;
        if (source.Definition.ProtectedFragments is not null &&
            (projection.Output is null || projection.StructuredOutput is not null || normalized.Any(a => a.BorrowedPublication)))
            throw Error("knowledge_protection_unsupported", "Protected fragments require owned JSON record output.");
        if (projection.Output is not null || projection.StructuredOutput is not null)
        {
            var retained = normalized.Where(artifact => artifact.BorrowedPublication).ToArray();
            if (projection.DestinationEvidence is { } destination && retained.Any(artifact =>
                artifact.Content?.Store is not { } item || item.Address != destination.Address
                    || item.StoreUid != destination.StoreUid || item.EntitySetUid != destination.EntitySetUid
                    || item.ModelRevisionUid != destination.ModelRevisionUid))
                throw Error("projection_destination_mismatch", "The borrowed publication belongs to a different Store destination.");
            var retainedIds = retained.Select(artifact => artifact.ArtifactId).ToHashSet(StringComparer.Ordinal);
            var unpublished = manifest.Artifacts.Where(artifact => !retainedIds.Contains(artifact.ArtifactId)).ToArray();
            normalized = retained;
            if (unpublished.Length != 0)
            {
                var publishedOutput = await outputPublisher.PublishAsync(source, projection,
                    manifest with { Artifacts = unpublished }, progress, cancellationToken);
                normalized = [.. retained, .. publishedOutput.Artifacts];
                if (source.Definition.ProtectedFragments is not null &&
                    (normalized.Count != manifest.Artifacts.Count || normalized.Any(a => a.ProtectedFragments is null)))
                    throw Error("knowledge_protection_incomplete", "The protected publication is incomplete.");
                warning = publishedOutput.Warning;
            }
        }
        else if (manifest.Artifacts.Any(value => value.Kind == KnowledgeArtifactKind.Inline))
            throw Error("knowledge_output_required", "Inline content requires a retained output Storage.");
        var hash = Hash(JsonSerializer.SerializeToElement(new
        {
            projection = new { projection.Uid, projection.Name, projection.ProjectionFlowRunId },
            source = new { source.Uid, source.Generation },
            inputs = projection.Inputs,
            flow = new { projection.ProjectionFlow.Name, projection.ProjectionFlow.Namespace, projection.ProjectionFlow.Version },
            artifacts = normalized.Select(value => new { value.ArtifactId, value.Sha256 }).ToArray()
        }));
        var name = $"snapshot-{hash[..32]}";
        var scopeRef = ResourceScopeRef.Workspace(context.WorkspaceId);
        var address = ScopedResourceAddress.Create(scopeRef, source.Namespace, KnowledgeResourceKinds.KnowledgeSnapshot, name);
        var existing = await InWorkspaceAsync(() => store.GetExactAsync<KnowledgeSnapshotResource>(address, cancellationToken));
        var release = await RequireFeedAsync(projection.KnowledgeVersion, source.Uid, consumer, cancellationToken);
        if (existing is not null)
        {
            if (existing.Value.KnowledgeVersion != projection.KnowledgeVersion || existing.Value.ProjectionUid != projection.Uid)
                throw Error("knowledge_snapshot_immutable_conflict", "The retained Snapshot has different production evidence.");
            return existing;
        }
        var snapshot = new KnowledgeSnapshotResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSnapshot,
            Metadata = new() { Name = name, Namespace = source.Namespace },
            ScopeRef = scopeRef,
            Generation = 1,
            Status = new() { ProvisioningState = ProvisioningState.Succeeded },
            KnowledgeSourceUid = source.Uid,
            KnowledgeSourceScopeRef = source.ScopeRef,
            KnowledgeSourceName = source.Name,
            KnowledgeSourceNamespace = source.Namespace,
            KnowledgeSourceGeneration = source.Generation,
            RequestHash = hash,
            PublishedAt = timeProvider.GetUtcNow(),
            PublishedBy = context.PrincipalId,
            KnowledgeVersion = projection.KnowledgeVersion,
            ProducingVersion = release?.Version,
            KnowledgeUid = release?.KnowledgeUid,
            PublicationPartition = HistoryAddress(projection),
            LogicalScopeRef = projection.LogicalScopeRef,
            ProjectionId = projection.Name,
            ProjectionUid = projection.Uid,
            ProjectionFlow = projection.ProjectionFlow,
            ProjectionFlowRunId = projection.ProjectionFlowRunId,
            OrchestrationFlowRunId = projection.OrchestrationFlowRunId,
            PublicationWarning = warning,
            ProjectionInputs = projection.Inputs.Select(WithoutInlineContent).ToArray(),
            RetrievalFlow = projection.RetrievalFlow,
            Artifacts = normalized
        };
        try { return await InWorkspaceAsync(() => store.CreateImmutableAsync(snapshot, cancellationToken)); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw Error("knowledge_projection_publication_pending",
                "The sealed output is retained; Snapshot creation will resume with the same request identity.", exception);
        }
    }

    private async Task SaveObservedAsync(ScopedResourceAddress address, Guid sourceUid,
        KnowledgeSnapshotResource snapshot, CancellationToken cancellationToken)
    {
        var scopeRef = address.ScopeRef;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var release = await RequireFeedAsync(snapshot.KnowledgeVersion, sourceUid, snapshot.LogicalScopeRef ?? scopeRef, cancellationToken);
            var current = await InWorkspaceAsync(() => store.GetExactAsync<KnowledgeSnapshotObservedResource>(address, cancellationToken));
            var preserveActive = false;
            if (current?.Value.LastProjectionId is { } priorId && priorId != snapshot.ProjectionId)
            {
                var prior = await InWorkspaceAsync(() => store.GetExactAsync<KnowledgeProjectionResource>(
                    ScopedResourceAddress.Create(scopeRef, address.Namespace, KnowledgeResourceKinds.KnowledgeProjection, priorId), cancellationToken));
                var incoming = await InWorkspaceAsync(() => store.GetExactAsync<KnowledgeProjectionResource>(
                    ScopedResourceAddress.Create(scopeRef, address.Namespace, KnowledgeResourceKinds.KnowledgeProjection, snapshot.ProjectionId), cancellationToken));
                if (prior is not null && incoming is not null && AcceptedLater(prior.Value, incoming.Value))
                {
                    // Another major may already have published. Never displace its newer operational head.
                    if (!await CanAdvanceMajorAsync(current.Value, release, incoming.Value, cancellationToken)) return;
                    preserveActive = true;
                }
            }
            if (current?.Value.RetiringSnapshots.Contains(snapshot.Uid) == true || current?.Value.RetiredSnapshots.ContainsKey(snapshot.Uid) == true)
                throw Error("knowledge_snapshot_content_retired", "The selected Snapshot content has been retired.");
            var heads = KnowledgeSnapshotQueryService.WithHead(current?.Value, snapshot, release);
            var observed = preserveActive ? current!.Value with
            {
                Generation = checked(current.Value.Generation + 1),
                KnowledgeHeads = heads
            } : new KnowledgeSnapshotObservedResource
            {
                KnowledgeHeads = heads,
                RetiringSnapshots = current?.Value.RetiringSnapshots ?? [],
                RetiredSnapshots = current?.Value.RetiredSnapshots ?? new Dictionary<Guid, DateTimeOffset>(),
                RetirementPendingSnapshots = current?.Value.RetirementPendingSnapshots ?? [],
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeResourceKinds.KnowledgeSnapshotObservedState,
                Metadata = new() { Name = address.Name, Namespace = address.Namespace },
                ScopeRef = scopeRef,
                Uid = current?.Value.Uid ?? Guid.Empty,
                Generation = current is null ? 1 : checked(current.Value.Generation + 1),
                Status = new() { ProvisioningState = ProvisioningState.Succeeded },
                KnowledgeSourceUid = sourceUid,
                ActiveSnapshotName = snapshot.Name,
                ActiveSnapshotUid = snapshot.Uid,
                LastProjectionId = snapshot.ProjectionId,
                LastPublishedAt = snapshot.PublishedAt,
                LastAttemptAt = timeProvider.GetUtcNow()
            };
            try
            {
                _ = await InWorkspaceAsync(() => store.PutExactAsync(scopeRef, observed, current?.ETag, current is null, cancellationToken));
                return;
            }
            catch (ResourceConcurrencyException) when (attempt < 2) { }
        }
        throw Error("knowledge_projection_activation_conflict", "The active Knowledge Snapshot changed concurrently.");
    }

    private static KnowledgeProjectionManifest ParseManifest(JsonElement? output, string role)
    {
        if (output is null || output.Value.ValueKind != JsonValueKind.Object
            || !output.Value.TryGetProperty("artifacts", out var artifacts) || artifacts.ValueKind != JsonValueKind.Array)
            throw Error("knowledge_projection_manifest_invalid", $"The {role} Flow output must contain an artifacts array.");
        var entries = artifacts.EnumerateArray().ToArray();
        if (entries.Length is < 1 or > MaximumArtifacts)
            throw Error("knowledge_projection_manifest_invalid", $"The {role} Flow must emit 1 to {MaximumArtifacts} artifacts.");
        var result = new List<KnowledgeProjectionArtifact>(entries.Length);
        foreach (var entry in entries)
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("artifactId", out var id) || id.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(id.GetString()))
                throw Error("knowledge_projection_manifest_invalid", $"Every {role} artifact requires artifactId.");
            var kind = ParseEnum<KnowledgeArtifactKind>(entry, "kind", role);
            var disposition = ParseEnum<KnowledgeArtifactDisposition>(entry, "disposition", role);
            result.Add(new()
            {
                ArtifactId = id.GetString()!,
                Kind = kind,
                Disposition = disposition,
                Name = Optional(entry, "name"),
                MediaType = Optional(entry, "mediaType"),
                Digest = Optional(entry, "digest"),
                ContentBase64 = Optional(entry, "contentBase64"),
                Provenance = entry.TryGetProperty("provenance", out var provenance) && provenance.ValueKind == JsonValueKind.Object
                    ? provenance.Deserialize<Dictionary<string, string>>(FlowContractJsonOptions) ?? [] : new Dictionary<string, string>(),
                DataContract = entry.TryGetProperty("dataContract", out var contract) && contract.ValueKind == JsonValueKind.Object ? contract.Deserialize<ResolvedDataContract>(FlowContractJsonOptions) : null,
                RecordContract = entry.TryGetProperty("recordContract", out var record) && record.ValueKind == JsonValueKind.Object ? record.Deserialize<ResolvedDataContract>(FlowContractJsonOptions) : null
            });
        }
        if (result.Select(value => value.ArtifactId).Distinct(StringComparer.Ordinal).Count() != result.Count)
            throw Error("knowledge_projection_manifest_invalid", "Output content identities must be unique.");
        return new() { Artifacts = result };
    }

    private static T ParseEnum<T>(JsonElement value, string name, string role) where T : struct
        => value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            && Enum.TryParse<T>(property.GetString(), true, out var parsed)
            ? parsed
            : throw Error("knowledge_projection_manifest_invalid", $"Every {role} artifact requires a valid {name}.");
    private static string? Optional(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    private static JsonSerializerOptions CreateFlowContractJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private static void RequireContract(
        ResolvedKnowledgeFlowBinding flow,
        string role,
        string requiredContract)
    {
        RequireObject(flow.InputSchema, role, "input");
        RequireObject(flow.OutputSchema, role, "output");
        var requiredOutputs = requiredContract == KnowledgeFlowContracts.Retrieval
            ? new[] { "items", "citations" }
            : ["artifacts"];
        if (flow.OutputSchema is not { } output)
            throw Error("knowledge_projection_contract_invalid", $"The {role} Flow output schema is required.");
        foreach (var property in requiredOutputs)
            if (!HasRequiredProperty(output, property))
                throw Error("knowledge_projection_contract_invalid",
                    $"The {role} Flow output schema must require '{property}'.");
    }

    private static void RequireObject(JsonElement? schema, string role, string direction)
    {
        if (schema is not { ValueKind: JsonValueKind.Object }
            || !schema.Value.TryGetProperty("type", out var type) || type.GetString() != "object")
            throw Error("knowledge_projection_contract_invalid", $"The {role} Flow {direction} schema must be an object.");
    }

    private static bool HasRequiredProperty(JsonElement schema, string name) =>
        schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
        && properties.TryGetProperty(name, out _)
        && schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
        && required.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == name);

    private static void ValidateParameters(JsonElement parameters)
    {
        if (parameters.ValueKind is not JsonValueKind.Object and not JsonValueKind.Null)
            throw Error("knowledge_projection_parameters_invalid", "Projection parameters must be a JSON object.");
        if (Encoding.UTF8.GetByteCount(parameters.GetRawText()) > MaximumParametersBytes)
            throw Error("knowledge_projection_parameters_too_large", $"Projection parameters cannot exceed {MaximumParametersBytes} bytes.");
    }

    private Task InWorkspaceAsync(Func<Task> action) => InWorkspaceAsync(async () => { await action(); return true; });

    private async Task<T> InWorkspaceAsync<T>(Func<Task<T>> action)
    {
        if (requestContext.AccessMode == ControlPlaneAccessMode.System) return await action();
        using var workspace = requestScopes.Push(RequireContext());
        return await action();
    }

    private RequestContext RequireContext() => KnowledgeOperationalRead.AdministrativeContext(requestContext) ?? (requestContext.IsInitialized
        ? requestContext.Current
        : throw Error("knowledge_projection_context_required", "A Workspace request context is required."));
    private static bool SameDigest(string left, string right) => string.Equals(
        left.Replace("sha256:", string.Empty, StringComparison.OrdinalIgnoreCase),
        right.Replace("sha256:", string.Empty, StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase);
    private static string Hash(JsonElement value) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(value.GetRawText())));
    private static KnowledgeProjectionException Error(string code, string message, Exception? inner = null) =>
        new(code, message, inner);
}
