using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Security.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;

namespace Agentstration.Knowledge;

public sealed class KnowledgeSnapshotException(string code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
}

public sealed record KnowledgeDurableArtifactEvidence(
    string ArtifactId,
    string ProducerFlowRunId,
    string ProducerFlowStepId,
    string StorageFlowRunId,
    string MediaType,
    long Length,
    string Sha256,
    IReadOnlyDictionary<string, string> Provenance)
{
    public ResolvedDataContract? DataContract { get; init; }
    public ResolvedDataContract? RecordContract { get; init; }
    public StoragePublicationReference? Content { get; init; }
}

public interface IKnowledgeSnapshotArtifactResolver
{
    Task<IReadOnlyList<KnowledgeDurableArtifactEvidence>> ResolveAsync(
        Guid workspaceId,
        IReadOnlyList<string> artifactIds,
        CancellationToken cancellationToken);
}

public sealed class KnowledgeSnapshotService(
    IResourceStore store,
    ProjectionCompositionService sources,
    ICurrentRequestContext requestContext,
    IRequestContextScopeFactory requestScopes,
    IAuthorizationService authorization,
    IKnowledgeSnapshotArtifactResolver artifacts,
    ISecurityAuditWriter audit,
    TimeProvider timeProvider,
    IStoragePublicationGateway publications,
    KnowledgeDefinitionService? knowledgeDefinitions = null)
{
    public const int MaximumSnapshotArtifacts = 256;

    public async Task<KnowledgeSnapshotView> GetAsync(
        KnowledgeSnapshotId id,
        CancellationToken cancellationToken)
    {
        var administrative = KnowledgeOperationalRead.AdministrativeContext(requestContext);
        var context = administrative ?? RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsRead, cancellationToken);
        var scopeRef = ResourceScopeRef.Workspace(context.WorkspaceId);
        var snapshot = await RequireSnapshotAsync(scopeRef, id.Value, id.Namespace, cancellationToken);
        var observed = await LoadObservedAsync(SnapshotHistoryAddress(snapshot.Value, scopeRef), cancellationToken);
        return View(snapshot.Value, observed);
    }

    public async Task<IReadOnlyList<KnowledgeSnapshotView>> ListAsync(
        ProjectionId sourceId,
        CancellationToken cancellationToken)
    {
        var administrative = KnowledgeOperationalRead.AdministrativeContext(requestContext);
        var context = administrative ?? RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsRead, cancellationToken);
        var scopeRef = ResourceScopeRef.Workspace(context.WorkspaceId);
        var source = await RequireSourceAsync(KnowledgeOperationalRead.AdministrativeScope(requestContext) ?? scopeRef, sourceId, cancellationToken);
        // The store pages the whole Workspace. Filter each page but order the visible history globally.
        const int pageSize = 1000;
        var history = new List<KnowledgeSnapshotResource>();
        for (var skip = 0; ; skip += pageSize)
        {
            var page = await InWorkspaceAsync(() => store.ListExactAsync<KnowledgeSnapshotResource>(scopeRef,
                KnowledgeResourceKinds.KnowledgeSnapshot, skip, pageSize, cancellationToken));
            foreach (var item in page)
                if (item.Value.KnowledgeSourceUid == source.Value.Uid && IsVisible(item.Value, context))
                    history.Add(item.Value);
            if (page.Count < pageSize) break;
        }
        var current = CurrentHistoryAddress(scopeRef, source.Value, context);
        var states = new Dictionary<ScopedResourceAddress, StoredResource<KnowledgeSnapshotObservedResource>?>();
        var result = new List<KnowledgeSnapshotView>(history.Count);
        foreach (var snapshot in history.OrderByDescending(value => value.PublishedAt))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var address = SnapshotHistoryAddress(snapshot, scopeRef);
            if (!states.TryGetValue(address, out var observed))
                states.Add(address, observed = await LoadObservedAsync(address, cancellationToken));
            result.Add(View(snapshot, observed) with { IsCurrentDestination = address == current });
        }
        return result;
    }

    public async Task<KnowledgeSnapshotView?> GetActiveAsync(
        ProjectionId sourceId,
        CancellationToken cancellationToken)
    {
        var administrative = KnowledgeOperationalRead.AdministrativeContext(requestContext);
        var context = administrative ?? RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsRead, cancellationToken);
        var scopeRef = ResourceScopeRef.Workspace(context.WorkspaceId);
        var source = await RequireSourceAsync(KnowledgeOperationalRead.AdministrativeScope(requestContext) ?? scopeRef, sourceId, cancellationToken);
        var address = CurrentHistoryAddress(scopeRef, source.Value, context);
        var observed = await LoadObservedAsync(address, cancellationToken);
        if (observed?.Value.ActiveSnapshotName is null) return null;
        var snapshot = await RequireSnapshotAsync(scopeRef, observed.Value.ActiveSnapshotName, sourceId.Namespace, cancellationToken);
        if (snapshot.Value.Uid != observed.Value.ActiveSnapshotUid || SnapshotHistoryAddress(snapshot.Value, scopeRef) != address)
            throw Error("knowledge_snapshot_active_unavailable", "The active Knowledge Snapshot record is unavailable.");
        return View(snapshot.Value, observed) with { IsCurrentDestination = true };
    }

    public async Task<KnowledgeSnapshotResource> ResolveForRetrievalAsync(
        ProjectionId sourceId,
        string? snapshotName,
        CancellationToken cancellationToken)
    {
        var context = RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.RunsExecute, cancellationToken);
        var scopeRef = ResourceScopeRef.Workspace(context.WorkspaceId);
        var source = await RequireSourceAsync(KnowledgeOperationalRead.AdministrativeScope(requestContext) ?? scopeRef, sourceId, cancellationToken);
        StoredResource<KnowledgeSnapshotResource> snapshot;
        if (string.IsNullOrWhiteSpace(snapshotName))
        {
            var address = CurrentHistoryAddress(scopeRef, source.Value, context);
            var observed = await LoadObservedAsync(address, cancellationToken);
            if (observed?.Value.ActiveSnapshotName is null)
                throw Error("knowledge_snapshot_active_not_found",
                    $"KnowledgeSource '{source.Value.Address}' has no active Knowledge Snapshot.");
            snapshot = await RequireSnapshotAsync(scopeRef, observed.Value.ActiveSnapshotName,
                sourceId.Namespace, cancellationToken);
            if (snapshot.Value.Uid != observed.Value.ActiveSnapshotUid || SnapshotHistoryAddress(snapshot.Value, scopeRef) != address)
                throw Error("knowledge_snapshot_active_unavailable", "The active Knowledge Snapshot record is unavailable.");
        }
        else
        {
            snapshot = await RequireSnapshotAsync(scopeRef, snapshotName.Trim(), sourceId.Namespace, cancellationToken);
        }
        if (snapshot.Value.KnowledgeSourceUid != source.Value.Uid
            || snapshot.Value.KnowledgeSourceScopeRef is { } pinnedScope
                && pinnedScope != source.Value.ScopeRef)
            throw Error("knowledge_snapshot_source_mismatch",
                "The selected Knowledge Snapshot belongs to another KnowledgeSource.");
        // Existing content cursors may finish while their Snapshot is retiring.
        var state = await LoadObservedAsync(SnapshotHistoryAddress(snapshot.Value, scopeRef), cancellationToken);
        if (snapshot.Value.PublicationPartition is not null && state is null)
            throw Error("knowledge_snapshot_active_unavailable", "The Snapshot publication state is unavailable.");
        if (state?.Value.RetiredSnapshots.ContainsKey(snapshot.Value.Uid) == true)
            throw Error("knowledge_snapshot_content_retired", "The Snapshot content has been retired.");
        return snapshot.Value;
    }

    public async Task<KnowledgeSnapshotView> SelectActiveAsync(
        ProjectionId sourceId,
        string snapshotName,
        CancellationToken cancellationToken)
    {
        var context = RequireContext();
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.ResourcesWrite, cancellationToken);
        var scopeRef = ResourceScopeRef.Workspace(context.WorkspaceId);
        var source = await RequireSourceAsync(KnowledgeOperationalRead.AdministrativeScope(requestContext) ?? scopeRef, sourceId, cancellationToken);
        var snapshot = await RequireSnapshotAsync(scopeRef, snapshotName, sourceId.Namespace, cancellationToken);
        if (snapshot.Value.KnowledgeSourceUid != source.Value.Uid
            || snapshot.Value.KnowledgeSourceScopeRef is { } pinnedScope
                && pinnedScope != source.Value.ScopeRef
            || SnapshotHistoryAddress(snapshot.Value, scopeRef) != CurrentHistoryAddress(scopeRef, source.Value, context))
            throw Error("knowledge_snapshot_source_mismatch", "The Snapshot belongs to another Projection or output partition.");
        KnowledgeVersionResource? release = null;
        if (snapshot.Value.KnowledgeVersion is { } version)
        {
            try
            {
                release = await (knowledgeDefinitions ?? throw Error("knowledge_release_unavailable", "Knowledge release unavailable."))
                    .RequireReleaseAsync(version, KnowledgeOperationalRead.AdministrativeScope(requestContext) ?? scopeRef, true, cancellationToken);
                if (release.KnowledgeUid != snapshot.Value.KnowledgeUid || release.Version != snapshot.Value.ProducingVersion
                    || !release.Components!.Any(component => component.ProjectionUid == source.Value.Uid))
                    throw Error("knowledge_release_unavailable", "Knowledge release unavailable.");
            }
            catch (KnowledgeProjectionException exception) { throw Error(exception.Code, "Knowledge release unavailable."); }
        }
        await EnsureNewReadAllowedAsync(source.Value, snapshot.Value, cancellationToken);
        var unresolved = snapshot.Value.Artifacts.Where(value => value.Content is null).Select(value => value.ArtifactId).ToArray();
        if (unresolved.Length > 0)
            _ = await InWorkspaceAsync(() => artifacts.ResolveAsync(context.WorkspaceId, unresolved, cancellationToken));
        await ValidateContentAsync(snapshot.Value, cancellationToken);
        await SaveObservedAsync(scopeRef, source.Value, snapshot.Value, release, cancellationToken);
        await audit.WriteAsync(new(SecurityAuditActions.KnowledgeSnapshotActivated,
            ActorPrincipalId: context.PrincipalId, TenantId: context.TenantId,
            WorkspaceId: context.WorkspaceId, ReasonCode: snapshotName), cancellationToken);
        return new(snapshot.Value, KnowledgeSnapshotLifecycleState.Active) { IsCurrentDestination = true };
    }

    public async Task EnsureNewReadAllowedAsync(ProjectionResource source, KnowledgeSnapshotResource snapshot, CancellationToken cancellationToken)
    {
        var context = RequireContext();
        if (!IsVisible(snapshot, context) || snapshot.KnowledgeSourceUid != source.Uid)
            throw Error("knowledge_snapshot_not_found", "The Snapshot is unavailable to this caller.");
        var observed = await LoadObservedAsync(SnapshotHistoryAddress(snapshot, ResourceScopeRef.Workspace(context.WorkspaceId)), cancellationToken);
        if (snapshot.PublicationPartition is not null && observed is null)
            throw Error("knowledge_snapshot_active_unavailable", "The Snapshot publication state is unavailable.");
        if (observed?.Value.RetiringSnapshots.Contains(snapshot.Uid) == true || observed?.Value.RetiredSnapshots.ContainsKey(snapshot.Uid) == true
            || observed?.Value.RetirementPendingSnapshots.Contains(snapshot.Uid) == true)
            throw Error("knowledge_snapshot_content_retired", "This Snapshot no longer accepts new content leases.");
    }

    private static KnowledgeSnapshotView View(
        KnowledgeSnapshotResource snapshot,
        StoredResource<KnowledgeSnapshotObservedResource>? observed)
    {
        if (observed?.Value.RetiredSnapshots.TryGetValue(snapshot.Uid, out var retiredAt) == true)
        {
            return new(snapshot with { ContentRetiredAt = retiredAt }, KnowledgeSnapshotLifecycleState.Retired)
            { ContentAvailability = KnowledgeContentAvailability.Retired };
        }
        if (observed?.Value.RetiringSnapshots.Contains(snapshot.Uid) == true || observed?.Value.RetirementPendingSnapshots.Contains(snapshot.Uid) == true)
            return new(snapshot, KnowledgeSnapshotLifecycleState.Retiring);
        return new(snapshot, observed?.Value.ActiveSnapshotUid == snapshot.Uid
            ? KnowledgeSnapshotLifecycleState.Active
            : KnowledgeSnapshotLifecycleState.Superseded);
    }

    private async Task ValidateContentAsync(KnowledgeSnapshotResource snapshot, CancellationToken cancellationToken)
    {
        foreach (var item in snapshot.Artifacts.Where(value => value.Content is not null))
        {
            if (item.Content!.Length != item.Length || item.Content.Sha256 != item.Sha256)
                throw Error("knowledge_snapshot_content_invalid", "Snapshot content evidence is inconsistent.");
            try { _ = await publications.ReadAsync(item.Content, 0, 1, cancellationToken); }
            catch (StorageException exception) { throw Error(exception.Code, exception.Message); }
        }
    }

    private async Task SaveObservedAsync(
        ResourceScopeRef scopeRef,
        ProjectionResource source,
        KnowledgeSnapshotResource active,
        KnowledgeVersionResource? release,
        CancellationToken cancellationToken)
    {
        var address = SnapshotHistoryAddress(active, scopeRef);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var current = await LoadObservedAsync(address, cancellationToken);
            if (active.PublicationPartition is not null && current is null)
                throw Error("knowledge_snapshot_active_unavailable", "The Snapshot publication state is unavailable.");
            if (current?.Value.RetiringSnapshots.Contains(active.Uid) == true || current?.Value.RetiredSnapshots.ContainsKey(active.Uid) == true
                || current?.Value.RetirementPendingSnapshots.Contains(active.Uid) == true)
                throw Error("knowledge_snapshot_content_retired", "The selected Snapshot content has been retired.");
            var value = new KnowledgeSnapshotObservedResource
            {
                KnowledgeHeads = KnowledgeSnapshotQueryService.WithHead(current?.Value, active, release),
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
                KnowledgeSourceUid = source.Uid,
                ActiveSnapshotName = active.Name,
                ActiveSnapshotUid = active.Uid,
                LastProjectionId = active.ProjectionId,
                LastPublishedAt = active.PublishedAt,
                LastAttemptAt = timeProvider.GetUtcNow(),
                LastErrorCode = null,
                LastErrorMessage = null
            };
            try
            {
                _ = await InWorkspaceAsync(() => store.PutExactAsync(scopeRef, value, current?.ETag, current is null, cancellationToken));
                return;
            }
            catch (ResourceConcurrencyException) when (attempt < 2) { }
        }
        throw Error("knowledge_snapshot_selection_conflict", "The active Knowledge Snapshot changed concurrently.");
    }

    private Task<StoredResource<KnowledgeSnapshotObservedResource>?> LoadObservedAsync(
        ScopedResourceAddress address, CancellationToken cancellationToken) =>
        InWorkspaceAsync(() => store.GetExactAsync<KnowledgeSnapshotObservedResource>(address, cancellationToken));

    internal static ScopedResourceAddress DefaultHistoryAddress(ResourceScopeRef scope, ResourceNamespace ns, Guid sourceUid) =>
        Scoped(scope, ns, KnowledgeResourceKinds.KnowledgeSnapshotObservedState, $"snapshot-state-{sourceUid:N}");

    internal static ScopedResourceAddress SnapshotHistoryAddress(KnowledgeSnapshotResource snapshot, ResourceScopeRef scope) =>
        snapshot.PublicationPartition is { } partition && partition.ScopeRef == scope ? partition
            : DefaultHistoryAddress(scope, snapshot.KnowledgeSourceNamespace, snapshot.KnowledgeSourceUid);

    internal ScopedResourceAddress CurrentHistoryAddress(ResourceScopeRef scope, ProjectionResource source, RequestContext context) =>
        source.Definition.StructuredOutput is { } output
            ? KnowledgeProjectionService.StructuredHistoryAddress(scope, new(source.ScopeRef!.Value, source.Namespace, source.Kind, source.Name),
                source.Uid, KnowledgeOperationalRead.AdministrativeScope(requestContext), context.PrincipalId, output.Destination, output.EntitySetUid)
            : DefaultHistoryAddress(scope, source.Namespace, source.Uid);

    internal bool IsVisible(KnowledgeSnapshotResource snapshot, RequestContext context) =>
        snapshot.PublicationPartition is not { } partition || (partition.ScopeRef == ResourceScopeRef.Workspace(context.WorkspaceId)
            && snapshot.PublishedBy == context.PrincipalId && snapshot.LogicalScopeRef == KnowledgeOperationalRead.AdministrativeScope(requestContext));

    private async Task<StoredResource<ProjectionResource>> RequireSourceAsync(
        ResourceScopeRef executionScopeRef,
        ProjectionId id,
        CancellationToken cancellationToken)
    {
        try { return await sources.ResolveForUseAsync(id, executionScopeRef, cancellationToken); }
        catch (KnowledgeSourceNotFoundException)
        { throw Error("knowledge_snapshot_source_not_found", $"KnowledgeSource '{id}' was not found."); }
        catch (KnowledgeSourceValidationException exception)
        { throw Error(exception.Code, exception.Message); }
    }

    private async Task<StoredResource<KnowledgeSnapshotResource>> RequireSnapshotAsync(
        ResourceScopeRef scopeRef,
        string name,
        ResourceNamespace @namespace,
        CancellationToken cancellationToken)
    {
        var stored = await InWorkspaceAsync(() => store.GetExactAsync<KnowledgeSnapshotResource>(Scoped(scopeRef,
            @namespace, KnowledgeResourceKinds.KnowledgeSnapshot, name), cancellationToken));
        return stored is not null && IsVisible(stored.Value, RequireContext()) ? stored
            : throw Error("knowledge_snapshot_not_found", $"Knowledge Snapshot '{@namespace}/{name}' was not found.");
    }

    private async Task<T> InWorkspaceAsync<T>(Func<Task<T>> action)
    {
        if (requestContext.AccessMode == ControlPlaneAccessMode.System) return await action();
        using var workspace = requestScopes.Push(RequireContext());
        return await action();
    }

    private RequestContext RequireContext() => KnowledgeOperationalRead.AdministrativeContext(requestContext) ?? (requestContext.IsInitialized
        ? requestContext.Current
        : throw Error("knowledge_snapshot_context_required", "A Workspace request context is required."));
    private static bool SameDigest(string left, string right) =>
        string.Equals(left.Replace("sha256:", string.Empty, StringComparison.OrdinalIgnoreCase),
            right.Replace("sha256:", string.Empty, StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase);
    private static string Hash(JsonElement value) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(value.GetRawText())));
    private static string HashText(string value) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static ScopedResourceAddress Scoped(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string kind, string name) =>
        ScopedResourceAddress.Create(scopeRef, @namespace, kind, name);
    private static KnowledgeSnapshotException Error(string code, string message) => new(code, message);
}
