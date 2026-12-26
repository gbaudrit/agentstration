using System.Text.Json;
using Agentstration.Artifacts.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Flows;

public sealed class KnowledgeFlowResolver(FlowService flows) : IKnowledgeFlowResolver
{
    public async Task<ResolvedKnowledgeFlowBinding> ResolveAsync(
        ResourceScopeRef scopeRef,
        ResourceNamespace ownerNamespace,
        KnowledgeFlowTarget target,
        CancellationToken cancellationToken)
    {
        var flowNamespace = target.Namespace ?? ownerNamespace;
        var reference = new FlowReference(new FlowId(target.Name, flowNamespace), target.Version, target.UseActiveVersion, flowNamespace, target.ScopeRef);
        try
        {
            var resolved = await flows.ResolveAsync(scopeRef, reference, ownerNamespace, cancellationToken);
            return new(
                resolved.FlowId.Value,
                resolved.FlowId.Namespace,
                resolved.Version,
                target.UseActiveVersion,
                resolved.Graph?.InputSchema?.Clone(),
                resolved.Graph?.OutputSchema?.Clone(),
                resolved.Metadata.GetValueOrDefault(FlowMetadataKeys.Contract),
                Capabilities(resolved.Metadata.GetValueOrDefault(KnowledgeFlowContracts.CapabilitiesMetadataKey)),
                resolved.DefinitionHash ?? (resolved.Graph is null
                    ? FlowDefinitionHash.Compute(resolved.Definition)
                    : FlowDefinitionHash.Compute(resolved.Graph)))
            {
                ScopeRef = resolved.ScopeRef
            };
        }
        catch (Exception exception) when (exception is FlowNotFoundException or FlowValidationException or ArgumentException)
        {
            throw new KnowledgeSourceValidationException("knowledge_source_flow_unavailable",
                $"Flow binding '{flowNamespace}/{target.Name}' is not available as a published version: {exception.Message}");
        }
    }

    public async Task ValidatePinnedAsync(
        ResolvedKnowledgeFlowBinding binding,
        CancellationToken cancellationToken)
    {
        var scopeRef = binding.ScopeRef
            ?? throw new KnowledgeSourceValidationException("knowledge_source_flow_scope_missing",
                $"Pinned Flow '{binding.Namespace}/{binding.Name}:{binding.Version}' has no ownership scope.");
        var stored = await flows.GetVersionExactAsync(scopeRef,
            new FlowId(binding.Name, binding.Namespace), binding.Version, cancellationToken)
            ?? throw new KnowledgeSourceValidationException("knowledge_source_flow_stale",
                $"Pinned Flow '{scopeRef}/{binding.Namespace}/{binding.Name}:{binding.Version}' no longer exists.");
        var hash = stored.Value.DefinitionHash ?? (stored.Value.Graph is null
            ? FlowDefinitionHash.Compute(stored.Value.Definition)
            : FlowDefinitionHash.Compute(stored.Value.Graph));
        if (string.IsNullOrWhiteSpace(binding.DefinitionHash)
            || !string.Equals(hash, binding.DefinitionHash, StringComparison.Ordinal))
            throw new KnowledgeSourceValidationException("knowledge_source_flow_stale",
                $"Pinned Flow '{scopeRef}/{binding.Namespace}/{binding.Name}:{binding.Version}' no longer matches its integrity evidence.");
    }

    private static IReadOnlyList<string>? Capabilities(string? value) => string.IsNullOrWhiteSpace(value)
        ? null
        : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed class KnowledgeRetrievalFlowGateway(FlowRunService runs) : IKnowledgeRetrievalFlowGateway
{
    public async Task<KnowledgeRetrievalFlowResult> ExecuteAsync(
        KnowledgeRetrievalFlowRequest request,
        CancellationToken cancellationToken)
    {
        var evidence = request.ExecutionContext?.VerifiedOrigin;
        if (request.Origin is KnowledgeRetrievalInvocationOrigin.Agent or KnowledgeRetrievalInvocationOrigin.Flow
            && evidence is not { IsValid: true })
            throw new KnowledgeRetrievalException("knowledge_retrieval_origin_missing", "The calling execution has no verified origin.");
        var scope = new FlowRunScope(request.TenantId, new WorkspaceId(request.WorkspaceId), request.PrincipalId)
        { LogicalScopeRef = request.LogicalScopeRef, Delegation = evidence?.Delegation };
        var origin = request.Origin switch
        {
            KnowledgeRetrievalInvocationOrigin.Tool => FlowInvocationOrigin.Mcp,
            KnowledgeRetrievalInvocationOrigin.Mcp => FlowInvocationOrigin.Mcp,
            KnowledgeRetrievalInvocationOrigin.Flow => FlowInvocationOrigin.Mcp,
            KnowledgeRetrievalInvocationOrigin.Agent => FlowInvocationOrigin.Agent,
            _ => FlowInvocationOrigin.Api
        };
        try
        {
            var stored = await runs.EnsureRootAsync(new EnsureRootFlowRunCommand(
                request.RunId,
                new FlowId(request.Flow.Name, request.Flow.Namespace),
                request.Flow.Version,
                "local",
                request.Origin == KnowledgeRetrievalInvocationOrigin.Flow ? FlowRunTrigger.Flow : FlowRunTrigger.Api,
                origin,
                request.CallerId,
                request.ExecutionContext?.ToolInvocationId ?? request.ExecutionContext?.ToolCallId,
                request.RunId,
                request.CorrelationId,
                request.Input,
                $"knowledge-retrieval:{request.RunId}",
                request.Flow.UsesActiveVersion,
                request.ExecutionContext?.FlowRunId,
                null,
                null,
                null,
                scope)
            {
                DefinitionScopeRef = request.Flow.ScopeRef,
                VerifiedOrigin = evidence,
                SecretInputs = request.ExecutionContext?.SecretInputs ?? [],
                TransientPayloads = request.ExecutionContext?.TransientPayloads == true
            }, cancellationToken);
            if (evidence is not null && !ExecutionOriginEvidence.SameInvocation(
                stored.Value.VerifiedOrigin, evidence.WithCurrentContext(LogicalContextKind.FlowRun, stored.Value.Id)))
                throw new KnowledgeRetrievalException("knowledge_retrieval_origin_changed", "The accepted retrieval execution has different origin or delegation evidence.");
            var completed = await AwaitCompletionAsync(stored.Value.Id, scope, cancellationToken);
            if (completed.Value.Status != FlowRunStatus.Succeeded)
                throw new KnowledgeRetrievalException(
                    completed.Value.Status == FlowRunStatus.WaitingForInput
                        ? "knowledge_retrieval_input_required"
                        : "knowledge_retrieval_execution_failed",
                    completed.Value.Error?.Message
                    ?? $"Retrieval Flow Run ended with status '{completed.Value.Status}'.");
            if (completed.Value.Output is null)
                throw new KnowledgeRetrievalException("knowledge_retrieval_output_missing",
                    "The retrieval Flow returned no output.");
            return new(completed.Value.Id, completed.Value.Output.Value.Clone());
        }
        catch (KnowledgeRetrievalException) { throw; }
        catch (Exception exception) when (exception is FlowValidationException or FlowNotFoundException)
        {
            throw new KnowledgeRetrievalException("knowledge_retrieval_flow_rejected", exception.Message, exception);
        }
    }

    private async Task<StoredFlowRun> AwaitCompletionAsync(
        string runId,
        FlowRunScope scope,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stored = await runs.GetAsync(runId, scope, cancellationToken)
                ?? throw new KnowledgeRetrievalException("knowledge_retrieval_flow_run_missing",
                    "The retrieval Flow Run could not be reloaded.");
            if (stored.Value.Status.IsTerminal() || stored.Value.Status == FlowRunStatus.WaitingForInput)
                return stored;
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }
}

public sealed class KnowledgeFlowActivationGuard : IFlowVersionActivationGuard
{
    public Task ValidateActivationAsync(WorkspaceId workspaceId, FlowVersion version, CancellationToken cancellationToken)
    {
        _ = workspaceId;
        cancellationToken.ThrowIfCancellationRequested();
        if (!version.Metadata.TryGetValue(FlowMetadataKeys.Contract, out var contract))
            return Task.CompletedTask;
        if (!contract.StartsWith("knowledge.", StringComparison.Ordinal))
            return Task.CompletedTask;
        if (string.Equals(contract, KnowledgeFlowContracts.Retrieval, StringComparison.Ordinal))
        {
            ValidateRetrieval(version);
            return Task.CompletedTask;
        }
        if (string.Equals(contract, KnowledgeFlowContracts.Projection, StringComparison.Ordinal))
        {
            RequireObjectSchema(version.Graph?.InputSchema, "input");
            RequireProperties(version.Graph!.InputSchema!.Value,
                ["knowledgeSourceId", "knowledgeSourceUid", "knowledgeSourceGeneration", "inputs", "artifacts",
                    "parameters", "caller", "correlationId", "projectionId"], "input");
            RequireObjectSchema(version.Graph.OutputSchema, "output");
            RequireProperties(version.Graph.OutputSchema!.Value, ["artifacts"], "output");
            return Task.CompletedTask;
        }
        throw new FlowValidationException("knowledge_flow_contract_unknown",
            $"Knowledge Flow contract '{contract}' is not supported.");
    }

    private static void ValidateRetrieval(FlowVersion version)
    {
        if (!version.Metadata.TryGetValue(KnowledgeFlowContracts.CapabilitiesMetadataKey, out var declared))
            throw new FlowValidationException("knowledge_retrieval_capabilities_required",
                "A retrieval Flow must declare at least one Knowledge capability.");
        var capabilities = declared.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var supported = new[] { KnowledgeFlowContracts.Search, KnowledgeFlowContracts.Query, KnowledgeFlowContracts.Read };
        if (capabilities.Length == 0
            || capabilities.Distinct(StringComparer.Ordinal).Count() != capabilities.Length
            || capabilities.Any(value => !supported.Contains(value, StringComparer.Ordinal)))
            throw new FlowValidationException("knowledge_retrieval_capabilities_invalid",
                "Retrieval capabilities must be distinct supported Knowledge capability identifiers.");
        RequireObjectSchema(version.Graph?.InputSchema, "input");
        RequireProperties(version.Graph!.InputSchema!.Value,
            ["knowledgeSourceId", "knowledgeSourceUid", "knowledgeSourceGeneration", "operation",
                "snapshot", "request", "caller", "correlationId", "retrievalId"], "input");
        RequireObjectSchema(version.Graph.OutputSchema, "output");
        RequireProperties(version.Graph.OutputSchema!.Value, ["items", "citations"], "output");
    }

    private static void RequireObjectSchema(JsonElement? schema, string direction)
    {
        if (schema is not { ValueKind: JsonValueKind.Object }
            || !schema.Value.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String
            || type.GetString() != "object")
            throw Invalid(direction, "must be an object schema");
    }

    private static void RequireProperties(JsonElement schema, IReadOnlyList<string> names, string direction)
    {
        if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object
            || !schema.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array)
            throw Invalid(direction, "must declare properties and required arrays");
        var requiredNames = required.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var name in names)
            if (!properties.TryGetProperty(name, out _) || !requiredNames.Contains(name))
                throw Invalid(direction, $"must require property '{name}'");
    }

    private static FlowValidationException Invalid(string direction, string detail) =>
        new("knowledge_flow_contract_invalid", $"The Knowledge Flow {direction} schema {detail}.");
}

public sealed class ArtifactTransformationFlowActivationGuard : IFlowVersionActivationGuard
{
    public Task ValidateActivationAsync(WorkspaceId workspaceId, FlowVersion version, CancellationToken cancellationToken)
    {
        _ = workspaceId;
        cancellationToken.ThrowIfCancellationRequested();
        if (!version.Metadata.TryGetValue(FlowMetadataKeys.Contract, out var contract)
            || !string.Equals(contract, KnowledgeFlowContracts.ArtifactTransformation, StringComparison.Ordinal))
            return Task.CompletedTask;
        Require(version.Graph?.InputSchema,
            ["bindingName", "dataSource", "artifacts", "configuration", "caller", "correlationId", "transformationId"],
            "input");
        Require(version.Graph?.OutputSchema, ["artifacts"], "output");
        return Task.CompletedTask;
    }

    private static void Require(JsonElement? schema, IReadOnlyList<string> names, string direction)
    {
        if (schema is not { ValueKind: JsonValueKind.Object }
            || !schema.Value.TryGetProperty("type", out var type) || type.GetString() != "object"
            || !schema.Value.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object
            || !schema.Value.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array)
            throw Invalid(direction, "must be an object schema with properties and required arrays");
        var requiredNames = required.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!).ToHashSet(StringComparer.Ordinal);
        foreach (var name in names)
            if (!properties.TryGetProperty(name, out _) || !requiredNames.Contains(name))
                throw Invalid(direction, $"must require property '{name}'");
    }

    private static FlowValidationException Invalid(string direction, string detail) =>
        new("artifact_transformation_contract_invalid",
            $"The {KnowledgeFlowContracts.ArtifactTransformation} {direction} schema {detail}.");
}

public sealed class KnowledgeArtifactReferenceValidator(IResourceStore store, Agentstration.Storage.StorageContentOptions? options = null)
    : IKnowledgeArtifactReferenceValidator
{
    public async Task ValidateAsync(
        Guid workspaceId,
        IReadOnlyList<KnowledgeProjectionArtifact> references,
        CancellationToken cancellationToken)
    {
        foreach (var reference in references)
        {
            try
            {
                var exists = reference.Kind switch
                {
                    KnowledgeArtifactKind.Inline => reference.ContentBase64 is { } encoded && encoded.Length <= (((options ?? new()).MaximumObjectBytes + 2L) / 3) * 4,
                    KnowledgeArtifactKind.Staged => await store.GetExactAsync<StagedArtifactResource>(ScopedResourceAddress.Create(
                        ResourceScopeRef.Workspace(workspaceId), ResourceNamespace.Default, ArtifactResourceKinds.StagedArtifact,
                        StagedArtifactId.Parse(reference.ArtifactId).ToString()), cancellationToken) is not null,
                    KnowledgeArtifactKind.Durable => await store.GetExactAsync<FlowRunArtifactResource>(ScopedResourceAddress.Create(
                        ResourceScopeRef.Workspace(workspaceId), ResourceNamespace.Default, ArtifactResourceKinds.FlowRunArtifact,
                        FlowRunArtifactId.Parse(reference.ArtifactId).ToString()), cancellationToken) is not null,
                    _ => false
                };
                if (!exists)
                    throw new KnowledgeProjectionException("knowledge_projection_artifact_not_found",
                        $"Artifact '{reference.ArtifactId}' was not found in Workspace '{workspaceId:D}'.");
            }
            catch (FormatException exception)
            {
                throw new KnowledgeProjectionException("knowledge_projection_artifact_invalid",
                    $"Artifact identity '{reference.ArtifactId}' is invalid: {exception.Message}");
            }
        }
    }
}

public sealed class KnowledgeSnapshotArtifactResolver(IResourceStore store)
    : IKnowledgeSnapshotArtifactResolver
{
    public async Task<IReadOnlyList<KnowledgeDurableArtifactEvidence>> ResolveAsync(
        Guid workspaceId,
        IReadOnlyList<string> artifactIds,
        CancellationToken cancellationToken)
    {
        var result = new List<KnowledgeDurableArtifactEvidence>(artifactIds.Count);
        foreach (var artifactId in artifactIds)
        {
            FlowRunArtifactId parsed;
            try { parsed = FlowRunArtifactId.Parse(artifactId); }
            catch (FormatException exception)
            {
                throw new KnowledgeSnapshotException("knowledge_snapshot_artifact_invalid",
                    $"FlowRunArtifact identity '{artifactId}' is invalid.", exception);
            }
            var artifact = await store.GetExactAsync<FlowRunArtifactResource>(ScopedResourceAddress.Create(
                ResourceScopeRef.Workspace(workspaceId), ResourceNamespace.Default,
                ArtifactResourceKinds.FlowRunArtifact, parsed.ToString()), cancellationToken);
            if (artifact is null || artifact.Value.WorkspaceId.Value != workspaceId)
                throw new KnowledgeSnapshotException("knowledge_snapshot_artifact_not_found",
                    $"FlowRunArtifact '{artifactId}' was not found in Workspace '{workspaceId:D}'.");
            result.Add(new(
                artifact.Value.ArtifactId.ToString(),
                artifact.Value.ProducerFlowRunId,
                artifact.Value.ProducerFlowStepId,
                artifact.Value.Receipt.StorageFlowRunId,
                artifact.Value.Receipt.MediaType,
                artifact.Value.Receipt.Length,
                artifact.Value.Receipt.Sha256,
                new Dictionary<string, string>(artifact.Value.Receipt.Provenance, StringComparer.Ordinal))
            {
                DataContract = artifact.Value.Receipt.DataContract,
                RecordContract = artifact.Value.Receipt.Materialization?.RecordContract,
                Content = artifact.Value.Receipt.Materialization?.Publication is { Store: not null } retained ? retained : null
            });
        }
        return result;
    }
}

public sealed class KnowledgeFlowDeletionGuard(
    IResourceStore store,
    IRequestContextScopeFactory requestScopes) : IFlowDeletionGuard
{
    public async Task ValidateDeleteAsync(WorkspaceId workspaceId, FlowId flowId, CancellationToken cancellationToken)
    {
        using var requestScope = requestScopes.PushSystem();
        var sources = await store.ListAllAsync<ProjectionResource>(KnowledgeResourceKinds.Projection, cancellationToken);
        var usage = sources.Select(value => value.Value).FirstOrDefault(value =>
            value.ScopeRef is { Kind: ResourceScopeKind.Workspace, TargetId: { } targetId }
            && targetId == workspaceId.Value
            && (References(value, value.Definition.ProjectionFlow, flowId)
                || References(value, value.Definition.RetrievalFlow, flowId)
                || value.Definition.DataSources.Any(binding =>
                    References(value, binding.TransformationFlow, flowId))));
        if (usage is not null)
            throw new FlowValidationException("flow_in_use_by_knowledge_source",
                $"Flow '{flowId}' is referenced by KnowledgeSource '{usage.Address}'.");
        var snapshots = await store.ListAllAsync<KnowledgeSnapshotResource>(KnowledgeResourceKinds.KnowledgeSnapshot, cancellationToken);
        var retained = snapshots.Select(value => value.Value).FirstOrDefault(value =>
            value.ScopeRef is { Kind: ResourceScopeKind.Workspace, TargetId: { } targetId }
            && targetId == workspaceId.Value
            && (References(value.ProjectionFlow, flowId)
                || References(value.RetrievalFlow, flowId)
                || value.ProjectionInputs.Any(input => input.TransformationFlow is not null
                    && References(input.TransformationFlow, flowId))));
        if (retained is not null)
            throw new FlowValidationException("flow_in_use_by_knowledge_snapshot",
                $"Flow '{flowId}' is retained by Knowledge Snapshot '{retained.Address}'.");
    }

    private static bool References(ProjectionResource source, KnowledgeFlowTarget? target, FlowId flowId) =>
        target is not null
        && string.Equals(target.Name, flowId.Value, StringComparison.Ordinal)
        && (target.Namespace ?? source.Namespace) == flowId.Namespace;

    private static bool References(ResolvedKnowledgeFlowBinding? binding, FlowId flowId) =>
        binding is not null && string.Equals(binding.Name, flowId.Value, StringComparison.Ordinal)
        && binding.Namespace == flowId.Namespace;
}

public sealed class KnowledgeSnapshotFlowRunDeletionGuard(
    IResourceStore store,
    IRequestContextScopeFactory requestScopes) : IFlowRunDeletionGuard
{
    public async Task ValidateDeleteAsync(ResourceScopeRef scopeRef, string runId, CancellationToken cancellationToken)
    {
        using var requestScope = requestScopes.PushSystem();
        var snapshots = await store.ListAllAsync<KnowledgeSnapshotResource>(
            KnowledgeResourceKinds.KnowledgeSnapshot, cancellationToken);
        var retained = snapshots.Select(value => value.Value).FirstOrDefault(value =>
            value.ScopeRef == scopeRef
            && (string.Equals(value.ProjectionFlowRunId, runId, StringComparison.Ordinal)
                || value.ProjectionInputs.Any(input => string.Equals(input.AcquisitionFlowRunId, runId, StringComparison.Ordinal)
                    || string.Equals(input.TransformationFlowRunId, runId, StringComparison.Ordinal))
                || value.Artifacts.Any(artifact => string.Equals(
                    artifact.StorageFlowRunId, runId, StringComparison.Ordinal))));
        if (retained is not null)
            throw new FlowValidationException("flow_run_in_use_by_knowledge_snapshot",
                $"FlowRun '{runId}' is retained by Knowledge Snapshot '{retained.Address}'.");
    }
}
