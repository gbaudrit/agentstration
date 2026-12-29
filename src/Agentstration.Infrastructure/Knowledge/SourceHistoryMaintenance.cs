using Agentstration.Artifacts;
using Agentstration.Artifacts.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Knowledge;

/// <summary>Retires producer-owned content after replacement, without deleting immutable provenance.</summary>
public sealed class SourceHistoryMaintenance(IResourceStore resources, ICurrentRequestContext current,
    IRequestContextScopeFactory scopes, IAuthorizationService authorization, IResourceAccessPolicyService access,
    IStorageContentGateway content, IStoragePublicationGateway publications, TimeProvider clock, IFlowRepository flowRuns,
    IStoreExecutionLeaseReader? executionLeases = null, KnowledgeProtectedFragments? fragments = null)
    : IDataSourceHistoryMaintenance, IKnowledgeHistoryMaintenance, IArtifactMaterializationAdmission
{
    private long sweep = -1;

    public Task MaintainAsync(DataSourceAcquisitionResource completed, CancellationToken ct) => MaintainAsync(completed, 0, ct);

    private async Task MaintainAsync(DataSourceAcquisitionResource completed, long round, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try { await MaintainDatasetAsync(completed, round, budget.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception exception) when (Expected(exception)) { }
    }
    private async Task MaintainDatasetAsync(DataSourceAcquisitionResource completed, long round, CancellationToken ct)
    {
        var context = Context(); var consumer = Consumer();
        if (context.WorkspaceId != completed.WorkspaceId || context.TenantId != completed.TenantId) return;
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsExecute, ct);
        StoredResource<DataSourceResource>? source;
        using (scopes.PushSystem()) source = await resources.GetExactAsync<DataSourceResource>(new(completed.DataSourceScopeRef,
            completed.DataSourceNamespace, DataSourceResourceKinds.DataSource, completed.DataSourceName), ct);
        if (source?.Value.Uid != completed.DataSourceUid || source.Value.Definition.Dataset?.Lifecycle is not { } policy) return;
        await EnsureUseAsync(source.Value, consumer, ct);
        var values = await WorkspaceListAsync<DataSourceAcquisitionResource>(DataSourceResourceKinds.DataSourceAcquisition, ct);
        var succeeded = values.Where(value => value.Value.DataSourceUid == source.Value.Uid && value.Value.State == DataSourceAcquisitionState.Succeeded
            && !value.Value.ProducerPublicationPending && value.Value.Content is not null && value.Value.ContentRetiredAt is null)
            .OrderByDescending(value => value.Value.CompletedAt).ThenByDescending(value => value.Value.Name, StringComparer.Ordinal).ToArray();
        var hasCurrentSuccess = values.Any(value => value.Value.DataSourceUid == source.Value.Uid
            && value.Value.DataSourceGeneration == source.Value.Generation && value.Value.State == DataSourceAcquisitionState.Succeeded
            && !value.Value.ProducerPublicationPending);
        var latest = succeeded.FirstOrDefault(value => value.Value.DataSourceGeneration == source.Value.Generation)
            ?? (hasCurrentSuccess ? null : succeeded.FirstOrDefault());
        if (succeeded.Length == 0) return;
        if (await HasActiveFlowAsync(ct)) return;
        var projections = await WorkspaceListAsync<KnowledgeProjectionResource>(KnowledgeResourceKinds.KnowledgeProjection, ct);
        var snapshots = await WorkspaceListAsync<KnowledgeSnapshotResource>(KnowledgeResourceKinds.KnowledgeSnapshot, ct);
        var snapshotStates = await WorkspaceListAsync<KnowledgeSnapshotObservedResource>(KnowledgeResourceKinds.KnowledgeSnapshotObservedState, ct);
        var retiredSnapshots = RetiredSnapshots(snapshotStates);
        var eligible = succeeded.Where(value => (latest is null || value.Value.Uid != latest.Value.Uid)
            && (!policy.KeepHistory || value.Value.CompletedAt + policy.HistoryRetention <= clock.GetUtcNow()));
        foreach (var candidate in Batch(eligible, round, 16, out _))
        {
            var item = candidate.Value;
            if (item.ProjectionLeases.Any(pair => pair.Value > clock.GetUtcNow())
                || projections.Any(projection => projection.Value.State == KnowledgeProjectionState.Running
                    && projection.Value.Inputs.Any(input => input.AcquisitionUid == item.Uid))
                || item.Manifest is { } manifest && projections.Any(projection =>
                    manifest.Artifacts.Any(artifact => RetainedDirectArtifact(projection.Value, artifact.ArtifactId)))
                || item.Publication?.Store is { } borrowed && (await HasStoreReferenceAsync(borrowed, ct)
                    || snapshots.Any(snapshot => !retiredSnapshots.Contains(SnapshotCoordinate(snapshot.Value, ResourceScopeRef.Workspace(context.WorkspaceId)))
                        && snapshot.Value.Artifacts.Any(artifact =>
                        artifact.BorrowedPublication && artifact.Content?.Store is { } retained
                        && retained.StoreUid == borrowed.StoreUid && retained.EntitySetUid == borrowed.EntitySetUid
                        && retained.PublicationId == borrowed.PublicationId && retained.PublicationDigest == borrowed.PublicationDigest)))) continue;
            try
            {
                var claimed = await InWorkspaceAsync(() => resources.PutExactAsync(item.ScopeRef!.Value, item with
                { Generation = checked(item.Generation + 1), ContentRetiringAt = clock.GetUtcNow() }, candidate.ETag, false, ct));
                if (await HasActiveFlowAsync(ct))
                {
                    _ = await InWorkspaceAsync(() => resources.PutExactAsync(item.ScopeRef!.Value, claimed.Value with
                    { Generation = checked(claimed.Value.Generation + 1), ContentRetiringAt = null, ContentRetirementPending = true }, claimed.ETag, false, ct));
                    continue;
                }
                var retired = item.Publication is { } publication
                    ? await publications.RetireAsync(publication, ct)
                    : await content.RetireAsync(DataSourceDatasetCompositionService.Target(item, consumer), item.Content!, ct);
                _ = await InWorkspaceAsync(() => resources.PutExactAsync(item.ScopeRef!.Value, claimed.Value with
                {
                    Generation = checked(claimed.Value.Generation + 1),
                    ContentRetiringAt = null,
                    ContentRetiredAt = retired ? clock.GetUtcNow() : null,
                    ContentRetirementPending = !retired
                }, claimed.ETag, false, ct));
            }
            catch (Exception exception) when (Expected(exception)) { }
        }
    }

    public Task MaintainAsync(ProjectionResource source, CancellationToken ct) => MaintainAsync(source, 0, ct);

    private async Task MaintainAsync(ProjectionResource source, long round, CancellationToken ct)
    {
        if (source.Definition.Lifecycle is not { } policy) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        var scope = ResourceScopeRef.Workspace(Context().WorkspaceId);
        var key = new ScopedResourceAddress(scope, source.Namespace, KnowledgeResourceKinds.KnowledgeSnapshotObservedState,
            $"snapshot-state-{source.Uid:N}");
        try
        {
            var runs = await WorkspaceListAsync<KnowledgeProjectionResource>(KnowledgeResourceKinds.KnowledgeProjection, budget.Token);
            var retained = runs.Where(item => item.Value.KnowledgeSourceUid == source.Uid && item.Value.OutputRetention is not null
                    && KnowledgeProjectionService.HistoryAddress(item.Value) is null && item.Value.State == KnowledgeProjectionState.Succeeded)
                .ToDictionary(item => item.Value.Uid, item => item.Value.OutputRetention!);
            await MaintainSnapshotsAsync(source, key, snapshot =>
                snapshot.KnowledgeSourceUid == source.Uid ? KeepPromisedRetention(retained.GetValueOrDefault(snapshot.ProjectionUid), policy) : null,
                false, round, budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception exception) when (Expected(exception)) { }
    }

    public Task MaintainAsync(KnowledgeProjectionResource projection, CancellationToken ct) => MaintainAsync(projection, 0, ct);

    private async Task MaintainAsync(KnowledgeProjectionResource projection, long round, CancellationToken ct)
    {
        if (KnowledgeProjectionService.HistoryAddress(projection) is not { } key
            || (projection.KnowledgeSourceScopeRef ?? projection.Projection?.Address.ScopeRef) is not { } owner
            || projection.State != KnowledgeProjectionState.Succeeded || projection.SnapshotName is null) return;
        var context = Context();
        if (projection.WorkspaceId != context.WorkspaceId || projection.TenantId != context.TenantId
            || projection.CreatedBy != context.PrincipalId || (projection.LogicalScopeRef ?? key.ScopeRef) != Consumer()) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var token = budget.Token;
            ProjectionResource? definition;
            using (scopes.PushSystem())
                definition = (await resources.GetExactAsync<ProjectionResource>(new(owner, projection.KnowledgeSourceNamespace,
                    ProjectionKinds.Projection, projection.KnowledgeSourceName), token))?.Value;
            if (definition?.Uid != projection.KnowledgeSourceUid || !definition.Definition.Enabled || definition.Definition.Lifecycle is not { } currentPolicy)
                return;
            var runs = await WorkspaceListAsync<KnowledgeProjectionResource>(KnowledgeResourceKinds.KnowledgeProjection, token);
            var members = runs.Where(item => item.Value.State == KnowledgeProjectionState.Succeeded
                    && item.Value.SnapshotName is not null && KnowledgeProjectionService.HistoryAddress(item.Value) == key)
                .ToDictionary(item => item.Value.Uid, item => item.Value);
            await MaintainSnapshotsAsync(definition, key, snapshot =>
            {
                if (!members.TryGetValue(snapshot.ProjectionUid, out var member) || member.SnapshotName != snapshot.Name
                    || member.OutputRetention is not { } accepted) return null;
                return KeepPromisedRetention(accepted, currentPolicy);
            }, true, round, token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception exception) when (Expected(exception)) { }
    }

    private static KnowledgeProjectionPolicy KeepPromisedRetention(KnowledgeProjectionPolicy? accepted, KnowledgeProjectionPolicy current) =>
        accepted is { KeepHistory: true } && (!current.KeepHistory || accepted.HistoryRetention >= current.HistoryRetention)
            ? accepted : current;

    private async Task MaintainSnapshotsAsync(Resource source, ScopedResourceAddress key,
        Func<KnowledgeSnapshotResource, KnowledgeProjectionPolicy?> policyFor, bool autonomous, long round, CancellationToken ct)
    {
        await authorization.EnsurePermissionAsync(Context(), AuthorizationPermissions.RunsExecute, ct);
        await EnsureUseAsync(source, Consumer(), ct);
        if (await HasActiveFlowAsync(ct)) return;
        var observed = await InWorkspaceAsync(() => resources.GetExactAsync<KnowledgeSnapshotObservedResource>(key, ct));
        if (observed is null || observed.Value.KnowledgeSourceUid != source.Uid) return;
        var all = (await WorkspaceListAsync<KnowledgeSnapshotResource>(KnowledgeResourceKinds.KnowledgeSnapshot, ct))
            .Select(item => item.Value).ToArray();
        var partition = all.Where(snapshot => autonomous ? snapshot.PublicationPartition == key : snapshot.PublicationPartition is null)
            .ToArray();
        if (autonomous && !partition.Any(snapshot => snapshot.Uid == observed.Value.ActiveSnapshotUid && policyFor(snapshot) is not null))
            return;
        var now = clock.GetUtcNow();
        var eligible = partition.Where(snapshot => !IsDesignated(observed.Value, snapshot.Uid)
            && !observed.Value.RetiredSnapshots.ContainsKey(snapshot.Uid) && policyFor(snapshot) is { } policy
            && (!policy.KeepHistory || snapshot.PublishedAt + policy.HistoryRetention <= now));
        foreach (var snapshot in Batch(eligible.OrderBy(value => value.PublishedAt).ThenBy(value => value.Uid), round, 16, out _))
        {
            try { await RetireSnapshotAsync(key, snapshot, all, autonomous, ct); }
            catch (Exception exception) when (Expected(exception)) { }
        }
    }

    private static bool IsDesignated(KnowledgeSnapshotObservedResource state, Guid uid) =>
        state.ActiveSnapshotUid == uid || state.KnowledgeHeads?.Values.Any(head => head.Uid == uid) == true;

    private async Task RetireSnapshotAsync(ScopedResourceAddress key, KnowledgeSnapshotResource snapshot,
        IReadOnlyList<KnowledgeSnapshotResource> all, bool autonomous, CancellationToken ct)
    {
        var scope = key.ScopeRef;
        var observed = await InWorkspaceAsync(() => resources.GetExactAsync<KnowledgeSnapshotObservedResource>(key, ct));
        if (observed is null || IsDesignated(observed.Value, snapshot.Uid) || observed.Value.RetiredSnapshots.ContainsKey(snapshot.Uid)) return;
        var pendingBeforeClaim = await WorkspaceListAsync<KnowledgeProjectionResource>(KnowledgeResourceKinds.KnowledgeProjection, ct);
        if (pendingBeforeClaim.Any(value => value.Value.Name == snapshot.ProjectionId && value.Value.State == KnowledgeProjectionState.Running)) return;
        var claimed = observed.Value.RetiringSnapshots.Contains(snapshot.Uid) ? observed
            : await InWorkspaceAsync(() => resources.PutExactAsync(scope, observed.Value with
            { Generation = checked(observed.Value.Generation + 1), RetiringSnapshots = [.. observed.Value.RetiringSnapshots, snapshot.Uid] }, observed.ETag, false, ct));
        if (await HasActiveFlowAsync(ct))
        {
            _ = await InWorkspaceAsync(() => resources.PutExactAsync(scope, claimed.Value with
            { Generation = checked(claimed.Value.Generation + 1), RetiringSnapshots = claimed.Value.RetiringSnapshots.Where(id => id != snapshot.Uid).ToArray() }, claimed.ETag, false, ct));
            return;
        }
        // The claim blocks new sessions. A session that crossed the claim must check again after its conditional write.
        var leases = await WorkspaceListAsync<KnowledgeReadSessionResource>(KnowledgeAccessService.SessionKind, ct);
        if (leases.Any(value => value.Value.SnapshotUid == snapshot.Uid && value.Value.ExpiresAt > clock.GetUtcNow())) return;
        var projections = await WorkspaceListAsync<KnowledgeProjectionResource>(KnowledgeResourceKinds.KnowledgeProjection, ct);
        if (projections.Any(value => value.Value.Name == snapshot.ProjectionId && value.Value.State == KnowledgeProjectionState.Running)) return;
        var states = await WorkspaceListAsync<KnowledgeSnapshotObservedResource>(KnowledgeResourceKinds.KnowledgeSnapshotObservedState, ct);
        if (states.Any(value => IsDesignated(value.Value, snapshot.Uid))) return;
        var retired = RetiredSnapshots(states);
        var success = true;
        var acquisitions = autonomous
            ? await WorkspaceListAsync<DataSourceAcquisitionResource>(DataSourceResourceKinds.DataSourceAcquisition, ct) : [];
        foreach (var artifact in snapshot.Artifacts)
        {
            if (artifact.BorrowedPublication) continue;
            if (artifact.Content is not { } reference) { success = false; continue; }
            var retainedBySnapshot = all.Any(other => other.Uid != snapshot.Uid && !retired.Contains(SnapshotCoordinate(other, scope))
                && other.Artifacts.Any(item => item.Content is { } retained && SamePublication(retained, reference)));
            if (retainedBySnapshot)
            {
                if (autonomous) success = false;
                continue;
            }
            if (autonomous && (acquisitions.Any(value => value.Value.ContentRetiredAt is null
                    && value.Value.Publication is { } retained && SamePublication(retained, reference))
                || projections.Any(item => RetainedDirectArtifact(item.Value, artifact.ArtifactId)))
                || reference.Store is { } storedPublication && await HasStoreReferenceAsync(storedPublication, ct))
            {
                success = false;
                continue;
            }
            var validationTarget = reference.Target with { Consumer = reference.Target.Consumer with { ConsumerScopeRef = Consumer() } };
            if (reference.Store is null) await content.ValidateAsync(validationTarget, ct);
            success &= await publications.RetireAsync(reference, ct);
        }
        if (success && snapshot.Artifacts.Any(a => a.ProtectedFragments is not null))
        {
            if (fragments is null) success = false;
            else await fragments.RetireAsync(snapshot, ct);
        }
        var latest = await InWorkspaceAsync(() => resources.GetExactAsync<KnowledgeSnapshotObservedResource>(key, ct));
        if (latest is null || IsDesignated(latest.Value, snapshot.Uid)) return;
        var retiredInPartition = latest.Value.RetiredSnapshots.ToDictionary(pair => pair.Key, pair => pair.Value);
        if (success) retiredInPartition[snapshot.Uid] = clock.GetUtcNow();
        _ = await InWorkspaceAsync(() => resources.PutExactAsync(scope, latest.Value with
        {
            Generation = checked(latest.Value.Generation + 1),
            RetiredSnapshots = retiredInPartition,
            RetiringSnapshots = latest.Value.RetiringSnapshots.Where(id => id != snapshot.Uid).ToArray(),
            RetirementPendingSnapshots = success ? latest.Value.RetirementPendingSnapshots.Where(id => id != snapshot.Uid).ToArray()
                : latest.Value.RetirementPendingSnapshots.Append(snapshot.Uid).Distinct().ToArray()
        }, latest.ETag, false, ct));
    }

    private static HashSet<(ScopedResourceAddress Partition, Guid Uid)> RetiredSnapshots(
        IEnumerable<StoredResource<KnowledgeSnapshotObservedResource>> histories) =>
        histories.SelectMany(value => value.Value.RetiredSnapshots.Keys.Select(uid =>
            (new ScopedResourceAddress(value.Value.ScopeRef!.Value, value.Value.Namespace, value.Value.Kind, value.Value.Name), uid))).ToHashSet();

    private static (ScopedResourceAddress Partition, Guid Uid) SnapshotCoordinate(KnowledgeSnapshotResource snapshot,
        ResourceScopeRef workspace) => (snapshot.PublicationPartition ?? new(workspace, snapshot.KnowledgeSourceNamespace,
            KnowledgeResourceKinds.KnowledgeSnapshotObservedState, $"snapshot-state-{snapshot.KnowledgeSourceUid:N}"), snapshot.Uid);

    private async Task<bool> HasStoreReferenceAsync(StoreMaterializationReference publication, CancellationToken ct)
    {
        StoreResource? store;
        using (scopes.PushSystem())
            store = (await resources.GetExactAsync<StoreResource>(publication.Address, ct))?.Value;
        if (store?.Uid != publication.StoreUid) return true;
        if (store.Producers.Any(binding => (binding.Configuration.Scope.EntitySetUid is null
                || binding.Configuration.Scope.EntitySetUid == publication.EntitySetUid)
            && binding.Publication?.References(publication.PublicationId, publication.PublicationDigest) == true))
            return true;
        var now = clock.GetUtcNow();
        if (store.Provisioning?.RetainedReferences.Any(item => item.ExpiresAt is null || item.ExpiresAt > now) == true)
            return true;
        foreach (var lease in store.Provisioning?.UseLeases ?? [])
        {
            if (lease.ExpiresAt is { } expiresAt)
            {
                if (expiresAt > now) return true;
                continue;
            }
            if (lease.ExecutionScope is not { } scope || executionLeases is null
                || await executionLeases.IsActiveAsync(scope, lease.GrantUid, ct))
                return true;
        }
        return false;
    }

    private static bool RetainedDirectArtifact(KnowledgeProjectionResource projection, string artifactId) =>
        projection is { Projection: not null, SnapshotName: null, State: KnowledgeProjectionState.Succeeded }
        && projection.Manifest?.Artifacts.Any(output => output.ArtifactId == artifactId) == true;

    private static bool SamePublication(StoragePublicationReference left, StoragePublicationReference right)
    {
        if (left.Target.Storage.StorageUid != right.Target.Storage.StorageUid) return false;
        if (right.Store is { } publication)
            return left.Store is { } retained && retained.StoreUid == publication.StoreUid && retained.EntitySetUid == publication.EntitySetUid
                && retained.PublicationId == publication.PublicationId && retained.PublicationDigest == publication.PublicationDigest;
        return left.Key == right.Key && left.Version == right.Version;
    }

    public async Task ReconcileAsync(CancellationToken ct)
    {
        IReadOnlyList<StoredResource<DataSourceAcquisitionResource>> acquisitions;
        IReadOnlyList<StoredResource<KnowledgeProjectionResource>> projections;
        using (scopes.PushSystem())
        {
            acquisitions = await resources.ListAllAsync<DataSourceAcquisitionResource>(DataSourceResourceKinds.DataSourceAcquisition, ct);
            projections = await resources.ListAllAsync<KnowledgeProjectionResource>(KnowledgeResourceKinds.KnowledgeProjection, ct);
        }
        var pass = Interlocked.Increment(ref sweep);
        var datasets = acquisitions.Where(value => value.Value.Dataset?.Definition.Lifecycle is not null
                && value.Value.State == DataSourceAcquisitionState.Succeeded)
            .GroupBy(value => (value.Value.WorkspaceId, value.Value.DataSourceUid)).OrderBy(group => group.Key);
        foreach (var group in Batch(datasets, pass, 32, out var datasetRound))
        {
            var item = group.OrderByDescending(value => value.Value.DataSourceGeneration).ThenByDescending(value => value.Value.CompletedAt).First().Value;
            if (item.CreatedBy == Guid.Empty || item.WorkspaceId == Guid.Empty || item.TenantId == Guid.Empty
                || item.VerifiedOrigin is not { IsValid: true }) continue;
            using var actor = Enter(RequestContext.Resume(item.CreatedBy, item.TenantId, item.WorkspaceId, item.VerifiedOrigin), item.LogicalScopeRef);
            await MaintainAsync(item, datasetRound, ct);
        }
        var sources = projections.Where(value => value.Value.State == KnowledgeProjectionState.Succeeded
            && KnowledgeProjectionService.HistoryAddress(value.Value) is null)
            .GroupBy(value => (value.Value.WorkspaceId, value.Value.KnowledgeSourceUid)).OrderBy(group => group.Key);
        foreach (var group in Batch(sources, pass, 32, out var sourceRound))
        {
            var item = group.OrderByDescending(value => value.Value.CreatedAt).First().Value;
            if (item.CreatedBy == Guid.Empty || item.WorkspaceId == Guid.Empty || item.TenantId == Guid.Empty || item.KnowledgeSourceScopeRef is not { } owner) continue;
            StoredResource<ProjectionResource>? source;
            using (scopes.PushSystem()) source = await resources.GetExactAsync<ProjectionResource>(new(owner,
                item.KnowledgeSourceNamespace, KnowledgeResourceKinds.Projection, item.KnowledgeSourceName), ct);
            if (source?.Value.Uid != item.KnowledgeSourceUid || source.Value.Definition.Lifecycle is null) continue;
            using var actor = Enter(RequestContext.Resume(item.CreatedBy, item.TenantId, item.WorkspaceId, item.VerifiedOrigin), item.LogicalScopeRef);
            await MaintainAsync(source.Value, sourceRound, ct);
        }
        var partitions = projections.Select(item => item.Value)
            .Where(item => item.State == KnowledgeProjectionState.Succeeded && item.SnapshotName is not null && item.TenantId != Guid.Empty)
            .GroupBy(KnowledgeProjectionService.HistoryAddress).Where(group => group.Key is not null)
            .OrderBy(group => group.Key!.Value.ScopeRef.Value, StringComparer.Ordinal)
            .ThenBy(group => group.Key!.Value.Name, StringComparer.Ordinal);
        foreach (var group in Batch(partitions, pass, 32, out var projectionRound))
        {
            var item = group.OrderByDescending(value => value.CreatedAt).ThenByDescending(value => value.Name, StringComparer.Ordinal).First();
            using var actor = Enter(RequestContext.Resume(item.CreatedBy, item.TenantId, item.WorkspaceId, item.VerifiedOrigin), item.LogicalScopeRef);
            await MaintainAsync(item, projectionRound, ct);
        }
    }

    // One bounded page per sweep. Advance the inner page only after visiting all partitions,
    // so retained references and read leases cannot indefinitely hide later candidates.
    private static IEnumerable<T> Batch<T>(IEnumerable<T> ordered, long pass, int size, out long round)
    {
        var items = ordered.ToArray();
        var pages = Math.Max(1, (items.Length + size - 1) / size);
        round = pass / pages;
        return items.Skip((int)(pass % pages) * size).Take(size);
    }

    private IDisposable Enter(RequestContext actor, ResourceScopeRef? logical) => logical?.Kind switch
    { ResourceScopeKind.Instance => scopes.PushInstance(actor), ResourceScopeKind.Tenant => scopes.PushTenantAdministration(actor), _ => scopes.Push(actor) };

    public async Task EnsureAsync(FlowRunArtifactId artifactId, CancellationToken cancellationToken)
    {
        var id = artifactId.ToString();
        var acquisitions = await WorkspaceListAsync<DataSourceAcquisitionResource>(DataSourceResourceKinds.DataSourceAcquisition, cancellationToken);
        if (acquisitions.Any(value => (value.Value.ContentRetiringAt is not null || value.Value.ContentRetiredAt is not null)
            && value.Value.Manifest?.Artifacts.Any(artifact => artifact.ArtifactId == id) == true))
            throw new ArtifactValidationException("artifact_source_content_retired", "This source result no longer accepts new local copies.");
        var snapshots = await WorkspaceListAsync<KnowledgeSnapshotResource>(KnowledgeResourceKinds.KnowledgeSnapshot, cancellationToken);
        var related = snapshots.Where(value => value.Value.Artifacts.Any(artifact => artifact.ArtifactId == id)).Select(value => value.Value.Uid).ToArray();
        if (related.Length == 0) return;
        var states = await WorkspaceListAsync<KnowledgeSnapshotObservedResource>(KnowledgeResourceKinds.KnowledgeSnapshotObservedState, cancellationToken);
        var closed = states.SelectMany(value => value.Value.RetiringSnapshots.Concat(value.Value.RetiredSnapshots.Keys)
            .Concat(value.Value.Name.StartsWith("projection-state-", StringComparison.Ordinal) ? value.Value.RetirementPendingSnapshots : [])).ToHashSet();
        if (related.All(closed.Contains))
            throw new ArtifactValidationException("artifact_source_content_retired", "This Snapshot no longer accepts new local copies.");
    }
    private async Task<bool> HasActiveFlowAsync(CancellationToken ct)
    {
        FlowRunKey? after = null;
        var scope = ResourceScopeRef.Workspace(Context().WorkspaceId);
        for (var pageNumber = 0; pageNumber < 10; pageNumber++)
        {
            var page = await flowRuns.ListRecoverableRunsAsync(after, 200, ct);
            if (page.Any(key => key.ScopeRef == scope)) return true;
            if (page.Count < 200) return false;
            after = page[^1];
        }
        return true; // An incomplete inventory must never authorize destructive cleanup.
    }

    private async Task EnsureUseAsync(Resource source, ResourceScopeRef consumer, CancellationToken ct)
    {
        if (!(await access.EvaluateAsync(new(source.Uid, source.ScopeRef!.Value, source.Namespace, source.Kind, source.Generation),
            consumer, ResourceAccessAction.Use, ct)).Allowed) throw new StorageException("storage_access_denied", "Content history is not authorized.", 403);
    }
    private async Task<IReadOnlyList<StoredResource<T>>> WorkspaceListAsync<T>(string kind, CancellationToken ct) where T : Resource
    {
        var scope = ResourceScopeRef.Workspace(Context().WorkspaceId);
        var result = new List<StoredResource<T>>();
        for (var skip = 0; skip < 10_000; skip += 1000)
        {
            var page = await InWorkspaceAsync(() => resources.ListExactAsync<T>(scope, kind, skip, 1000, ct));
            result.AddRange(page);
            if (page.Count < 1000) return result;
        }
        throw new StorageException("content_history_capacity", "The content history maintenance scan is bounded.");
    }
    private RequestContext Context() => current.Current;
    private ResourceScopeRef Consumer() => current.AccessMode switch
    {
        ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
        ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(Context().TenantId),
        ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(Context().WorkspaceId),
        _ => throw new InvalidOperationException("A governed history context is required.")
    };
    private async Task<T> InWorkspaceAsync<T>(Func<Task<T>> action)
    { using var workspace = scopes.Push(Context()); return await action(); }
    private static bool Expected(Exception exception) => exception is StorageException or ResourceConcurrencyException
        or AuthorizationDeniedException or ResourceScopeAccessDeniedException or DataSourceAcquisitionException;
}
