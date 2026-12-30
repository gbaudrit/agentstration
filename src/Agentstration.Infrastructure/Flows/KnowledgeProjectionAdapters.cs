using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage;

namespace Agentstration.Infrastructure.Flows;

public sealed class KnowledgeProjectionInputResolver(
    IResourceReferenceResolver references,
    DataSourceManagementService dataSources,
    DataSourceAcquisitionService acquisitions,
    DataSourceAcquisitionTargetService targets,
    DataSourceDatasetAcquisitionService datasets,
    ICurrentRequestContext current,
    IRequestContextScopeFactory requestScopes,
    TimeProvider timeProvider, StorageContentOptions? options = null) : IKnowledgeProjectionInputResolver
{
    public async Task<ResolvedKnowledgeDataSourceBinding> ResolveDependencyAsync(
        ResourceScopeRef ownerScope,
        ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding,
        CancellationToken cancellationToken)
    {
        var ns = binding.DataSource.Namespace ?? ownerNamespace;
        // ResolveForUseAsync still checks the tenant consumer's grant on the exact ancestor.
        using var inheritedScope = current.AccessMode == ControlPlaneAccessMode.TenantAdministration
            && binding.DataSource.ScopeRef == ResourceScopeRef.Instance
            && ownerScope == ResourceScopeRef.Tenant(current.Current.TenantId)
            ? requestScopes.PushInstance(current.Current) : null;
        StoredResource<DataSourceResource> source;
        try
        {
            source = await dataSources.ResolveForUseAsync(ns, binding.DataSource.Name,
                binding.DataSource.ScopeRef, ownerScope, cancellationToken);
        }
        catch (DataSourceValidationException exception)
        {
            throw new KnowledgeSourceValidationException(exception.Code, exception.Message);
        }
        var sourceScope = source.Value.ScopeRef
            ?? throw Error("knowledge_projection_data_source_scope_missing",
                $"Data Source '{source.Value.Address}' has no ownership scope.");
        if (source.Value.Definition.Dataset is not null && binding.AcquisitionTarget is not null)
            throw new KnowledgeSourceValidationException("knowledge_projection_target_incompatible", "Native datasets do not use historical acquisition targets.");
        KnowledgeInputFreshness.ValidateFallback(binding, source.Value.Definition.Dataset);
        if (source.Value.Definition.Dataset is not null)
            return new()
            {
                BindingName = binding.Name,
                DataSourceScopeRef = sourceScope,
                DataSourceNamespace = source.Value.Namespace,
                DataSourceName = source.Value.Name,
                DataSourceUid = source.Value.Uid,
                DataSourceGeneration = source.Value.Generation,
                DatasetDependencyHash = DatasetHash(source.Value),
                Store = source.Value.Definition.Dataset.Structured?.Destination,
                EntitySetUid = source.Value.Definition.Dataset.Structured?.EntitySetUid
            };
        var readiness = await dataSources.GetReadinessAsync(source.Value.Namespace, source.Value.Name,
            sourceScope, cancellationToken);
        var profile = readiness.Profile
            ?? throw Error("knowledge_projection_data_source_profile_missing",
                $"Data Source '{source.Value.Address}' has no resolved profile.");
        if (!readiness.Ready)
            throw Error("knowledge_projection_data_source_not_ready",
                $"Data Source '{source.Value.Address}' is not ready: {string.Join(' ', readiness.Issues)}");
        return new()
        {
            BindingName = binding.Name,
            DataSourceScopeRef = sourceScope,
            DataSourceNamespace = source.Value.Namespace,
            DataSourceName = source.Value.Name,
            DataSourceUid = source.Value.Uid,
            DataSourceGeneration = source.Value.Generation,
            ProfileScopeRef = profile.ScopeRef,
            ProfileNamespace = profile.Namespace,
            ProfileName = profile.Name,
            ProfileUid = profile.Uid,
            ProfileGeneration = profile.Generation,
            ProfileVersion = profile.Version,
            ProfileDefinitionHash = profile.DefinitionHash,
            ProfileDependencyHash = profile.DependencyHash
        };
    }

    public async Task<KnowledgeDataSourceBindingReadiness> GetReadinessAsync(
        ResourceScopeRef executionScope,
        ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding,
        ResolvedKnowledgeDataSourceBinding dependency,
        CancellationToken cancellationToken)
    {
        try
        {
            var source = await ResolveSourceAsync(executionScope, ownerNamespace, binding, dependency, cancellationToken);
            KnowledgeDataSourceBindingReadiness NotReady(string code, string message) =>
                new(binding.Name, source.Value.ScopeRef, source.Value.Uid, false, message, null)
                {
                    IssueDetail = new(code, new(source.Value.Name, source.Value.ScopeRef, source.Value.Namespace), source.Value.Uid)
                };

            if (!source.Value.Definition.Enabled)
                return NotReady("knowledge_projection_data_source_disabled",
                    $"Data Source '{source.Value.Address}' is disabled.");
            var values = await acquisitions.ListAsync(source.Value.Namespace, source.Value.Name,
                source.Value.ScopeRef, cancellationToken);
            var target = await ResolveTargetAsync(executionScope, ownerNamespace, source.Value, binding, cancellationToken);
            var latest = Compatible(values, source.Value, dependency, target, executionScope, binding.AcquisitionParameters).FirstOrDefault();
            if (binding.RefreshIfNecessary || source.Value.Definition.Dataset?.Lifecycle is not null)
                return new(binding.Name, source.Value.ScopeRef, source.Value.Uid, true, null, null);
            if (latest is null)
                return NotReady("knowledge_projection_acquisition_missing",
                    $"Data Source '{source.Value.Address}' has no successful acquisition with artifacts.");
            if (IsStale(binding, latest.CompletedAt))
                return NotReady("knowledge_projection_acquisition_stale",
                    $"Data Source acquisition '{latest.Name}' is older than the maximum age configured for binding '{binding.Name}'.");
            return new(binding.Name, source.Value.ScopeRef, source.Value.Uid, true, null, null);
        }
        catch (Exception exception) when (exception is ResourceReferenceOutsideScopeException
            or ResourceReferenceAmbiguousException or KnowledgeProjectionException)
        {
            return new(binding.Name, null, null, false, exception.Message, null)
            {
                IssueDetail = new(exception is KnowledgeProjectionException error ? error.Code : "knowledge_source_dependency_stale")
            };
        }
    }

    public async Task RevalidateAsync(ResourceScopeRef executionScope, ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding, ResolvedKnowledgeDataSourceBinding dependency,
        KnowledgeProjectionInputEvidence evidence, CancellationToken cancellationToken)
    {
        try { await RevalidateCoreAsync(executionScope, ownerNamespace, binding, dependency, evidence, cancellationToken); }
        catch (DataSourceAcquisitionException exception) { throw Error(exception.Code, exception.Message); }
        catch (DataSourceValidationException exception) { throw Error(exception.Code, exception.Message); }
        catch (StorageException exception) { throw Error(exception.Code, exception.Message); }
    }

    public async Task AuthorizeDeliveryAsync(ResourceScopeRef scope, KnowledgeProjectionInputEvidence evidence, CancellationToken ct)
    {
        try
        {
            var source = await dataSources.ResolveForUseAsync(evidence.DataSourceNamespace, evidence.DataSourceName, evidence.DataSourceScopeRef,
                scope, ct);
            var input = (await acquisitions.GetAsync(evidence.DataSourceNamespace, evidence.AcquisitionId, ct)).Value;
            if (!source.Value.Definition.Enabled || source.Value.Uid != evidence.DataSourceUid || input.Uid != evidence.AcquisitionUid
                || input.DataSourceUid != evidence.DataSourceUid || (input.LogicalScopeRef ?? input.ScopeRef) != scope)
                throw Error("projection_access_denied", "The exact Projection input is unavailable to this caller.");
        }
        catch (Exception exception) when (exception is DataSourceValidationException or DataSourceAcquisitionException
            or ResourceScopeAccessDeniedException or AuthorizationDeniedException)
        {
            throw Error("projection_access_denied", "The exact Projection input is unavailable to this caller.");
        }
    }

    private async Task RevalidateCoreAsync(ResourceScopeRef executionScope, ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding, ResolvedKnowledgeDataSourceBinding dependency,
        KnowledgeProjectionInputEvidence evidence, CancellationToken cancellationToken)
    {
        var source = await ResolveSourceAsync(executionScope, ownerNamespace, binding, dependency, cancellationToken);
        var acquisition = (await acquisitions.GetAsync(source.Value.Namespace, evidence.AcquisitionId, cancellationToken)).Value;
        var target = await ResolveTargetAsync(executionScope, ownerNamespace, source.Value, binding, cancellationToken);
        if (acquisition.Uid != evidence.AcquisitionUid
            || !Compatible([acquisition], source.Value, dependency, target, executionScope, binding.AcquisitionParameters).Any())
            throw Error("knowledge_projection_input_changed", "The accepted acquisition evidence no longer matches.");
        if (acquisition.DirectResult is { } direct) _ = await datasets.ReadDirectAsync(acquisition, direct.RequestId, cancellationToken);
        else if (acquisition.Dataset is not null) _ = await datasets.ReadAsync(acquisition, 0, 1, cancellationToken);
    }

    public Task<KnowledgeProjectionInputEvidence> ResolveAsync(ResourceScopeRef executionScope,
        ResourceNamespace ownerNamespace, KnowledgeDataSourceBinding binding, ResolvedKnowledgeDataSourceBinding dependency,
        string? acquisitionId, string requestId, CancellationToken cancellationToken) =>
        ResolveForProjectionAsync(executionScope, ownerNamespace, binding, dependency, acquisitionId,
            requestId, requestId, null, cancellationToken);

    public async Task<KnowledgeProjectionInputEvidence> ResolveForProjectionAsync(
        ResourceScopeRef executionScope,
        ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding,
        ResolvedKnowledgeDataSourceBinding dependency,
        string? acquisitionId,
        string requestId,
        string correlationId,
        FlowRunParent? parent,
        CancellationToken cancellationToken)
    {
        try { return await ResolveCoreAsync(executionScope, ownerNamespace, binding, dependency, acquisitionId, requestId, correlationId, parent, cancellationToken); }
        catch (DataSourceAcquisitionException exception) { throw Error(exception.Code, exception.Message); }
        catch (DataSourceValidationException exception) { throw Error(exception.Code, exception.Message); }
        catch (StorageException exception) { throw Error(exception.Code, exception.Message); }
    }

    private async Task<KnowledgeProjectionInputEvidence> ResolveCoreAsync(
        ResourceScopeRef executionScope,
        ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding,
        ResolvedKnowledgeDataSourceBinding dependency,
        string? acquisitionId,
        string requestId,
        string correlationId,
        FlowRunParent? parent,
        CancellationToken cancellationToken)
    {
        var source = await ResolveSourceAsync(executionScope, ownerNamespace, binding, dependency, cancellationToken);
        if (!source.Value.Definition.Enabled)
            throw Error("knowledge_projection_data_source_disabled", $"Data Source '{source.Value.Address}' is disabled.");
        var available = await acquisitions.ListAsync(source.Value.Namespace, source.Value.Name,
            source.Value.ScopeRef, cancellationToken);
        var target = await ResolveTargetAsync(executionScope, ownerNamespace, source.Value, binding, cancellationToken);
        var acquisitionParameters = binding.AcquisitionParameters;
        var compatible = Compatible(available, source.Value, dependency, target, executionScope, acquisitionParameters).ToArray();
        var acquisition = string.IsNullOrWhiteSpace(acquisitionId)
            ? compatible.FirstOrDefault(value => value.DirectResult is null || value.DirectResult.RequestId == requestId)
            : compatible.SingleOrDefault(value => string.Equals(value.Name, acquisitionId, StringComparison.Ordinal));
        var policy = source.Value.Definition.Dataset?.Lifecycle;
        var directOnly = source.Value.Definition.Dataset is { Retained: false };
        KnowledgeInputRefreshFailure? refreshFailure = null;
        var needsRefresh = KnowledgeInputFreshness.RequiresRefresh(acquisitionId, binding, policy, directOnly,
            acquisition?.CompletedAt, timeProvider);
        if (!needsRefresh && acquisition is { Dataset: not null, DirectResult: null } && policy is not null)
            try { _ = await datasets.ReadAsync(acquisition, 0, 1, cancellationToken); }
            catch (Exception exception) when (exception is DataSourceAcquisitionException or StorageException)
            { needsRefresh = string.IsNullOrWhiteSpace(acquisitionId); }
        if (needsRefresh)
        {
            var fallback = acquisition;
            string? refreshId = null;
            try
            {
                StoredResource<DataSourceAcquisitionResource> started;
                var refreshParameters = KnowledgeDefinitionSemantics.AcquisitionParameters(acquisitionParameters);
                try
                {
                    started = await acquisitions.StartAsync(source.Value.Namespace, source.Value.Name, source.Value.ScopeRef,
                        refreshParameters, correlationId, requestId, binding.AcquisitionTarget?.Name, parent, cancellationToken);
                }
                catch (DataSourceAcquisitionException exception) when (!directOnly && exception.Code == "data_source_acquisition_already_running")
                {
                    var running = (await acquisitions.ListAsync(source.Value.Namespace, source.Value.Name, source.Value.ScopeRef, cancellationToken))
                        .FirstOrDefault(value => MatchesAcquisition(value, source.Value, dependency, target, executionScope, refreshParameters)
                            && value.DirectResult is null && value.CreatedBy == current.Current.PrincipalId
                            && value.State is DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running)
                        ?? throw Error("knowledge_refresh_unavailable", "The concurrent refresh is unavailable.");
                    started = await acquisitions.GetAsync(running.Namespace, running.Name, cancellationToken);
                }
                refreshId = started.Value.Name;
                var deadline = timeProvider.GetUtcNow().AddMinutes(2);
                do
                {
                    acquisition = (await acquisitions.GetAsync(started.Value.Namespace, started.Value.Name, cancellationToken)).Value;
                    if (acquisition.State is not (DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running)) break;
                    if (timeProvider.GetUtcNow() >= deadline) throw Error("knowledge_refresh_timeout", "The acquisition refresh timed out.");
                    await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider, cancellationToken);
                } while (true);
                if (acquisition.State != DataSourceAcquisitionState.Succeeded)
                    throw Error(acquisition.ErrorCode ?? "knowledge_refresh_failed", "The required acquisition refresh failed.");
                if (acquisition.Dataset is not null && acquisition.DirectResult is null) _ = await datasets.ReadAsync(acquisition, 0, 1, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is KnowledgeProjectionException or DataSourceAcquisitionException or DataSourceValidationException or StorageException)
            {
                if (fallback is null || !KnowledgeInputFreshness.AllowsFallback(directOnly, binding, fallback, timeProvider)) throw;
                _ = await ResolveSourceAsync(executionScope, ownerNamespace, binding, dependency, cancellationToken);
                if (fallback.Dataset is not null) _ = await datasets.ReadAsync(fallback, 0, 1, cancellationToken);
                acquisition = fallback;
                refreshFailure = new(refreshId, exception switch
                {
                    KnowledgeProjectionException failure => failure.Code,
                    DataSourceAcquisitionException failure => failure.Code,
                    DataSourceValidationException failure => failure.Code,
                    StorageException failure => failure.Code,
                    _ => "knowledge_refresh_failed"
                }, timeProvider.GetUtcNow());
            }
        }
        if (acquisition is null)
            throw Error("knowledge_projection_acquisition_missing", $"Binding '{binding.Name}' has no matching acquisition.");
        _ = await ResolveSourceAsync(executionScope, ownerNamespace, binding, dependency, cancellationToken);
        var authorized = (await acquisitions.GetAsync(acquisition.Namespace, acquisition.Name, cancellationToken)).Value;
        if (authorized.Uid != acquisition.Uid
            || !Compatible([authorized], source.Value, dependency, target, executionScope, acquisitionParameters).Any())
            throw Error("knowledge_projection_input_changed", "The selected acquisition no longer matches this authorized binding.");
        acquisition = authorized;
        if (acquisition.State != DataSourceAcquisitionState.Succeeded || (acquisition.Manifest is null && acquisition.Content is null && acquisition.DirectResult is null)
            || acquisition.CompletedAt is null)
            throw Error("knowledge_projection_acquisition_not_ready", "The selected acquisition has no successful result.");
        if (refreshFailure is null && KnowledgeInputFreshness.IsStale(binding, policy, directOnly, acquisition.CompletedAt.Value, timeProvider))
            throw Error("knowledge_projection_acquisition_stale", "The selected acquisition exceeds its source freshness policy.");
        var selected = acquisition.Dataset is not null
            ? await NativeContentAsync(acquisition, requestId, cancellationToken)
            : acquisition.Manifest!.Artifacts
            .Where(value => value.Disposition == DataSourceArtifactDisposition.Publishable)
            .Select(value => new KnowledgeProjectionArtifact
            {
                ArtifactId = value.ArtifactId,
                Kind = value.Kind == DataSourceArtifactKind.Durable
                    ? KnowledgeArtifactKind.Durable : KnowledgeArtifactKind.Staged,
                Disposition = KnowledgeArtifactDisposition.Publishable,
                Name = value.Name,
                MediaType = value.MediaType,
                Digest = value.Digest
            }).ToArray();
        if (selected.Length == 0)
            throw Error("knowledge_projection_acquisition_empty",
                $"Data Source acquisition '{acquisition.Name}' exposes no publishable artifacts.");
        return new()
        {
            UsesAcquisitionLifecycle = policy is not null,
            AcquisitionTimeToLive = policy?.TimeToLive,
            InputLeaseId = acquisition.Dataset is not null && acquisition.DirectResult is null ? requestId : null,
            RefreshFailure = refreshFailure,
            DirectInput = acquisition.DirectResult is { } direct ? new(direct.Length, direct.Sha256, direct.ExpiresAt, direct.RequestId) : null,
            BindingName = binding.Name,
            DataSourceScopeRef = source.Value.ScopeRef!.Value,
            DataSourceUid = source.Value.Uid,
            DataSourceName = source.Value.Name,
            DataSourceNamespace = source.Value.Namespace,
            DataSourceGeneration = source.Value.Generation,
            AcquisitionTargetName = target?.Name,
            AcquisitionTargetUid = target?.Uid,
            DiscoveryId = target?.DiscoveryId,
            ChoiceId = target?.ChoiceId,
            AcquisitionId = acquisition.Name,
            AcquisitionUid = acquisition.Uid,
            AcquisitionFlowRunId = acquisition.FlowRunId,
            StorageInput = acquisition.Publication is { Target.Storage: { } storage } && acquisition.Content is { } content
                ? new(storage, content.Key, content.Version, content.Length, content.Sha256)
                : null,
            AcquiredAt = acquisition.CompletedAt.Value,
            AcquisitionComposition = JsonSerializer.SerializeToElement<object?>(acquisition.Dataset is { } native ? native : acquisition.Composition),
            AcquiredArtifacts = selected,
            PreparedArtifacts = selected
        };
    }

    public async Task ReleaseAsync(KnowledgeProjectionInputEvidence evidence, CancellationToken cancellationToken)
    {
        if (evidence.InputLeaseId is not { } requestId) return;
        try
        {
            var acquisition = await acquisitions.GetAsync(evidence.DataSourceNamespace, evidence.AcquisitionId, cancellationToken);
            await datasets.ReleaseProjectionLeaseAsync(acquisition.Value, requestId, cancellationToken);
        }
        catch (DataSourceAcquisitionException exception) { throw Error(exception.Code, exception.Message); }
    }

    private static string DatasetHash(DataSourceResource source) => Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes<object?>(source.Definition.Dataset is { } dataset
            && dataset.Lifecycle is null && dataset.Orchestration is null && dataset.Transformations.Count == 0 && dataset.Compositions.Count == 0
                ? new { dataset.Storage, dataset.Rule, dataset.Acquisition } : source.Definition.Dataset)));

    private static IEnumerable<DataSourceAcquisitionResource> Compatible(IEnumerable<DataSourceAcquisitionResource> values,
        DataSourceResource source, ResolvedKnowledgeDataSourceBinding dependency, DataSourceAcquisitionTargetResource? target,
        ResourceScopeRef scope, JsonElement? parameters) => values.Where(value => value.State == DataSourceAcquisitionState.Succeeded
            && value.CompletedAt is not null && value.ContentRetiredAt is null && !value.ContentRetirementPending
            && MatchesAcquisition(value, source, dependency, target, scope, parameters))
        .OrderByDescending(value => value.CompletedAt).ThenBy(value => value.Name, StringComparer.Ordinal);

    private static bool MatchesAcquisition(DataSourceAcquisitionResource value, DataSourceResource source,
        ResolvedKnowledgeDataSourceBinding dependency, DataSourceAcquisitionTargetResource? target, ResourceScopeRef scope, JsonElement? parameters) =>
        value.DataSourceUid == source.Uid && value.DataSourceScopeRef == source.ScopeRef
            && value.DataSourceGeneration == source.Generation && value.Target?.Uid == target?.Uid
            && value.Target?.Generation == target?.Generation && (value.LogicalScopeRef ?? value.ScopeRef) == scope
            && (value.Dataset is not null && source.Definition.Dataset is { } dataset
                ? (parameters is null || !parameters.Value.EnumerateObject().Any())
                    && JsonElement.DeepEquals(value.Parameters, dataset.Acquisition.Parameters)
                    && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(value.Dataset.Definition), JsonSerializer.SerializeToElement(dataset))
                : JsonElement.DeepEquals(value.Parameters, KnowledgeDefinitionSemantics.AcquisitionParameters(parameters))
                    && JsonElement.DeepEquals(value.SourceConfiguration, source.Definition.Configuration)
                    && value.Composition?.Profile is { } profile
                    && profile.Uid == dependency.ProfileUid && profile.Version == dependency.ProfileVersion
                    && profile.DefinitionHash == dependency.ProfileDefinitionHash && profile.DependencyHash == dependency.ProfileDependencyHash);

    private async Task<KnowledgeProjectionArtifact[]> NativeContentAsync(DataSourceAcquisitionResource acquisition, string requestId, CancellationToken cancellationToken)
    {
        if (acquisition.DirectResult is { } direct)
        {
            var value = await datasets.ReadDirectAsync(acquisition, requestId, cancellationToken);
            return ConsumedArtifacts(acquisition, value);
        }
        await datasets.AcquireProjectionLeaseAsync(acquisition, requestId, cancellationToken);
        try { return await ReadRetainedContentAsync(acquisition, cancellationToken); }
        catch
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), timeProvider);
            try { await datasets.ReleaseProjectionLeaseAsync(acquisition, requestId, timeout.Token); }
            catch (Exception exception) when (exception is ResourceConcurrencyException or DataSourceAcquisitionException
                or AuthorizationDeniedException or OperationCanceledException)
            { /* The lease expiry protects content if the immediate release cannot complete. */ }
            throw;
        }
    }

    private async Task<KnowledgeProjectionArtifact[]> ReadRetainedContentAsync(DataSourceAcquisitionResource acquisition, CancellationToken cancellationToken)
    {
        if (acquisition.Publication?.Store is not null)
            return acquisition.Manifest?.Artifacts.Where(artifact => artifact is
            { Kind: DataSourceArtifactKind.Durable, Disposition: DataSourceArtifactDisposition.Publishable })
                .Select(artifact => new KnowledgeProjectionArtifact
                {
                    ArtifactId = artifact.ArtifactId,
                    Kind = KnowledgeArtifactKind.Durable,
                    Disposition = KnowledgeArtifactDisposition.Publishable,
                    Name = artifact.Name,
                    MediaType = artifact.MediaType,
                    Digest = artifact.Digest,
                    RecordContract = acquisition.RecordContract
                }).ToArray() ?? [];

        var item = acquisition.Content ?? throw Error("knowledge_projection_acquisition_empty", "The acquisition has no content.");
        if (item.Length > (options ?? new()).MaximumObjectBytes) throw Error("knowledge_projection_input_too_large", "The native input exceeds the inline Flow limit.");
        using var buffer = new MemoryStream();
        var chunkSize = Math.Min((options ?? new()).TransferChunkBytes, acquisition.Dataset!.Definition.Rule.MaximumReadBytes);
        while (buffer.Length < item.Length)
        {
            Agentstration.Storage.Contracts.StorageObjectContent chunk;
            try
            {
                chunk = await datasets.ReadAsync(acquisition, buffer.Length,
                (int)Math.Min(chunkSize, item.Length - buffer.Length), cancellationToken);
            }
            catch (StorageException exception) when (exception.Code == "storage_content_limit_exceeded" && chunkSize > 1)
            {
                // The Storage owns its effective envelope. Discover a compatible bounded chunk
                // without copying physical restrictions into the Knowledge definition.
                chunkSize = Math.Max(1, chunkSize / 2);
                continue;
            }
            var bytes = Convert.FromBase64String(chunk.ContentBase64);
            if (bytes.Length == 0) throw Error("knowledge_projection_input_incomplete", "The acquired content is incomplete.");
            await buffer.WriteAsync(bytes, cancellationToken);
        }
        using var content = JsonDocument.Parse(buffer.ToArray());
        return ConsumedArtifacts(acquisition, content.RootElement);
    }

    private static KnowledgeProjectionArtifact[] ConsumedArtifacts(DataSourceAcquisitionResource acquisition, JsonElement records) =>
        DataSourceDatasetContent.Artifacts(acquisition, records).Select(artifact => new KnowledgeProjectionArtifact
        {
            ArtifactId = artifact.ArtifactId,
            Kind = KnowledgeArtifactKind.Inline,
            Disposition = KnowledgeArtifactDisposition.Publishable,
            Name = artifact.Name,
            MediaType = artifact.MediaType,
            Digest = artifact.Digest,
            ContentBase64 = artifact.ContentBase64,
            DataContract = artifact.DataContract,
            RecordContract = artifact.RecordContract,
            Provenance = artifact.Provenance ?? new Dictionary<string, string>()
        }).ToArray();

    private bool IsStale(KnowledgeDataSourceBinding binding, DateTimeOffset? completedAt) =>
        !KnowledgeFreshness.IsFresh(binding, completedAt, timeProvider);

    private async Task<StoredResource<DataSourceResource>> ResolveSourceAsync(
        ResourceScopeRef executionScope,
        ResourceNamespace ownerNamespace,
        KnowledgeDataSourceBinding binding,
        ResolvedKnowledgeDataSourceBinding dependency,
        CancellationToken cancellationToken)
    {
        var source = await dataSources.ResolveForUseAsync(dependency.DataSourceNamespace,
            dependency.DataSourceName, dependency.DataSourceScopeRef, executionScope, cancellationToken);
        if (source.Value.Uid != dependency.DataSourceUid
            || source.Value.Generation != dependency.DataSourceGeneration)
            throw Error("knowledge_projection_data_source_stale",
                $"Pinned Data Source dependency for binding '{binding.Name}' is stale.");
        var readiness = await dataSources.GetReadinessAsync(source.Value.Namespace, source.Value.Name,
            dependency.DataSourceScopeRef, cancellationToken);
        if (source.Value.Definition.Dataset is not null)
        {
            if (dependency.DatasetDependencyHash != DatasetHash(source.Value) || !readiness.Ready)
                throw Error("knowledge_projection_data_source_stale", "The native Data Source dependency is stale or unavailable.");
            return source;
        }
        var profile = readiness.Profile;
        if (profile is null
            || profile.ScopeRef != dependency.ProfileScopeRef
            || profile.Namespace != dependency.ProfileNamespace
            || !string.Equals(profile.Name, dependency.ProfileName, StringComparison.Ordinal)
            || profile.Uid != dependency.ProfileUid
            || profile.Generation != dependency.ProfileGeneration
            || !string.Equals(profile.Version, dependency.ProfileVersion, StringComparison.Ordinal)
            || !string.Equals(profile.DefinitionHash, dependency.ProfileDefinitionHash, StringComparison.Ordinal)
            || !string.Equals(profile.DependencyHash, dependency.ProfileDependencyHash, StringComparison.Ordinal))
            throw Error("knowledge_projection_data_source_profile_stale",
                $"Pinned Data Source Profile dependency for binding '{binding.Name}' is stale.");
        return source;
    }

    private async Task<DataSourceAcquisitionTargetResource?> ResolveTargetAsync(
        ResourceScopeRef executionScope, ResourceNamespace ownerNamespace, DataSourceResource source,
        KnowledgeDataSourceBinding binding, CancellationToken cancellationToken)
    {
        if (binding.AcquisitionTarget is null) return null;
        var stored = await references.ResolveAsync<DataSourceAcquisitionTargetResource>(binding.AcquisitionTarget,
            ownerNamespace, DataSourceResourceKinds.DataSourceAcquisitionTarget, executionScope, cancellationToken)
            ?? throw Error("knowledge_projection_acquisition_target_missing",
                $"Binding '{binding.Name}' cannot resolve acquisition target '{binding.AcquisitionTarget.Name}'.");
        if (stored.Value.DataSourceUid != source.Uid || stored.Value.DataSourceScopeRef != source.ScopeRef)
            throw Error("knowledge_projection_acquisition_target_mismatch",
                $"Acquisition target '{stored.Value.Name}' belongs to another Data Source.");
        if (!stored.Value.Enabled)
            throw Error("knowledge_projection_acquisition_target_disabled", $"Acquisition target '{stored.Value.Name}' is disabled.");
        var views = await targets.ListAsync(source.Namespace, source.Name, source.ScopeRef, cancellationToken);
        var view = views.Single(value => value.Target.Uid == stored.Value.Uid);
        if (view.Stale)
            throw Error("knowledge_projection_acquisition_target_stale", string.Join(' ', view.StalenessReasons));
        return stored.Value;
    }

    private static KnowledgeProjectionException Error(string code, string message) => new(code, message);
}

public sealed class KnowledgeProjectionFlowGateway(FlowRunService runs) : IKnowledgeProjectionFlowGateway
{
    public bool CoordinatesSnapshot => true;

    public async Task EnsureOrchestrationAsync(KnowledgeProjectionResource projection, CancellationToken token)
    {
        var input = JsonSerializer.SerializeToElement(new
        {
            projectionId = projection.Name,
            knowledgeSourceUid = projection.KnowledgeSourceUid,
            generation = projection.KnowledgeSourceGeneration
        });
        var id = projection.OrchestrationFlowRunId!;
        _ = await runs.EnsureRootAsync(new(id, new(KnowledgeProjectionService.OrchestrationFlowName),
            KnowledgeProjectionService.OrchestrationVersion, "local", FlowRunTrigger.Api, FlowInvocationOrigin.Api,
            projection.CreatedBy.ToString("D"), projection.Name, id, projection.CorrelationId, input,
            $"knowledge-projection:{projection.Name}", false, null, null, null, null, Scope(projection))
        {
            DefinitionScopeRef = ResourceScopeRef.Instance,
            VerifiedOrigin = projection.VerifiedOrigin,
            ProtectedPayloadOwner = projection.Address,
            AuthorityCoordinated = true
        }, token);
    }

    public Task ReportOrchestrationAsync(KnowledgeProjectionResource projection, KnowledgeProjectionStage? stage,
        FlowStepRunStatus status, FlowRunError? error, FlowOperationProgress? progress, JsonElement? output, CancellationToken token) =>
        runs.ReportAuthorityStepAsync(projection.OrchestrationFlowRunId!, Scope(projection) with { Delegation = null },
            stage?.ToString().ToLowerInvariant(), status, error, progress, output, token);

    private static FlowRunScope Scope(KnowledgeProjectionResource projection) =>
        new(projection.TenantId, new WorkspaceId(projection.WorkspaceId), projection.CreatedBy)
        { LogicalScopeRef = projection.LogicalScopeRef, Delegation = projection.VerifiedOrigin?.Delegation };

    public async Task<KnowledgeProjectionFlowRunResult> ExecuteAsync(
        KnowledgeProjectionFlowRunRequest request,
        CancellationToken cancellationToken)
    {
        var scope = new FlowRunScope(request.TenantId, new WorkspaceId(request.WorkspaceId), request.PrincipalId) { LogicalScopeRef = request.LogicalScopeRef, Delegation = request.VerifiedOrigin?.Delegation };
        try
        {
            var stored = await runs.EnsureRootAsync(new EnsureRootFlowRunCommand(
                request.RunId,
                new FlowId(request.Flow.Name, request.Flow.Namespace),
                request.Flow.Version,
                "local",
                FlowRunTrigger.Api,
                FlowInvocationOrigin.Api,
                request.CallerId,
                null,
                request.RunId,
                request.CorrelationId,
                request.Input,
                $"knowledge-projection:{request.RunId}",
                request.Flow.UsesActiveVersion,
                request.Parent?.RunId,
                null,
                null,
                null,
                scope)
            {
                VerifiedOrigin = request.VerifiedOrigin,
                ProtectedPayloadOwner = request.PayloadOwner,
                DefinitionScopeRef = request.Flow.ScopeRef,
                CausalParentStepName = request.Parent?.StepName,
                Compositions = request.Compositions,
                AcceptedCompositionSchemas = true,
                TransientPayloads = request.TransientPayloads
            }, cancellationToken);
            var completed = await AwaitCompletionAsync(stored.Value.Id, scope, cancellationToken);
            return Snapshot(completed.Value);
        }
        catch (KnowledgeProjectionException) { throw; }
        catch (Exception exception) when (exception is FlowValidationException or FlowNotFoundException)
        {
            throw new KnowledgeProjectionException("knowledge_projection_flow_rejected", exception.Message, exception);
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
                ?? throw new KnowledgeProjectionException("knowledge_projection_flow_run_missing",
                    $"Flow Run '{runId}' could not be reloaded.");
            if (stored.Value.Status.IsTerminal() || stored.Value.Status == FlowRunStatus.WaitingForInput)
                return stored;
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    private static KnowledgeProjectionFlowRunResult Snapshot(FlowRun run) => new(
        run.Id,
        run.Status switch
        {
            FlowRunStatus.Pending => KnowledgeProjectionState.Pending,
            FlowRunStatus.Running => KnowledgeProjectionState.Running,
            FlowRunStatus.WaitingForInput => KnowledgeProjectionState.WaitingForInput,
            FlowRunStatus.WaitingForChild => KnowledgeProjectionState.WaitingForChild,
            FlowRunStatus.Succeeded => KnowledgeProjectionState.Succeeded,
            FlowRunStatus.Cancelled => KnowledgeProjectionState.Cancelled,
            FlowRunStatus.TimedOut => KnowledgeProjectionState.TimedOut,
            _ => KnowledgeProjectionState.Failed
        },
        run.Output?.Clone(),
        run.Error?.Code,
        run.Error?.Message,
        run.CompletedAt);
}
