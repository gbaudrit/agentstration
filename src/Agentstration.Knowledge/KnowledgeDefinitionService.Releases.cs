using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Knowledge;

public sealed partial class KnowledgeDefinitionService
{
    // Serializes the compatibility check and the immutable create on this Core, including administrative state changes.
    private readonly SemaphoreSlim releaseGate = new(1, 1);

    public static int Major(string version) => SemanticVersion(version).Major;

    private static Version SemanticVersion(string version) =>
        Version.TryParse(version, out var value) && value.Build >= 0 && value.Revision < 0 && value.ToString(3) == version
            ? value : throw InvalidRelease("Choose a semantic Knowledge version with major, minor and patch numbers.");

    private static KnowledgeMajorState State(KnowledgeResource owner, int major) =>
        owner.MajorStates?.GetValueOrDefault(major) ?? KnowledgeMajorState.Active;

    /// <summary>Show only active releases for this exact producer. Production revalidates the saved reference.</summary>
    public async Task<IReadOnlyList<KnowledgeVersionResource>> ListProjectionReleasesAsync(ScopedResourceAddress projection,
        Guid uid, int skip, int take, CancellationToken ct)
    {
        if (projection.Kind != ProjectionKinds.Projection || uid == Guid.Empty ||
            (await resources.GetExactAsync<ProjectionResource>(projection, ct))?.Value.Uid != uid)
            throw VersionUnavailable();
        var versions = await MatchingVersionsAsync(projection.ScopeRef, item => item.Namespace == projection.Namespace &&
            item.ScopeRef == projection.ScopeRef && item.Manifest is not null &&
            item.Components?.Any(component => component.ProjectionUid == uid) == true, ct);
        var unlisted = lifecycle is null ? null : await lifecycle.FindUnlistedAsync(
            versions.SelectMany(version => new[] { version.Uid, version.KnowledgeUid }).Distinct().ToArray(), ct);
        var available = new List<KnowledgeVersionResource>();
        foreach (var release in versions.Where(item => unlisted?.Contains(item.Uid) != true && unlisted?.Contains(item.KnowledgeUid) != true)
            .OrderBy(item => item.Knowledge.Name, StringComparer.Ordinal)
            .ThenByDescending(item => SemanticVersion(item.Version)))
        {
            try
            {
                var active = await RequireReleaseAsync(Reference(release), projection.ScopeRef, true, ct);
                if (skip > 0) { skip--; continue; }
                available.Add(active);
                if (available.Count == take) break;
            }
            catch (KnowledgeProjectionException exception) when (exception.Code is
                "knowledge_version_unavailable" or "knowledge_definition_not_found" or "knowledge_feed_unavailable")
            {
                // Inactive or inaccessible contracts cannot be offered as a producer choice.
            }
        }
        return available;
    }

    public async Task<StoredResource<KnowledgeResource>> SetMajorStateAsync(ScopedResourceAddress address, int major,
        KnowledgeMajorState state, string? etag, CancellationToken ct)
    {
        if (major < 0 || !Enum.IsDefined(state)) throw InvalidRelease("Choose a valid Knowledge major and status.");
        await releaseGate.WaitAsync(ct);
        try
        {
            var stored = await GetAsync(address, ct);
            RequireEtag(stored, etag);
            return await scopes.WriteAsync(stored.Value, address.ScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
            {
                if (!(await ListVersionsAsync(address, 0, int.MaxValue, token)).Any(item =>
                        item.Manifest is not null && Major(item.Version) == major))
                    throw VersionUnavailable();
                var current = State(stored.Value, major);
                if (state == current) return stored;
                if (current == KnowledgeMajorState.Retired)
                    throw InvalidRelease("A retired major cannot be reactivated.");
                var states = new Dictionary<int, KnowledgeMajorState>(stored.Value.MajorStates ?? new Dictionary<int, KnowledgeMajorState>())
                {
                    [major] = state
                };
                // This state transition does not revise the definition or invalidate generation-bound grants on other majors.
                var updated = stored.Value with { MajorStates = states };
                return await resources.PutExactAsync(address.ScopeRef, updated, etag, false, token);
            }, ct);
        }
        finally { releaseGate.Release(); }
    }

    /// <summary>Reauthorize an exact release. A historical major remains readable but cannot receive new evidence.</summary>
    public async Task<KnowledgeVersionResource> RequireReleaseAsync(KnowledgeVersionReference reference, ResourceScopeRef consumer,
        bool feeding, CancellationToken ct)
    {
        var version = await ResolveAsync(reference, consumer, ct);
        if (version.Manifest is null || version.Components is null) throw VersionUnavailable();
        if (feeding)
        {
            var owner = (await GetAsync(version.Knowledge, ct)).Value;
            if (owner.Uid != version.KnowledgeUid || !owner.Definition.Enabled
                || State(owner, Major(version.Version)) != KnowledgeMajorState.Active)
                throw new KnowledgeProjectionException("knowledge_feed_unavailable", "This major does not accept new evidence.");
        }
        return version;
    }

    /// <summary>Choose only for a new admission. Callers must still validate their exact local binding before admitting.</summary>
    public async Task<KnowledgeVersionResource> ResolveReleaseAsync(KnowledgeVersionReference approved,
        KnowledgeReleasePolicy policy, ResourceScopeRef consumer, CancellationToken ct)
    {
        var baseline = await RequireReleaseAsync(approved, consumer, false, ct);
        if (policy is null || policy.Major != Major(baseline.Version) || policy.Grants is not { Count: <= 64 }
            || policy.Grants.Any(grant => grant is null)
            || policy.Grants.Select(grant => (grant.Unit, grant.Query)).Distinct().Count() != policy.Grants.Count)
            throw VersionUnavailable();
        foreach (var grant in policy.Grants) ValidateGrant(baseline, grant);
        if (policy.ExactVersion is not null)
        {
            if (policy.ExactVersion != baseline.Version) throw VersionUnavailable();
            return baseline;
        }
        var versions = await ListVersionsAsync(baseline.Knowledge, 0, int.MaxValue, ct);
        var latest = versions.Where(item => item.Manifest is not null && Major(item.Version) == policy.Major)
            .MaxBy(item => SemanticVersion(item.Version)) ?? throw VersionUnavailable();
        if (latest.KnowledgeUid != baseline.KnowledgeUid) throw VersionUnavailable();
        return await RequireReleaseAsync(Reference(latest), consumer, false, ct);
    }

    private static void ValidateGrant(KnowledgeVersionResource version, KnowledgeReleaseGrant grant)
    {
        var operation = version.Manifest!.Operations.SingleOrDefault(item => item.Query == grant.Query && item.Unit == grant.Unit);
        if (operation is null || grant.Current && !operation.Current || grant.Exact && !operation.Exact
            || grant.Discovery && !operation.Discovery || !grant.Current && !grant.Exact && !grant.Discovery
            || grant.Members is not { Count: > 0 and <= 128 } || grant.Members.Except(operation.Members).Any()
            || grant.Tools is not { Count: <= 64 } || grant.Tools.Except(operation.Tools.Select(tool => tool.Name)).Any()
            || grant.Fields is not { Count: <= 256 } || grant.Fields.Count == 0 && (grant.Current || grant.Exact)
            || grant.Fields.Any(field => field is null)
            || grant.Fields.Select(field => field.Name).Distinct().Count() != grant.Fields.Count
            || grant.Fields.Any(field => !operation.Fields.Any(declared => declared.Name == field.Name && (!field.Return || declared.Return))))
            throw VersionUnavailable();
    }

    /// <summary>Intersect the resolved surface with the standing grant, including separate return, filter and sort rights.</summary>
    public static KnowledgeReleaseOperation RequireOperation(KnowledgeVersionResource version, KnowledgeReleasePolicy policy,
        string unit, string query, string? tool)
    {
        if (version.Manifest is null || policy.Major != Major(version.Version)
            || policy.ExactVersion is not null && version.Version != policy.ExactVersion)
            throw VersionUnavailable();
        var operation = version.Manifest.Operations.SingleOrDefault(item => item.Unit == unit && item.Query == query) ?? throw VersionUnavailable();
        var grant = policy.Grants.SingleOrDefault(item => item.Unit == unit && item.Query == query) ?? throw VersionUnavailable();
        ValidateGrant(version, grant);
        var selected = operation.Tools.Where(item => grant.Tools.Contains(item.Name)).ToArray();
        var current = grant.Current;
        var exact = grant.Exact;
        var discovery = grant.Discovery;
        if (tool is not null)
        {
            var choice = selected.SingleOrDefault(item => item.Name == tool) ?? throw VersionUnavailable();
            current &= choice.Current;
            exact &= choice.Exact || choice.Fixed;
            discovery &= choice.Discovery;
            if (!current && !exact && !discovery) throw VersionUnavailable();
        }
        return operation with
        {
            Current = current,
            Exact = exact,
            Discovery = discovery,
            Members = grant.Members,
            Tools = selected,
            Fields = !current && !exact ? [] : operation.Fields.Select(field =>
            {
                var allowed = grant.Fields.SingleOrDefault(item => item.Name == field.Name);
                return new DataSourceQueryField(field.Name, field.Return && allowed?.Return == true,
                    field.Filter && allowed?.Filter == true, field.Sort && allowed?.Sort == true);
            }).Where(field => field.Return || field.Sort || field.Filter).ToArray()
        };
    }

    private static KnowledgeProjectionException InvalidRelease(string message) => new("knowledge_release_invalid", message);

    private static string Fingerprint<T>(T value) => Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web)));
}
