using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure.Knowledge;

/// <summary>The Knowledge contract determines the Query. A Projection supplies only attested data.</summary>
internal sealed class PublishedSnapshotGateway(KnowledgeDefinitionService definitions, IServiceProvider services,
    ICurrentRequestContext current, TimeProvider clock) : IDataSourceSnapshotGateway
{
    private const string StateType = "knowledge-current-snapshot";
    private KnowledgeSnapshotQueryService Snapshots => services.GetRequiredService<KnowledgeSnapshotQueryService>();

    public Task<SnapshotAdmission> AuthorizeAsync(DataSourceQueryVersionResource anchor, string? release,
        DataSourceSnapshotTool? tool, SnapshotCaller? caller, ResourceScopeRef consumer, CancellationToken ct) => Guard(async () =>
    {
        var policy = anchor.Definition.Snapshot ?? throw Invalid();
        var address = Address(anchor, policy);
        if (caller?.AdmittedRelease is not null && caller.AdmittedRelease != release) throw Invalid();
        KnowledgeVersionResource approved;
        if (tool is not null)
        {
            approved = (await definitions.GetVersionAsync(address, tool.Release, ct)).Value;
            if (!tool.FollowMajor && release is not null && release != approved.Version) throw Invalid();
        }
        else
        {
            // A direct named execution may pin an exact publication, never another Query with matching fields.
            var versions = await definitions.ListVersionsAsync(address, 0, int.MaxValue, ct);
            approved = versions.Where(v => (release is null || release == v.Version)
                && v.Components?.Any(c => c.QueryUid == anchor.QueryUid && c.QueryVersionUid == anchor.Uid
                    && c.Unit == policy.Unit && c.Query == anchor.QueryName) == true
                && KnowledgeDefinitionService.Major(v.Version) == policy.Major)
                .MaxBy(v => Version.Parse(v.Version)) ?? throw Invalid();
        }
        if (approved.KnowledgeUid != policy.KnowledgeUid || approved.Components?.Any(c => c.Unit == policy.Unit
            && c.Query == anchor.QueryName && c.QueryUid == anchor.QueryUid && c.QueryVersionUid == anchor.Uid) != true)
            throw Invalid();
        var baseline = Operation(approved, anchor, policy);
        if (baseline.QueryVersion != anchor.Version || baseline.DefinitionDigest != anchor.DefinitionDigest
            || baseline.ContractDigest != anchor.ContractDigest) throw Invalid();
        if (tool is not null)
        {
            var logical = baseline.Tools.SingleOrDefault(t => t.Name == tool.Name && t.Version == tool.Version) ?? throw Invalid();
            if (logical.Fixed != (tool.FixedSnapshotId is not null) || tool.Current && !logical.Current
                || tool.Exact && !logical.Exact || tool.Discovery && !logical.Discovery
                || logical.ContractDigest != KnowledgeDefinitionService.ToolDigest(anchor, logical))
                throw Invalid();
        }
        var grant = new KnowledgeReleaseGrant(policy.Unit, anchor.QueryName,
            tool?.Discovery == true ? [] : tool?.FieldRights ?? baseline.Fields,
            tool?.Members ?? baseline.Members, tool?.Current ?? baseline.Current,
            tool is null ? baseline.Exact : tool.Exact || tool.FixedSnapshotId is not null, tool is null ? [] : [tool.Name])
        { Discovery = tool?.Discovery ?? baseline.Discovery };
        var authorization = new KnowledgeReleasePolicy(policy.Major, tool?.FollowMajor == true ? null : approved.Version)
        { Grants = [grant] };
        var selected = release is null || release == approved.Version
            ? await definitions.ResolveReleaseAsync(KnowledgeDefinitionService.Reference(approved),
                release is null ? authorization : authorization with { ExactVersion = approved.Version }, consumer, ct)
            : await RequireVersionAsync(address, release, consumer, ct);
        if (selected.KnowledgeUid != approved.KnowledgeUid || selected.Components?.Any(c => c.Unit == policy.Unit
            && c.Query == anchor.QueryName && c.QueryUid == anchor.QueryUid) != true) throw Invalid();
        var operation = KnowledgeDefinitionService.RequireOperation(selected, authorization, policy.Unit, anchor.QueryName, tool?.Name);
        if (tool?.Discovery != true && !operation.Fields.Where(f => f.Return).Select(f => f.Name).Order()
            .SequenceEqual(baseline.Fields.Where(f => f.Return).Select(f => f.Name).Order())) throw Invalid();
        var user = current.Current;
        var authority = Hash(new
        {
            consumer,
            user.PrincipalId,
            user.WorkspaceId,
            user.TenantId,
            user.VerifiedOrigin,
            anchor.QueryUid,
            anchor.Uid,
            selected.Digest,
            operation,
            tool,
            caller
        });
        return new SnapshotAdmission(selected.Version, selected.Digest, operation.QueryVersion, operation.DefinitionDigest,
            operation.ContractDigest, operation.Fields, operation.Members, operation.Current, operation.Exact, operation.Discovery, authority);
    });

    public Task<SnapshotTarget> ResolveAsync(DataSourceQueryVersionResource version, SnapshotAdmission admission, SnapshotCaller? caller,
        string? snapshot, string? contribution, string? artifact, ResourceScopeRef consumer, CancellationToken ct) => Guard(async () =>
    {
        // A metadata-only grant cannot be reused as a content capability.
        if (!admission.Current && !admission.Exact) throw Invalid();
        var access = await AccessAsync(version, admission, consumer, contribution, ct);
        var selected = snapshot is null && caller is { Invocation: not null, RunId: not null }
            ? await CurrentAsync(access, caller, admission, consumer, artifact, ct)
            : await Snapshots.ResolveAsync(access, snapshot, artifact, ct);
        var policy = version.Definition.Snapshot!;
        var publication = selected.Publication;
        var retained = selected.Artifact;
        if (retained.Content is null || retained.Contribution is null || string.IsNullOrEmpty(publication.PublicationDigest)
            || publication.StoreUid == Guid.Empty || publication.EntitySetUid == Guid.Empty
            || !admission.Members.Contains(retained.Contribution.BindingName, StringComparer.Ordinal))
            throw Invalid();
        var evidence = new DataSourceSnapshotEvidence(policy.Knowledge, admission.Release, admission.ReleaseDigest,
            policy.Projection, selected.Snapshot.Name, selected.ProducingVersion, retained.Contribution.BindingName,
            retained.ArtifactId, publication.PublicationDigest,
            version.Definition.Selection.ReadModelRevisionUid ?? publication.ModelRevisionUid, caller?.ToolName, caller?.ToolVersion);
        return new SnapshotTarget(publication, retained.Content.Target.Consumer, evidence)
        { ReferenceSnapshotUid = retained.ProtectedFragments is null ? selected.Snapshot.Uid : null };
    });

    public Task<JsonElement> ListAsync(DataSourceQueryVersionResource version, SnapshotAdmission admission,
        DataSourceSnapshotSearch search, ResourceScopeRef consumer, CancellationToken ct) => Guard(async () =>
    {
        if (!admission.Discovery) throw Invalid();
        var access = await AccessAsync(version, admission, consumer, null, ct);
        var page = await Snapshots.ListAsync(access, new(search.PublishedFrom, search.PublishedBefore, search.PageSize, search.Cursor), ct);
        return JsonSerializer.SerializeToElement(new
        {
            Items = page.Items.Select(item => new
            {
                item.SnapshotId,
                item.PublishedAt,
                item.ProducingVersion,
                Members = item.Members.Select(m => new { Contribution = m.Contribution.BindingName, m.ArtifactId })
            }),
            page.NextCursor,
            Result = new { page.CursorExpiresAt }
        }, JsonSerializerOptions.Web);
    });

    private async Task<KnowledgeSnapshotAccess> AccessAsync(DataSourceQueryVersionResource query, SnapshotAdmission admission,
        ResourceScopeRef consumer, string? member, CancellationToken ct)
    {
        var policy = query.Definition.Snapshot ?? throw Invalid();
        var release = await RequireVersionAsync(Address(query, policy), admission.Release, consumer, ct);
        if (release.Digest != admission.ReleaseDigest || release.KnowledgeUid != policy.KnowledgeUid
            || release.Components?.Any(c => c.Unit == policy.Unit && c.QueryUid == query.QueryUid
                && c.QueryVersionUid == query.Uid) != true) throw Invalid();
        var members = admission.Members.Where(name => member is null || member == name)
            .Select(name => new KnowledgeContributionSelection(name, query.Definition.Selection.SourceUid)).ToArray();
        return new(KnowledgeDefinitionService.Reference(release), new(policy.Projection, query.Namespace, query.ScopeRef),
            policy.ProjectionUid, members, admission.Authority);
    }

    private async Task<KnowledgeVersionResource> RequireVersionAsync(ScopedResourceAddress address, string version,
        ResourceScopeRef consumer, CancellationToken ct)
    {
        var exact = (await definitions.GetVersionAsync(address, version, ct)).Value;
        return await definitions.RequireReleaseAsync(KnowledgeDefinitionService.Reference(exact), consumer, false, ct);
    }

    private static KnowledgeReleaseOperation Operation(KnowledgeVersionResource release, DataSourceQueryVersionResource query,
        DataSourceSnapshotPolicy policy) => release.Manifest?.Operations.SingleOrDefault(o =>
            o.Unit == policy.Unit && o.Query == query.QueryName) ?? throw Invalid();

    private static ScopedResourceAddress Address(DataSourceQueryVersionResource query, DataSourceSnapshotPolicy policy) =>
        new(query.ScopeRef!.Value, query.Namespace, KnowledgeKinds.Knowledge, policy.Knowledge);

    private sealed record Pin(string Name, Guid Uid);

    private async Task<KnowledgeSnapshotRead> CurrentAsync(KnowledgeSnapshotAccess access, SnapshotCaller caller,
        SnapshotAdmission admission, ResourceScopeRef consumer, string? artifact, CancellationToken ct)
    {
        var user = current.Current;
        var scope = caller.ExecutionScope ?? consumer;
        var key = Hash(new
        {
            consumer,
            scope,
            user.PrincipalId,
            user.WorkspaceId,
            user.TenantId,
            user.VerifiedOrigin,
            caller.RunId,
            caller.Invocation,
            caller.Transient,
            access.ProjectionUid,
            admission.ReleaseDigest
        });
        var states = services.GetRequiredService<IRuntimeExecutionStateStore>();
        // Only the logical reference is durable. An evictable cache could redirect retries after a restart.
        async Task<Pin?> LoadAsync() =>
            (await states.GetExactAsync(scope, caller.RunId!, StateType, key, ct))?.Payload.Deserialize<Pin>();

        var saved = await LoadAsync();
        if (saved is null)
        {
            var head = await Snapshots.ResolveAsync(access, null, artifact, ct);
            var proposed = new Pin(head.Snapshot.Name, head.Snapshot.Uid);
            if (await states.TryCreateAsync(new(scope, caller.RunId!, StateType, key,
                JsonSerializer.SerializeToElement(proposed), clock.GetUtcNow()), ct)) return head;
            saved = await LoadAsync() ?? throw Invalid();
        }
        if (saved is null) throw Invalid();
        var selected = await Snapshots.ResolveAsync(access, saved.Name, artifact, ct);
        return selected.Snapshot.Uid == saved.Uid ? selected : throw Invalid();
    }

    private static string Hash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web)));

    private static DataSourceValidationException Invalid() =>
        new("data_source_query_snapshot_unavailable", "The requested Knowledge evidence is unavailable.");

    private static async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (KnowledgeSnapshotException e) { throw new DataSourceValidationException(e.Code, "The Snapshot selection is unavailable."); }
        catch (KnowledgeProjectionException) { throw Invalid(); }
        catch (KnowledgeSourceNotFoundException) { throw Invalid(); }
    }
}
