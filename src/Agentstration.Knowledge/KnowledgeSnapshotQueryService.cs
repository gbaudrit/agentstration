using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.Knowledge;

/// <summary>Server-side intersection of the admitted operation, its reviewed exposure and the caller's current grants.</summary>
public sealed record KnowledgeSnapshotAccess(KnowledgeVersionReference Version, ProjectionId Projection, Guid ProjectionUid,
    IReadOnlyList<KnowledgeContributionSelection> Members, string AuthorizationKey)
{
    public string? FixedSnapshotId { get; init; }
    public string? FixedArtifactId { get; init; }
}

/// <summary>Internal evidence for the governed reader. Never serialize this record as the Tool result.</summary>
public sealed record KnowledgeSnapshotRead(KnowledgeSnapshotResource Snapshot, KnowledgeSnapshotArtifact Artifact,
    StoreMaterializationReference Publication, string ProducingVersion);

public sealed partial class KnowledgeSnapshotQueryService(
    KnowledgeDefinitionService definitions, ProjectionCompositionService sources, KnowledgeSnapshotService snapshots,
    IKnowledgeProjectionInputResolver inputs, IResourceStore resources, ICurrentRequestContext current,
    IRequestContextScopeFactory scopes, IAuthorizationService authorization, IKnowledgeAccessTokenProtector protector,
    TimeProvider clock, KnowledgeAccessOptions? options = null)
{
    private sealed record Scope(KnowledgeSnapshotAccess Access, KnowledgeVersionResource Release, ProjectionResource Source,
        RequestContext Caller, ResourceScopeRef Workspace, ResourceScopeRef Consumer);

    public static string HeadKey(Guid knowledgeUid, int major) => FormattableString.Invariant($"{knowledgeUid:N}.{major}");

    internal static IReadOnlyDictionary<string, KnowledgeSnapshotHead>? WithHead(KnowledgeSnapshotObservedResource? previous,
        KnowledgeSnapshotResource snapshot, KnowledgeVersionResource? version)
    {
        if (version is null) return previous?.KnowledgeHeads;
        var heads = previous?.KnowledgeHeads?.ToDictionary() ?? new Dictionary<string, KnowledgeSnapshotHead>();
        heads[HeadKey(version.KnowledgeUid, KnowledgeDefinitionService.Major(version.Version))] = new(snapshot.Name, snapshot.Uid);
        return heads;
    }

    /// <summary>A null Snapshot selects the designated head once. Continuations and admitted choices always supply an exact ID.</summary>
    public async Task<KnowledgeSnapshotRead> ResolveAsync(KnowledgeSnapshotAccess access, string? snapshotId, string? artifactId,
        CancellationToken ct)
    {
        var scope = await AuthorizeAsync(access, false, ct);
        if (access.FixedSnapshotId is { } fixedId)
        {
            if (snapshotId is not null && snapshotId != fixedId) throw Unavailable();
            snapshotId = fixedId;
        }
        KnowledgeSnapshotHead? currentHead = null;
        if (snapshotId is null)
        {
            var partition = snapshots.CurrentHistoryAddress(scope.Workspace, scope.Source, scope.Caller);
            var state = await GetAsync<KnowledgeSnapshotObservedResource>(scope, partition, ct);
            var key = HeadKey(scope.Release.KnowledgeUid, KnowledgeDefinitionService.Major(scope.Release.Version));
            currentHead = state?.KnowledgeHeads?.GetValueOrDefault(key) ?? throw Unavailable();
            snapshotId = currentHead.SnapshotId;
        }
        var snapshot = await SnapshotAsync(scope, snapshotId, ct);
        if (currentHead is not null && (currentHead.Uid != snapshot.Uid
            || KnowledgeSnapshotService.SnapshotHistoryAddress(snapshot, scope.Workspace)
                != snapshots.CurrentHistoryAddress(scope.Workspace, scope.Source, scope.Caller))) throw Unavailable();
        var members = await MembersAsync(scope, snapshot, artifactId, ct);
        if (members.Length == 0) throw Unavailable();
        if (members.Length != 1)
            throw new KnowledgeSnapshotException("knowledge_documents_selection_required", "Choose one authorized Snapshot member.");
        var selected = members[0];
        return new(snapshot, selected, selected.Content!.Store!, snapshot.ProducingVersion!);
    }

    private async Task<Scope> AuthorizeAsync(KnowledgeSnapshotAccess access, bool discovery, CancellationToken ct)
    {
        if (access.Version is null || access.Projection.ScopeRef is null || access.ProjectionUid == Guid.Empty
            || access.Members is not { Count: > 0 and <= 128 } || string.IsNullOrWhiteSpace(access.AuthorizationKey)
            || access.Members.Any(member => member is null || member.DataSourceUid == Guid.Empty
                || string.IsNullOrWhiteSpace(member.BindingName)))
            throw Unavailable();
        var caller = KnowledgeOperationalRead.AdministrativeContext(current)
            ?? (current.IsInitialized ? current.Current : throw Unavailable());
        var workspace = ResourceScopeRef.Workspace(caller.WorkspaceId);
        var consumer = KnowledgeOperationalRead.AdministrativeScope(current) ?? workspace;
        await authorization.EnsurePermissionAsync(caller, discovery ? AuthorizationPermissions.RunsRead : AuthorizationPermissions.RunsExecute, ct);
        try
        {
            var release = await definitions.RequireReleaseAsync(access.Version, consumer, false, ct);
            var source = (await sources.ResolveForUseAsync(access.Projection, consumer, ct)).Value;
            if (source.Uid != access.ProjectionUid || source.ScopeRef != access.Projection.ScopeRef
                || !source.Definition.Enabled || source.Kind != ProjectionKinds.Projection
                || !release.Manifest!.Operations.Any(operation => (!discovery || operation.Discovery && operation.Exact)
                    && release.Components!.Any(component => component.Unit == operation.Unit && component.Query == operation.Query
                        && component.ProjectionUid == source.Uid && access.Members.All(member => component.SourceUid == member.DataSourceUid
                            && operation.Members.Contains(member.BindingName, StringComparer.Ordinal)))))
                throw Unavailable();
            return new(access, release, source, caller, workspace, consumer);
        }
        catch (Exception ex) when (ex is KnowledgeSourceNotFoundException or KnowledgeSourceValidationException
            or KnowledgeProjectionException or ResourceScopeAccessDeniedException)
        { throw Unavailable(); }
    }

    private async Task<T?> GetAsync<T>(Scope scope, ScopedResourceAddress address, CancellationToken ct) where T : Resource
    {
        if (address.ScopeRef != scope.Workspace) throw Unavailable();
        using var workspace = scopes.Push(scope.Caller);
        return (await resources.GetExactAsync<T>(address, ct))?.Value;
    }

    private async Task<KnowledgeSnapshotResource> SnapshotAsync(Scope scope, string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 200) throw Unavailable();
        return await GetAsync<KnowledgeSnapshotResource>(scope,
            new(scope.Workspace, scope.Source.Namespace, KnowledgeResourceKinds.KnowledgeSnapshot, id), ct) ?? throw Unavailable();
    }

    private async Task<KnowledgeSnapshotArtifact[]> MembersAsync(Scope scope, KnowledgeSnapshotResource snapshot,
        string? artifactId, CancellationToken ct)
    {
        var source = scope.Source;
        if (snapshot.KnowledgeVersion is not { } producer || snapshot.KnowledgeUid != scope.Release.KnowledgeUid
            || snapshot.KnowledgeSourceUid != source.Uid || snapshot.KnowledgeSourceScopeRef != source.ScopeRef
            || snapshot.KnowledgeSourceName != source.Name || snapshot.KnowledgeSourceNamespace != source.Namespace
            || snapshot.ScopeRef != scope.Workspace || snapshot.Namespace != source.Namespace
            || snapshot.Uid == Guid.Empty || snapshot.ProjectionUid == Guid.Empty
            || snapshot.LogicalScopeRef != KnowledgeOperationalRead.AdministrativeScope(current)
            || scope.Access.FixedSnapshotId is { } fixedId && snapshot.Name != fixedId
            || !snapshots.IsVisible(snapshot, scope.Caller)) return [];
        try
        {
            var release = await definitions.RequireReleaseAsync(producer, scope.Consumer, false, ct);
            if (release.Knowledge != scope.Release.Knowledge || release.KnowledgeUid != scope.Release.KnowledgeUid
                || !release.Components!.Any(component => component.ProjectionUid == source.Uid)
                || release.Version != snapshot.ProducingVersion
                || KnowledgeDefinitionService.Major(release.Version) != KnowledgeDefinitionService.Major(scope.Release.Version)) return [];
        }
        catch (Exception ex) when (ex is KnowledgeProjectionException or ResourceScopeAccessDeniedException) { return []; }
        var address = KnowledgeSnapshotService.SnapshotHistoryAddress(snapshot, scope.Workspace);
        var state = await GetAsync<KnowledgeSnapshotObservedResource>(scope, address, ct);
        if (state is null || state.KnowledgeSourceUid != source.Uid || state.RetiredSnapshots.ContainsKey(snapshot.Uid)
            || state.RetiringSnapshots.Contains(snapshot.Uid) || state.RetirementPendingSnapshots.Contains(snapshot.Uid)) return [];

        var members = new List<KnowledgeSnapshotArtifact>();
        foreach (var artifact in snapshot.Artifacts)
        {
            if (artifactId is not null && artifact.ArtifactId != artifactId
                || scope.Access.FixedArtifactId is { } fixedArtifact && artifact.ArtifactId != fixedArtifact
                || artifact.Contribution is not { } contribution || !scope.Access.Members.Contains(contribution)
                || DirectInput(snapshot, artifact) is not { } input) continue;
            try
            {
                // Checks only retained acquisition identity and source Use. Never prepares inputs or calls a provider.
                await inputs.AuthorizeDeliveryAsync(scope.Consumer, input, ct);
                members.Add(artifact);
            }
            catch (Exception ex) when (ex is KnowledgeProjectionException or ResourceScopeAccessDeniedException or AuthorizationDeniedException)
            {
                // A disallowed sibling is not part of this caller's metadata or content selection.
            }
        }
        return members.ToArray();
    }

    private static KnowledgeProjectionInputEvidence? DirectInput(KnowledgeSnapshotResource snapshot, KnowledgeSnapshotArtifact artifact)
    {
        if (artifact.Contribution is not { } contribution || contribution.BindingName == "derived"
            || string.IsNullOrWhiteSpace(artifact.ArtifactId) || artifact.Content?.Store is not { } publication
            || artifact.Content.Key != publication.PublicationId || artifact.Content.Version != publication.PublicationDigest
            || artifact.Content.Length != artifact.Length || artifact.Content.Sha256 != artifact.Sha256
            || publication.StoreUid == Guid.Empty || publication.EntitySetUid == Guid.Empty || publication.ModelRevisionUid == Guid.Empty
            || string.IsNullOrWhiteSpace(publication.PublicationId) || string.IsNullOrWhiteSpace(publication.PublicationDigest)
            || string.IsNullOrWhiteSpace(publication.ModelDigest) || publication.Members is null) return null;
        var prepared = artifact.PreparedArtifactId ?? artifact.ArtifactId;
        var candidates = snapshot.ProjectionInputs.SelectMany(input =>
            input.PreparedArtifacts.Where(value => value.ArtifactId == prepared).Select(_ => input)).Take(2).ToArray();
        if (candidates is not [var matched] || matched.BindingName != contribution.BindingName
            || matched.DataSourceUid != contribution.DataSourceUid || matched.AcquisitionUid == Guid.Empty
            || string.IsNullOrWhiteSpace(matched.AcquisitionId)) return null;
        return matched;
    }

    private static KnowledgeSnapshotException Unavailable() =>
        new("knowledge_snapshot_member_unavailable", "The requested Snapshot member is unavailable.");
}
