using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;

namespace Agentstration.Knowledge;

public sealed class KnowledgeSourceValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class KnowledgeSourceNotFoundException(ProjectionId id)
    : Exception($"KnowledgeSource '{id}' was not found.");

public interface IKnowledgeFlowResolver
{
    Task<ResolvedKnowledgeFlowBinding> ResolveAsync(
        ResourceScopeRef scopeRef,
        ResourceNamespace ownerNamespace,
        KnowledgeFlowTarget target,
        CancellationToken cancellationToken);

    Task ValidatePinnedAsync(
        ResolvedKnowledgeFlowBinding binding,
        CancellationToken cancellationToken);
}

public sealed class ProjectionCompositionService(
    IResourceStore store,
    IResourceScopeOperations scopeOperations,
    IKnowledgeFlowResolver flows,
    IResourceAccessPolicyService accessPolicies,
    IRequestContextScopeFactory requestContexts,
    ISecurityAuditWriter audit,
    TimeProvider timeProvider,
    IKnowledgeProjectionInputResolver? projectionInputs = null,
    IStoragePublicationGateway? publications = null,
    IFlowCompositionResolver? sequences = null)
{
    public const int MaximumDisplayNameLength = 200;
    public const int MaximumDescriptionLength = 2_000;

    public Task<IReadOnlyList<StoredResource<ProjectionResource>>> ListAsync(CancellationToken cancellationToken) =>
        store.ListAllAsync<ProjectionResource>(KnowledgeResourceKinds.Projection, cancellationToken);

    public Task<StoredResource<ProjectionResource>?> GetAsync(
        ProjectionId id,
        CancellationToken cancellationToken) => id.ScopeRef is { } exact
            ? GetExactAsync(exact, id, cancellationToken)
            : store.GetAsync<ProjectionResource>(Key(id), cancellationToken);

    public async Task<StoredResource<ProjectionResource>> ResolveForUseAsync(
        ProjectionId id,
        ResourceScopeRef consumerScopeRef,
        CancellationToken cancellationToken)
    {
        var source = await GetAsync(id, cancellationToken) ?? throw new KnowledgeSourceNotFoundException(id);
        var ownerScopeRef = RequireScope(source.Value);
        if (ownerScopeRef != consumerScopeRef)
        {
            var decision = await accessPolicies.EvaluateAsync(new ResourceAccessIdentity(source.Value.Uid,
                ownerScopeRef, source.Value.Namespace, KnowledgeResourceKinds.Projection,
                source.Value.Generation), consumerScopeRef, ResourceAccessAction.Use, cancellationToken);
            if (!decision.Allowed)
                throw new KnowledgeSourceValidationException("knowledge_source_access_denied",
                    $"KnowledgeSource '{source.Value.Address}' does not authorize use from '{consumerScopeRef}' ({decision.ReasonCode}).");
        }
        return source;
    }

    public Task<StoredResource<ProjectionResource>?> GetExactAsync(
        ResourceScopeRef scopeRef,
        ProjectionId id,
        CancellationToken cancellationToken) =>
        store.GetExactAsync<ProjectionResource>(Scoped(scopeRef, id), cancellationToken);

    public async Task ValidateForCreateAsync(ProjectionResource resource, CancellationToken cancellationToken)
    {
        var scopeRef = resource.ScopeRef ?? scopeOperations.DefaultScopeRef(KnowledgeResourceKinds.Projection);
        ResourceScopePolicy.EnsureAllowed(resource, scopeRef);
        _ = await ValidateAsync(resource with { ScopeRef = scopeRef }, cancellationToken);
    }

    public async Task<StoredResource<ProjectionResource>> CreateAsync(
        ProjectionResource resource,
        CancellationToken cancellationToken)
    {
        var scopeRef = resource.ScopeRef ?? scopeOperations.DefaultScopeRef(KnowledgeResourceKinds.Projection);
        var scoped = resource with { ScopeRef = scopeRef };
        var created = await scopeOperations.WriteAsync(scoped, scopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var (readiness, composition) = await ValidateAsync(scoped, token);
            var compiled = scoped with
            {
                Definition = KnowledgeDefinitionSemantics.Normalize(scoped.Definition),
                Generation = 1,
                Composition = composition,
                Status = Status(readiness)
            };
            return await store.PutExactAsync(scopeRef, compiled with { Digest = ProjectionManagementService.Digest(compiled) }, null, true, token);
        }, cancellationToken);
        await AuditAsync(SecurityAuditActions.KnowledgeSourceCreated, scopeRef, cancellationToken);
        return created;
    }

    public async Task<StoredResource<ProjectionResource>> PutAsync(
        ProjectionId id,
        ProjectionDefinition definition,
        string? etag,
        CancellationToken cancellationToken,
        bool rebindDependencies = false)
    {
        var existing = await GetAsync(id, cancellationToken) ?? throw new KnowledgeSourceNotFoundException(id);
        return await PutAsync(existing, definition, etag, SecurityAuditActions.KnowledgeSourceUpdated, cancellationToken, rebindDependencies);
    }

    public async Task<StoredResource<ProjectionResource>> PutExactAsync(
        ResourceScopeRef scopeRef,
        ProjectionId id,
        ProjectionDefinition definition,
        string? etag,
        CancellationToken cancellationToken,
        bool rebindDependencies = false)
    {
        var existing = await GetExactAsync(scopeRef, id, cancellationToken) ?? throw new KnowledgeSourceNotFoundException(id);
        return await PutAsync(existing, definition, etag, SecurityAuditActions.KnowledgeSourceUpdated, cancellationToken, rebindDependencies);
    }

    public async Task<StoredResource<ProjectionResource>> SetEnabledAsync(
        ProjectionId id,
        bool enabled,
        string? etag,
        CancellationToken cancellationToken)
    {
        var existing = await GetAsync(id, cancellationToken) ?? throw new KnowledgeSourceNotFoundException(id);
        return await PutAsync(existing, existing.Value.Definition with { Enabled = enabled }, etag,
            enabled ? SecurityAuditActions.KnowledgeSourceEnabled : SecurityAuditActions.KnowledgeSourceDisabled,
            cancellationToken);
    }

    public async Task<KnowledgeSourceReadiness> GetReadinessAsync(
        ProjectionId id,
        CancellationToken cancellationToken)
    {
        var existing = await GetAsync(id, cancellationToken) ?? throw new KnowledgeSourceNotFoundException(id);
        var ownerScope = RequireScope(existing.Value);
        return await EvaluateReadinessAsync(existing.Value, ownerScope,
            includeOperationalState: ownerScope.Kind == ResourceScopeKind.Workspace,
            rejectInvalidBindings: false, cancellationToken);
    }

    public async Task<KnowledgeSourceReadiness> GetReadinessForUseAsync(
        ProjectionId id,
        ResourceScopeRef consumerScopeRef,
        CancellationToken cancellationToken)
    {
        var existing = await ResolveForUseAsync(id, consumerScopeRef, cancellationToken);
        return await EvaluateReadinessAsync(existing.Value, consumerScopeRef,
            includeOperationalState: true, rejectInvalidBindings: false, cancellationToken);
    }

    public async Task DeleteAsync(ProjectionId id, string? etag, CancellationToken cancellationToken)
    {
        var existing = await GetAsync(id, cancellationToken) ?? throw new KnowledgeSourceNotFoundException(id);
        await DeleteAsync(existing, etag, cancellationToken);
    }

    public async Task DeleteExactAsync(
        ResourceScopeRef scopeRef,
        ProjectionId id,
        string? etag,
        CancellationToken cancellationToken)
    {
        var existing = await GetExactAsync(scopeRef, id, cancellationToken) ?? throw new KnowledgeSourceNotFoundException(id);
        await DeleteAsync(existing, etag, cancellationToken);
    }

    private async Task<StoredResource<ProjectionResource>> PutAsync(
        StoredResource<ProjectionResource> existing,
        ProjectionDefinition definition,
        string? etag,
        string auditAction,
        CancellationToken cancellationToken,
        bool rebindDependencies = false)
    {
        var scopeRef = RequireScope(existing.Value);
        var changed = existing.Value with { Definition = KnowledgeDefinitionSemantics.Normalize(definition) };
        if (!rebindDependencies && KnowledgeDefinitionSemantics.ExecutionEquals(existing.Value.Definition, definition))
        {
            // Preserve the serialized execution contract of already admitted Runs.
            changed = changed with
            {
                Definition = existing.Value.Definition with
                {
                    DisplayName = definition.DisplayName,
                    Description = definition.Description,
                    DataSources = existing.Value.Definition.DataSources.Select((binding, index) =>
                        binding with { Description = definition.DataSources[index].Description }).ToArray()
                }
            };
            ValidateStructure(changed);
            var editorial = await scopeOperations.WriteAsync(changed, scopeRef, AuthorizationPermissions.ResourcesWrite,
                token => store.PutExactAsync(scopeRef, changed with { Digest = ProjectionManagementService.Digest(changed) }, etag, false, token), cancellationToken);
            await AuditAsync(auditAction, scopeRef, cancellationToken);
            return editorial;
        }
        var updated = await scopeOperations.WriteAsync(changed, scopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            KnowledgeSourceReadiness readiness;
            ResolvedProjectionComposition? composition;
            if (!rebindDependencies && existing.Value.Composition is not null && SameDependencies(existing.Value.Definition, definition))
            {
                ValidateStructure(changed);
                composition = existing.Value.Composition;
                ValidateLifecycle(changed.Definition, composition.DataSources.Any(input => input.Store is not null));
                readiness = await EvaluateReadinessAsync(changed, scopeRef, includeOperationalState: false,
                    rejectInvalidBindings: true, token);
            }
            else
            {
                (readiness, composition) = await ValidateAsync(changed, token);
                if (!rebindDependencies && existing.Value.Composition is not null && composition is not null)
                    EnsureUnchangedPins(existing.Value, definition, composition);
            }
            var compiled = changed with
            {
                Generation = checked(existing.Value.Generation + 1),
                Composition = composition,
                Status = Status(readiness)
            };
            return await store.PutExactAsync(scopeRef, compiled with { Digest = ProjectionManagementService.Digest(compiled) }, etag, false, token);
        }, cancellationToken);
        await AuditAsync(auditAction, scopeRef, cancellationToken);
        return updated;
    }

    private static void EnsureUnchangedPins(ProjectionResource existing, ProjectionDefinition changed,
        ResolvedProjectionComposition resolved)
    {
        static void Same(object? left, object? right)
        {
            if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(left), JsonSerializer.SerializeToElement(right)))
                throw new KnowledgeSourceValidationException("knowledge_source_dependency_stale",
                    "An unchanged dependency has a different revision. Explicitly resolve current dependency revisions to adopt it.");
        }
        var previous = existing.Composition!;
        if (existing.Definition.ProjectionFlow == changed.ProjectionFlow) Same(FlowEvidence(previous.ProjectionFlow), FlowEvidence(resolved.ProjectionFlow));
        if (existing.Definition.RetrievalFlow == changed.RetrievalFlow) Same(FlowEvidence(previous.RetrievalFlow), FlowEvidence(resolved.RetrievalFlow));
        if (SameJson(existing.Definition.Orchestration, changed.Orchestration)
            && SameJson(existing.Definition.Transformations, changed.Transformations)
            && SameJson(existing.Definition.Compositions, changed.Compositions))
            Same(previous.ProjectionComposition, resolved.ProjectionComposition);
        foreach (var binding in changed.DataSources)
        {
            var old = existing.Definition.DataSources.SingleOrDefault(value => value.Name == binding.Name);
            if (old?.DataSource == binding.DataSource)
                Same(previous.DataSources.SingleOrDefault(value => value.BindingName == binding.Name),
                    resolved.DataSources.SingleOrDefault(value => value.BindingName == binding.Name));
            if (old is not null && SameJson(old.Transformations, binding.Transformations))
                Same(previous.InputCompositions.GetValueOrDefault(binding.Name), resolved.InputCompositions.GetValueOrDefault(binding.Name));
            if (old is not null && old.TransformationFlow == binding.TransformationFlow)
                Same(previous.TransformationFlows.GetValueOrDefault(binding.Name), resolved.TransformationFlows.GetValueOrDefault(binding.Name));
        }
    }

    private static bool SameJson(object? left, object? right) => JsonElement.DeepEquals(
        JsonSerializer.SerializeToElement(left), JsonSerializer.SerializeToElement(right));

    private static bool SameDependencies(ProjectionDefinition left, ProjectionDefinition right)
    {
        static JsonElement Dependencies(ProjectionDefinition value) => JsonSerializer.SerializeToElement(new
        {
            value.ProjectionFlow,
            value.RetrievalFlow,
            value.Output,
            value.StructuredOutput,
            value.Orchestration,
            value.Transformations,
            value.Compositions,
            Inputs = value.DataSources.Select(binding => new
            { binding.Name, binding.DataSource, binding.AcquisitionTarget, binding.TransformationFlow, binding.Transformations }).ToArray()
        });
        return JsonElement.DeepEquals(Dependencies(left), Dependencies(right));
    }

    private async Task DeleteAsync(
        StoredResource<ProjectionResource> existing,
        string? etag,
        CancellationToken cancellationToken)
    {
        var scopeRef = RequireScope(existing.Value);
        await scopeOperations.WriteAsync(KnowledgeResourceKinds.Projection, scopeRef,
            AuthorizationPermissions.ResourcesDelete, async token =>
            {
                if (await HasSnapshotAsync(scopeRef, existing.Value.Uid, token))
                    throw new KnowledgeSourceValidationException("knowledge_source_in_use_by_snapshot",
                        $"KnowledgeSource '{existing.Value.Address}' is retained by an immutable Knowledge Snapshot.");
                await store.DeleteExactAsync(Scoped(scopeRef, new(existing.Value.Name, existing.Value.Namespace)), etag, token);
                return true;
            }, cancellationToken);
        await AuditAsync(SecurityAuditActions.KnowledgeSourceDeleted, scopeRef, cancellationToken);
    }

    private async Task<bool> HasSnapshotAsync(
        ResourceScopeRef sourceScopeRef,
        Guid sourceUid,
        CancellationToken cancellationToken)
    {
        using var system = requestContexts.PushSystem();
        return (await store.ListAllAsync<KnowledgeSnapshotResource>(
            KnowledgeResourceKinds.KnowledgeSnapshot, cancellationToken)).Any(value =>
                value.Value.KnowledgeSourceUid == sourceUid
                && value.Value.KnowledgeSourceScopeRef == sourceScopeRef);
    }

    internal Task<(KnowledgeSourceReadiness Readiness, ResolvedProjectionComposition? Composition)> ValidateAsync(
        ProjectionResource resource, CancellationToken cancellationToken) => ValidateAsync(resource,
        AllowsDirectResult(resource.Definition), cancellationToken);

    public static bool AllowsDirectResult(ProjectionDefinition definition) => definition is { Output: null, RetrievalFlow: null };

    internal async Task<(KnowledgeSourceReadiness Readiness, ResolvedProjectionComposition? Composition)> ValidateAsync(
        ProjectionResource resource, bool allowDirectResult, CancellationToken cancellationToken)
    {
        ValidateStructure(resource);
        if (resource.Definition.Output is { } output && publications is not null)
        {
            try { await publications.ValidateAsync(new(output.Storage, new(RequireScope(resource), resource.Address), output.Rule), cancellationToken); }
            catch (StorageException exception) { throw new KnowledgeSourceValidationException(exception.Code, exception.Message); }
        }
        var composition = await ResolveCompositionAsync(resource, allowDirectResult, cancellationToken);
        var readiness = await EvaluateReadinessAsync(resource with { Composition = composition }, RequireScope(resource),
            includeOperationalState: false, rejectInvalidBindings: composition is not null, cancellationToken);
        return (readiness, composition);
    }

    public static void ValidateStructure(ProjectionResource resource)
    {
        if (resource.Kind != KnowledgeResourceKinds.Projection || resource.ApiVersion != ResourceApiVersions.CoreV1)
            throw new KnowledgeSourceValidationException("knowledge_source_identity_invalid", "Invalid KnowledgeSource resource envelope.");
        if (resource.ScopeRef is not { } scopeRef)
            throw new KnowledgeSourceValidationException("knowledge_source_scope_invalid", "A KnowledgeSource requires an ownership scope.");
        ResourceScopePolicy.EnsureAllowed(resource, scopeRef);
        ValidateName(resource.Name);
        if (string.IsNullOrWhiteSpace(resource.Definition?.DisplayName)
            || resource.Definition.DisplayName.Length > MaximumDisplayNameLength)
            throw new KnowledgeSourceValidationException("knowledge_source_display_name_invalid",
                $"KnowledgeSource display names must contain 1 to {MaximumDisplayNameLength} characters.");
        if (resource.Definition.Description?.Length > MaximumDescriptionLength)
            throw new KnowledgeSourceValidationException("knowledge_source_description_too_long",
                $"KnowledgeSource descriptions cannot exceed {MaximumDescriptionLength} characters.");
        if (resource.Definition.ProjectionParameters.ValueKind != JsonValueKind.Object
            || Encoding.UTF8.GetByteCount(resource.Definition.ProjectionParameters.GetRawText()) > KnowledgeProjectionService.MaximumParametersBytes)
            throw new KnowledgeSourceValidationException("knowledge_projection_parameters_invalid", "Automatic projection parameters must be a bounded JSON object.");
        if (resource.Definition.ProtectedFragments is { } protection &&
            (resource.Definition.Output is null || resource.Definition.StructuredOutput is not null ||
                string.IsNullOrWhiteSpace(protection.Dictionary?.Name) || string.IsNullOrWhiteSpace(protection.RuleId) ||
                protection.RuleId.Length > 63 || protection.Fields is not { Count: >= 1 and <= 32 } ||
                protection.Fields.Any(string.IsNullOrWhiteSpace) ||
                protection.Fields.Distinct(StringComparer.Ordinal).Count() != protection.Fields.Count))
            throw new KnowledgeSourceValidationException("knowledge_protection_invalid",
                "Protected fields require a dictionary, a rule and an owned JSON output.");
        if (resource.Definition.Lifecycle is { } lifecycle)
        {
            if (lifecycle.TimeToLive is { } ttl && (ttl <= TimeSpan.Zero || ttl > TimeSpan.FromDays(3650))
                || lifecycle.HistoryRetention is { } retention && (retention <= TimeSpan.Zero || retention > TimeSpan.FromDays(3650))
                || lifecycle.KeepHistory && lifecycle.HistoryRetention is null || !lifecycle.KeepHistory && lifecycle.HistoryRetention is not null)
                throw new KnowledgeSourceValidationException("knowledge_source_lifecycle_invalid", "Lifecycle durations must be positive, bounded, and consistent with history.");
        }
        if (resource.Definition.Output is not null && resource.Definition.StructuredOutput is not null)
            throw new KnowledgeSourceValidationException("knowledge_output_ambiguous", "Choose one projection output destination.");
        ValidateTarget(resource.Definition.ProjectionFlow, "projection");
        ValidateTarget(resource.Definition.RetrievalFlow, "retrieval");
        if (resource.Definition.DataSources.Count is < 1 or > KnowledgeProjectionService.MaximumInputs)
            throw new KnowledgeSourceValidationException("knowledge_source_data_sources_invalid",
                $"A KnowledgeSource requires 1 to {KnowledgeProjectionService.MaximumInputs} Data Source bindings.");
        if (resource.Definition.Output is { } output && (output.Rule.Prefix is null
            || output.Rule.Prefix.Contains("..", StringComparison.Ordinal) || output.Rule.Prefix.Contains('\\')
            || output.Rule.Prefix.StartsWith('/') || output.Rule.Prefix.Length > 256
            || output.Rule.Prefix.Length > 0 && !output.Rule.Prefix.EndsWith('/')))
            throw new KnowledgeSourceValidationException("knowledge_output_rule_invalid", "The output prefix must be a bounded relative directory prefix.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in resource.Definition.DataSources)
        {
            if (binding.Description?.Length > MaximumDescriptionLength) throw new KnowledgeSourceValidationException("knowledge_binding_description_invalid", "The contribution description exceeds its bound.");

            if (string.IsNullOrWhiteSpace(binding.Name) || !names.Add(binding.Name))
                throw new KnowledgeSourceValidationException("knowledge_source_data_source_binding_invalid",
                    "Data Source binding names must be non-empty and unique.");
            if (string.IsNullOrWhiteSpace(binding.DataSource.Name))
                throw new KnowledgeSourceValidationException("knowledge_source_data_source_binding_invalid",
                    $"Binding '{binding.Name}' requires a Data Source reference.");
            if (binding.AcquisitionTarget is { } target && string.IsNullOrWhiteSpace(target.Name))
                throw new KnowledgeSourceValidationException("knowledge_source_acquisition_target_invalid",
                    $"Binding '{binding.Name}' has an invalid acquisition target reference.");
            if (binding.Configuration.ValueKind != JsonValueKind.Object)
                throw new KnowledgeSourceValidationException("knowledge_source_transformation_configuration_invalid",
                    $"Binding '{binding.Name}' transformation configuration must be a JSON object.");
            if (binding.AcquisitionParameters is { } acquisitionParameters
                && (acquisitionParameters.ValueKind != JsonValueKind.Object
                    || Encoding.UTF8.GetByteCount(acquisitionParameters.GetRawText()) > KnowledgeProjectionService.MaximumParametersBytes))
                throw new KnowledgeSourceValidationException("projection_acquisition_parameters_invalid", "Acquisition parameters must be a bounded JSON object.");
            if (binding.MaximumAge is { } maximumAge && maximumAge < TimeSpan.Zero)
                throw new KnowledgeSourceValidationException("knowledge_source_data_source_maximum_age_invalid",
                    $"Binding '{binding.Name}' maximum age cannot be negative.");
            if (binding.AllowStaleOnRefreshFailure && (binding.MaximumFallbackAge is null || binding.MaximumFallbackAge <= TimeSpan.Zero)
                || !binding.AllowStaleOnRefreshFailure && binding.MaximumFallbackAge is not null)
                throw new KnowledgeSourceValidationException("knowledge_source_fallback_invalid", "Stale fallback requires an explicit positive age ceiling.");
            ValidateTarget(binding.TransformationFlow, "transformation");
        }
        if (resource.Definition.Enabled
            && resource.Definition.ProjectionFlow is null)
            throw new KnowledgeSourceValidationException("knowledge_source_projection_bindings_required",
                "An enabled KnowledgeSource requires a projection Flow binding.");
    }

    private async Task<KnowledgeSourceReadiness> EvaluateReadinessAsync(
        ProjectionResource resource,
        ResourceScopeRef executionScope,
        bool includeOperationalState,
        bool rejectInvalidBindings,
        CancellationToken cancellationToken)
    {
        var issues = new List<string>();
        var issueDetails = new List<KnowledgeProposalIssue>();
        if (resource.Definition.Output is { } output && publications is not null)
        {
            try { await publications.ValidateAsync(new(output.Storage, new(executionScope, resource.Address), output.Rule), cancellationToken); }
            catch (StorageException exception)
            {
                if (rejectInvalidBindings) throw new KnowledgeSourceValidationException(exception.Code, exception.Message);
                AddIssue(exception.Code, new(exception.Code));
            }
        }
        var composition = resource.Composition;
        ResolvedKnowledgeFlowBinding? retrieval = composition?.RetrievalFlow;
        ResolvedKnowledgeFlowBinding? projection = composition?.ProjectionFlow;
        var dataSources = new List<KnowledgeDataSourceBindingReadiness>();
        if (composition is null)
        {
            AddOrThrow("knowledge_source_composition_missing",
                "The KnowledgeSource has no executable dependency composition. Save a supported definition to resolve its exact dependencies.");
        }
        else
        {
            try
            {
                await flows.ValidatePinnedAsync(composition.ProjectionFlow, cancellationToken);
                foreach (var plan in composition.InputCompositions.Values.Concat(composition.ProjectionComposition is { } global ? [global] : []))
                    _ = await ResolveSequenceAsync(resource, plan.Orchestration,
                        plan.Receipt?.Bindings ?? new Dictionary<string, IReadOnlyList<FlowCompositionCall>>(), cancellationToken, accepted: true);
                foreach (var transformation in composition.TransformationFlows.Values)
                    await flows.ValidatePinnedAsync(transformation, cancellationToken);
            }
            catch (KnowledgeSourceValidationException exception)
            {
                AddOrThrow(exception.Code, exception.Message);
                projection = null;
                retrieval = null;
            }
        }
        if (retrieval is not null)
        {
            try { await flows.ValidatePinnedAsync(retrieval, cancellationToken); }
            catch (KnowledgeSourceValidationException) { retrieval = null; }
        }
        foreach (var binding in resource.Definition.DataSources)
        {
            KnowledgeDataSourceBindingReadiness readiness;
            var dependency = composition?.DataSources.SingleOrDefault(value =>
                string.Equals(value.BindingName, binding.Name, StringComparison.Ordinal));
            if (dependency is null)
                readiness = new(binding.Name, null, null, false,
                    $"Binding '{binding.Name}' has no exact Data Source dependency pin.", null)
                {
                    IssueDetail = new("knowledge_contribution_unresolved")
                };
            else
            {
                try
                {
                    readiness = projectionInputs is null
                        ? new(binding.Name, dependency.DataSourceScopeRef, dependency.DataSourceUid, true, null, null)
                        : includeOperationalState
                            ? await projectionInputs.GetReadinessAsync(executionScope, resource.Namespace,
                                binding, dependency, cancellationToken)
                            : await ValidateDependencyAsync(resource, binding, dependency, cancellationToken);
                    if (composition!.TransformationFlows.TryGetValue(binding.Name, out var transformation))
                        readiness = readiness with { Transformation = transformation };
                }
                catch (Exception exception) when (!rejectInvalidBindings
                    && exception is KnowledgeSourceValidationException or KnowledgeProjectionException
                        or ResourceReferenceOutsideScopeException or ResourceReferenceAmbiguousException)
                {
                    readiness = new(binding.Name, dependency.DataSourceScopeRef, dependency.DataSourceUid,
                        false, exception.Message, null)
                    {
                        IssueDetail = new(exception switch
                        {
                            KnowledgeSourceValidationException validation => validation.Code,
                            KnowledgeProjectionException error => error.Code,
                            _ => "knowledge_source_dependency_stale"
                        })
                    };
                }
            }
            dataSources.Add(readiness);
            if (!readiness.Ready && binding.Required)
            {
                if (rejectInvalidBindings)
                    throw new KnowledgeSourceValidationException("knowledge_source_dependency_stale",
                        readiness.Issue ?? $"Binding '{binding.Name}' is not ready.");
                AddIssue(readiness.Issue ?? $"Binding '{binding.Name}' is not ready.",
                    readiness.IssueDetail ?? new("knowledge_source_dependency_stale"));
            }
        }
        if (!resource.Definition.Enabled) AddIssue("KnowledgeSource is disabled.", new("knowledge_projection_source_disabled"));
        return new(resource.Definition.Enabled && issues.Count == 0 && projection is not null
                && dataSources.Where((_, index) => resource.Definition.DataSources[index].Required).All(value => value.Ready),
            resource.Definition.Enabled, retrieval, issues, projection, dataSources)
        { IssueDetails = issueDetails };

        void AddIssue(string message, KnowledgeProposalIssue detail)
        {
            issues.Add(message);
            issueDetails.Add(detail);
        }

        void AddOrThrow(string code, string message)
        {
            if (rejectInvalidBindings) throw new KnowledgeSourceValidationException(code, message);
            AddIssue(message, new(code));
            projection = null;
        }
    }

    internal static bool HasRetainedOutput(ProjectionDefinition definition, bool hasStoreInput) =>
        definition.Output is not null || definition.StructuredOutput is not null || hasStoreInput;

    public static void ValidateLifecycle(ProjectionDefinition definition, bool hasStoreInput, bool hasPlannedStructuredOutput = false)
    {
        if (definition.Lifecycle is not null && !hasPlannedStructuredOutput && !HasRetainedOutput(definition, hasStoreInput))
            throw new KnowledgeSourceValidationException("knowledge_output_storage_required", "Projection lifecycle requires retained output or a Store input.");
    }

    public static void ValidateNativeInput(ProjectionDefinition definition, bool allowDirectResult, bool hasStoreInput)
    {
        if (!allowDirectResult && !HasRetainedOutput(definition, hasStoreInput))
            throw new KnowledgeSourceValidationException("knowledge_projection_dataset_input_unsupported",
                "Native inputs require a retained output Storage before activation.");
    }

    private async Task<ResolvedProjectionComposition?> ResolveCompositionAsync(
        ProjectionResource resource,
        bool allowDirectResult, CancellationToken cancellationToken)
    {
        var ownerScope = RequireScope(resource);
        var projectionTarget = resource.Definition.ProjectionFlow
            ?? throw new KnowledgeSourceValidationException("knowledge_source_projection_bindings_required",
                "A KnowledgeSource requires a projection Flow binding.");
        var retrievalTarget = resource.Definition.RetrievalFlow;
        var projection = await flows.ResolveAsync(ownerScope, resource.Namespace, projectionTarget, cancellationToken);
        if (!string.Equals(projection.Contract, KnowledgeFlowContracts.Projection, StringComparison.Ordinal))
            throw new KnowledgeSourceValidationException("knowledge_source_projection_contract_invalid",
                $"Projection Flow must declare flow.contract '{KnowledgeFlowContracts.Projection}'.");
        var retrieval = retrievalTarget is null ? null : await flows.ResolveAsync(ownerScope, resource.Namespace, retrievalTarget, cancellationToken);
        var dependencies = new List<ResolvedKnowledgeDataSourceBinding>(resource.Definition.DataSources.Count);
        var transformations = new Dictionary<string, ResolvedKnowledgeFlowBinding>(StringComparer.Ordinal);
        var inputCompositions = new Dictionary<string, ResolvedFlowComposition>(StringComparer.Ordinal);
        var unsupportedDataset = false;
        foreach (var binding in resource.Definition.DataSources)
        {
            if (projectionInputs is not null)
            {
                try
                {
                    var dependency = await projectionInputs.ResolveDependencyAsync(ownerScope, resource.Namespace,
                        binding, cancellationToken);
                    if (dependency.DatasetDependencyHash is not null)
                        ValidateNativeInput(resource.Definition, allowDirectResult, dependency.Store is not null);
                    dependencies.Add(dependency);
                }
                catch (KnowledgeSourceValidationException exception) when (!resource.Definition.Enabled
                    && exception.Code == "knowledge_projection_dataset_input_unsupported")
                {
                    // The resolver has authorized this input. Continue validating every remaining
                    // reference, but never persist partial or fabricated executable dependency pins.
                    unsupportedDataset = true;
                }
            }
            if (binding.Transformations.Count > 0)
            {
                if (binding.TransformationFlow is not null)
                    throw new KnowledgeSourceValidationException("knowledge_source_composition_ambiguous", "Select either the historical transformation or the ordered sequence.");
                inputCompositions.Add(binding.Name, await ResolveSequenceAsync(resource,
                    new FlowCallReference("content-transformation-sequence-builtin", ScopeRef: ResourceScopeRef.Instance),
                    new Dictionary<string, IReadOnlyList<FlowCompositionCall>> { ["transformations"] = binding.Transformations }, cancellationToken));
            }
            if (binding.TransformationFlow is null) continue;
            var transformation = await flows.ResolveAsync(ownerScope, resource.Namespace,
                binding.TransformationFlow, cancellationToken);
            if (!string.Equals(transformation.Contract, KnowledgeFlowContracts.ArtifactTransformation, StringComparison.Ordinal))
                throw new KnowledgeSourceValidationException("knowledge_source_transformation_contract_invalid",
                    $"Transformation Flow for binding '{binding.Name}' must declare flow.contract '{KnowledgeFlowContracts.ArtifactTransformation}'.");
            transformations.Add(binding.Name, transformation);
        }
        if (unsupportedDataset) return null;
        ValidateLifecycle(resource.Definition, dependencies.Any(input => input.Store is not null));
        ResolvedFlowComposition? projectionComposition = null;
        if (resource.Definition.Orchestration is not null || resource.Definition.Transformations.Count > 0 || resource.Definition.Compositions.Count > 0)
        {
            var bindings = resource.Definition.Compositions.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            if (bindings.ContainsKey("projection") || bindings.ContainsKey("postAggregate") && resource.Definition.Transformations.Count > 0)
                throw new KnowledgeSourceValidationException("knowledge_source_composition_ambiguous", "The projection boundary is owned by the Knowledge Source; configure each point once.");
            bindings.Add("projection", [new FlowCompositionCall { Flow = new(projection.Name, FlowCallVersionStrategy.Exact, projection.Version, projection.Namespace, projection.ScopeRef)
                { DefinitionHash = projection.DefinitionHash }, PassInputDirectly = true }]);
            if (resource.Definition.Transformations.Count > 0) bindings.Add("postAggregate", resource.Definition.Transformations);
            projectionComposition = await ResolveSequenceAsync(resource, resource.Definition.Orchestration
                ?? new FlowCallReference("knowledge-orchestration-builtin", ScopeRef: ResourceScopeRef.Instance), bindings, cancellationToken);
        }
        var evidence = JsonSerializer.SerializeToElement(new
        {
            projection = FlowEvidence(projection),
            retrieval = FlowEvidence(retrieval),
            projectionComposition,
            inputCompositions,
            dataSources = dependencies.OrderBy(value => value.BindingName, StringComparer.Ordinal),
            transformations = transformations.OrderBy(value => value.Key, StringComparer.Ordinal)
                .Select(value => new { value.Key, Flow = FlowEvidence(value.Value) })
        });
        return new()
        {
            ProjectionFlow = projection,
            RetrievalFlow = retrieval,
            DataSources = dependencies,
            TransformationFlows = transformations,
            ProjectionComposition = projectionComposition,
            InputCompositions = inputCompositions,
            DependencyHash = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes(evidence.GetRawText())))
        };
    }

    private async Task<ResolvedFlowComposition> ResolveSequenceAsync(ProjectionResource resource,
        FlowCallReference root, IReadOnlyDictionary<string, IReadOnlyList<FlowCompositionCall>> bindings, CancellationToken ct, bool accepted = false)
    {
        if (sequences is null) throw new KnowledgeSourceValidationException("knowledge_source_composition_unavailable", "Flow composition is unavailable.");
        try
        {
            return accepted
            ? await sequences.ResolveAcceptedAsync(RequireScope(resource), resource.Namespace, root, bindings, ct)
            : await sequences.ResolveAsync(RequireScope(resource), resource.Namespace, root, bindings, ct);
        }
        catch (FlowValidationException exception) when (exception.Code.StartsWith("schema_", StringComparison.Ordinal)
            || exception.Code.StartsWith("function_schema_", StringComparison.Ordinal))
        { throw new KnowledgeSourceValidationException(exception.Code, exception.Message); }
        catch (Exception exception) when (exception is FlowValidationException or KeyNotFoundException)
        { throw new KnowledgeSourceValidationException("knowledge_source_composition_invalid", "The ordered Flow composition is unavailable or incompatible."); }
    }

    private static object? FlowEvidence(ResolvedKnowledgeFlowBinding? flow) => flow is null ? null : new
    {
        flow.ScopeRef,
        flow.Namespace,
        flow.Name,
        flow.Version,
        flow.DefinitionHash
    };

    internal async Task<ResolvedKnowledgeFlowBinding> ResolveRetrievalAsync(
        ProjectionResource resource,
        CancellationToken cancellationToken)
    {
        var readiness = await EvaluateReadinessAsync(resource, RequireScope(resource),
            includeOperationalState: false, rejectInvalidBindings: true, cancellationToken);
        if (!readiness.Ready || readiness.Retrieval is null)
            throw new KnowledgeSourceValidationException("knowledge_source_not_ready", string.Join(' ', readiness.Issues));
        return readiness.Retrieval;
    }

    private async Task<KnowledgeDataSourceBindingReadiness> ValidateDependencyAsync(
        ProjectionResource resource,
        KnowledgeDataSourceBinding binding,
        ResolvedKnowledgeDataSourceBinding dependency,
        CancellationToken cancellationToken)
    {
        var current = await projectionInputs!.ResolveDependencyAsync(RequireScope(resource),
            resource.Namespace, binding, cancellationToken);
        if (current != dependency)
            throw new KnowledgeSourceValidationException("knowledge_source_dependency_stale",
                $"Pinned Data Source dependency for binding '{binding.Name}' is stale.");
        return new(binding.Name, dependency.DataSourceScopeRef, dependency.DataSourceUid, true, null, null);
    }

    private async Task<ResolvedKnowledgeFlowBinding?> ResolveAsync(
        ProjectionResource resource,
        KnowledgeFlowTarget target,
        string role,
        List<string> issues,
        bool rejectInvalidBindings,
        CancellationToken cancellationToken)
    {
        try
        {
            var resolved = await flows.ResolveAsync(RequireScope(resource), resource.Namespace, target, cancellationToken);
            ValidateSchema(resolved.InputSchema, role, "input");
            ValidateSchema(resolved.OutputSchema, role, "output");
            return resolved;
        }
        catch (Exception exception) when (!rejectInvalidBindings && exception is KnowledgeSourceValidationException)
        {
            issues.Add(exception.Message);
            return null;
        }
    }

    private static void ValidateSchema(JsonElement? schema, string role, string direction)
    {
        if (schema is not null && schema.Value.ValueKind is not JsonValueKind.Object and not JsonValueKind.Null)
            throw new KnowledgeSourceValidationException($"knowledge_source_{role}_flow_schema_invalid",
                $"The {role} Flow {direction} schema must be a JSON object when specified.");
    }

    private static void ValidateTarget(KnowledgeFlowTarget? target, string role)
    {
        if (target is null) return;
        if (string.IsNullOrWhiteSpace(target.Name))
            throw new KnowledgeSourceValidationException($"knowledge_source_{role}_flow_required", $"The {role} Flow name is required.");
        if ((target.UseActiveVersion && !string.IsNullOrWhiteSpace(target.Version))
            || (!target.UseActiveVersion && string.IsNullOrWhiteSpace(target.Version)))
            throw new KnowledgeSourceValidationException($"knowledge_source_{role}_flow_reference_invalid",
                $"Select either the active {role} Flow version or one exact version.");
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || !char.IsLetterOrDigit(name[0])
            || name.Any(character => !char.IsLower(character) && !char.IsDigit(character) && character is not '-' and not '.'))
            throw new KnowledgeSourceValidationException("knowledge_source_name_invalid",
                "KnowledgeSource names must contain 1 to 128 lowercase letters, digits, '-' or '.', and start with a letter or digit.");
    }

    internal ResourceStatus Status(KnowledgeSourceReadiness readiness) => new()
    {
        ProvisioningState = ProvisioningState.Succeeded,
        Conditions =
        [
            new ResourceCondition
            {
                Type = "Ready",
                Status = readiness.Ready ? "True" : "False",
                Reason = readiness.Ready ? "FlowBindingsResolved" : readiness.Enabled ? "FlowBindingsIncomplete" : "Disabled",
                Message = readiness.Ready ? "The projection bindings are ready." : string.Join(' ', readiness.Issues),
                LastTransitionTime = timeProvider.GetUtcNow()
            }
        ]
    };

    private static ResourceScopeRef RequireScope(Resource resource) => resource.ScopeRef
        ?? throw new KnowledgeSourceValidationException("knowledge_source_scope_invalid", "A KnowledgeSource requires an ownership scope.");
    private static ResourceKey Key(ProjectionId id) => new(KnowledgeResourceKinds.Projection, id.Value, id.Namespace);
    private static ScopedResourceAddress Scoped(ResourceScopeRef scopeRef, ProjectionId id) =>
        ScopedResourceAddress.Create(scopeRef, id.Namespace, KnowledgeResourceKinds.Projection, id.Value);

    private Task AuditAsync(string action, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        audit.WriteAsync(new(action,
            TenantId: scopeRef.Kind == ResourceScopeKind.Tenant ? scopeRef.TargetId : null,
            WorkspaceId: scopeRef.Kind == ResourceScopeKind.Workspace ? scopeRef.TargetId : null), cancellationToken);
}
