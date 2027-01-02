using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Knowledge;

public sealed partial class KnowledgeDefinitionService(IResourceStore resources, IResourceScopeOperations scopes,
    IResourceAccessPolicyService access, TimeProvider clock, IResourceLifecycleStore? lifecycle = null)
{
    public Task<IReadOnlyList<StoredResource<KnowledgeResource>>> ListAsync(int skip, int take, CancellationToken ct)
    {
        var target = scopes.DefaultScopeRef(KnowledgeKinds.Knowledge);
        return lifecycle.ListPageAsync<KnowledgeResource>((offset, limit, token) =>
            resources.ListVisibleAsync<KnowledgeResource>(target, KnowledgeKinds.Knowledge, offset, limit, token), skip, take, ct);
    }

    public async Task<StoredResource<KnowledgeResource>> GetAsync(ScopedResourceAddress address, CancellationToken ct) =>
        await resources.GetExactAsync<KnowledgeResource>(address, ct)
        ?? throw new KnowledgeProjectionException("knowledge_definition_not_found", "The exact Knowledge definition is unavailable.");

    public Task<StoredResource<KnowledgeResource>> CreateAsync(CreateKnowledgeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateDefinition(request.Definition);
        if (request.Tags is { } tags && (tags.Count > 64 || tags.Any(pair =>
                string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 128 || pair.Key.IndexOfAny(['=', '\r', '\n']) >= 0
                || string.IsNullOrWhiteSpace(pair.Value) || pair.Value.Length > 1024 || pair.Value.IndexOfAny(['\r', '\n']) >= 0)))
            throw new KnowledgeProjectionException("knowledge_labels_invalid", "Choose valid label keys and values.");
        var target = request.ScopeRef ?? scopes.DefaultScopeRef(KnowledgeKinds.Knowledge);
        var resource = new KnowledgeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Knowledge,
            ScopeRef = target,
            Metadata = new()
            {
                Name = request.Name,
                Namespace = request.Namespace ?? ResourceNamespace.Default,
                Tags = request.Tags ?? new Dictionary<string, string>()
            },
            Definition = request.Definition,
            Generation = 1,
            UnitIdentities = IdentityMap(request.Definition, [])
        };
        ResourceScopePolicy.EnsureAllowed(resource, target);
        return scopes.WriteAsync(resource, target, AuthorizationPermissions.ResourcesWrite,
            token => resources.PutExactAsync(target, resource, null, true, token), ct);
    }

    public async Task<StoredResource<KnowledgeResource>> UpdateAsync(ScopedResourceAddress address, KnowledgeDefinition definition,
        string? etag, CancellationToken ct)
    {
        ValidateDefinition(definition);
        var existing = await GetAsync(address, ct);
        RequireEtag(existing, etag);
        var updated = existing.Value with
        {
            Definition = definition,
            Generation = checked(existing.Value.Generation + 1),
            UnitIdentities = IdentityMap(definition, existing.Value.UnitIdentities)
        };
        return await scopes.WriteAsync(updated, address.ScopeRef, AuthorizationPermissions.ResourcesWrite,
            token => resources.PutExactAsync(address.ScopeRef, updated, etag, false, token), ct);
    }

    public async Task<StoredResource<KnowledgeVersionResource>> PublishAsync(ScopedResourceAddress address, string version, string? etag,
        CancellationToken ct)
    {
        await releaseGate.WaitAsync(ct);
        try { return await PublishCoreAsync(address, version, etag, ct); }
        finally { releaseGate.Release(); }
    }

    private async Task<StoredResource<KnowledgeVersionResource>> PublishCoreAsync(ScopedResourceAddress address, string version,
        string? etag, CancellationToken ct)
    {
        SchemaManagementService.ValidatePublicationVersion(version);
        var existing = await GetAsync(address, ct);
        RequireEtag(existing, etag);
        var source = existing.Value;
        if (!source.Definition.Enabled)
            throw new KnowledgeProjectionException("knowledge_definition_disabled", "Enable the Knowledge definition before publication.");
        return await scopes.WriteAsync(source, address.ScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var name = VersionName(source.Uid, version);
            var target = new ScopedResourceAddress(address.ScopeRef, address.Namespace, KnowledgeKinds.Version, name);
            var publication = BuildPublication(source, address, version);
            if (source.Definition.Manifest is { } manifest)
                publication = await CompileReleaseAsync(source, publication, manifest, token);
            publication = publication with { Digest = Digest(publication) };
            var current = await GetAsync(address, token);
            RequireEtag(current, etag);
            var previous = await resources.GetExactAsync<KnowledgeVersionResource>(target, token);
            if (previous is not null) return Same(previous, publication.Digest);
            try { return await resources.CreateImmutableAsync(publication, token); }
            catch (ResourceConcurrencyException)
            {
                previous = await resources.GetExactAsync<KnowledgeVersionResource>(target, token);
                if (previous is null) throw;
                return Same(previous, publication.Digest);
            }
        }, ct);
    }

    private KnowledgeVersionResource BuildPublication(KnowledgeResource source, ScopedResourceAddress address, string version) =>
        new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Version,
            ScopeRef = address.ScopeRef,
            Generation = 1,
            Metadata = new() { Name = VersionName(source.Uid, version), Namespace = address.Namespace },
            Version = version,
            Knowledge = address,
            KnowledgeUid = source.Uid,
            DisplayName = source.Definition.DisplayName,
            Description = source.Definition.Description,
            PublishedAt = clock.GetUtcNow(),
            Units = source.Definition.Units.Select(unit => new KnowledgeUnit(source.UnitIdentities[unit.Key], unit)).ToArray(),
            Digest = ""
        };

    public async Task<IReadOnlyList<KnowledgeVersionResource>> ListVersionsAsync(
        ScopedResourceAddress address, int skip, int take, CancellationToken ct)
    {
        var definition = (await GetAsync(address, ct)).Value;
        var versions = await MatchingVersionsAsync(address.ScopeRef, item =>
            item.Knowledge == address && item.KnowledgeUid == definition.Uid, ct);
        return versions
            .OrderByDescending(item => item.PublishedAt).ThenBy(item => item.Version, StringComparer.Ordinal)
            .Skip(skip).Take(take).ToArray();
    }

    private async Task<IReadOnlyList<KnowledgeVersionResource>> MatchingVersionsAsync(ResourceScopeRef scope,
        Func<KnowledgeVersionResource, bool> matches, CancellationToken ct)
    {
        const int pageSize = 1000;
        var result = new List<KnowledgeVersionResource>();
        for (var skip = 0; ; skip = checked(skip + pageSize))
        {
            var page = await resources.ListExactAsync<KnowledgeVersionResource>(scope, KnowledgeKinds.Version, skip, pageSize, ct);
            result.AddRange(page.Select(item => item.Value).Where(matches));
            if (page.Count < pageSize) return result;
        }
    }

    public async Task<StoredResource<KnowledgeVersionResource>> GetVersionAsync(ScopedResourceAddress address, string version, CancellationToken ct)
    {
        SchemaManagementService.ValidatePublicationVersion(version);
        var source = await GetAsync(address, ct);
        return await resources.GetExactAsync<KnowledgeVersionResource>(new(address.ScopeRef, address.Namespace, KnowledgeKinds.Version,
            VersionName(source.Value.Uid, version)), ct) ?? throw VersionUnavailable();
    }

    public async Task<KnowledgeVersionResource> ResolveAsync(KnowledgeVersionReference reference, ResourceScopeRef consumer, CancellationToken ct)
    {
        if (reference.Uid == Guid.Empty || reference.Address.Kind != KnowledgeKinds.Version) throw VersionUnavailable();
        var version = (await resources.GetExactAsync<KnowledgeVersionResource>(reference.Address, ct))?.Value;
        if (version is null || version.Uid != reference.Uid || version.Digest != reference.Digest || Digest(version) != reference.Digest)
            throw VersionUnavailable();
        var owner = (await GetAsync(version.Knowledge, ct)).Value;
        if (owner.Uid != version.KnowledgeUid || !owner.Definition.Enabled) throw VersionUnavailable();
        if (version.Manifest is not null && State(owner, Major(version.Version)) is not (KnowledgeMajorState.Active or KnowledgeMajorState.Historical))
            throw VersionUnavailable();
        var permission = await access.EvaluateAsync(new(owner.Uid, version.Knowledge.ScopeRef, owner.Namespace, owner.Kind, owner.Generation),
            consumer, ResourceAccessAction.Use, ct);
        return permission.Allowed ? version : throw VersionUnavailable();
    }

    public static KnowledgeVersionReference Reference(KnowledgeVersionResource version) =>
        new(new(version.ScopeRef!.Value, version.Namespace, version.Kind, version.Name), version.Uid, version.Digest);

    private static Dictionary<string, Guid> IdentityMap(KnowledgeDefinition definition, IEnumerable<KeyValuePair<string, Guid>> previous)
    {
        var identities = new Dictionary<string, Guid>(previous, StringComparer.Ordinal);
        foreach (var unit in definition.Units)
            if (!identities.ContainsKey(unit.Key)) identities.Add(unit.Key, Guid.NewGuid());
        if (identities.Count > 512) throw new KnowledgeProjectionException("knowledge_unit_capacity", "The Knowledge definition has reached its retained unit identity limit.");
        return identities;
    }

    public static void ValidateDefinition(KnowledgeDefinition definition)
    {
        if (definition is null || string.IsNullOrWhiteSpace(definition.DisplayName) || definition.DisplayName.Length > 200
            || definition.Description?.Length > 2000 || definition.Units is not { Count: > 0 and <= 64 }
            || definition.Units.Any(unit => unit is null || unit.Key is not { Length: > 0 and <= 64 } || !TechnicalKey().IsMatch(unit.Key)
                || string.IsNullOrWhiteSpace(unit.Description) || unit.Description.Length > 2000 || !Valid(unit.Requirements))
            || definition.Units.Select(unit => unit.Key).Distinct(StringComparer.Ordinal).Count() != definition.Units.Count)
            throw new KnowledgeProjectionException("knowledge_definition_invalid", "Choose distinct unit identities and bounded portable requirements.");
        if (definition.Manifest is not null) ValidateManifest(definition);
    }

    private static bool Valid(KnowledgeUnitRequirements rules) => rules is not null
        && (rules.RequiredIsolation is null || Enum.IsDefined(rules.RequiredIsolation.Value))
        && Enum.IsDefined(rules.MinimumRemoval) && rules.Operations is { Count: <= 32 }
        && rules.Operations.All(item => item is not null && item.Operation is { Length: > 0 and <= 128 }
            && !item.Operation.StartsWith("store.", StringComparison.Ordinal) && (item.Profile is null) == (item.ProfileVersion is null))
        && rules.Operations.Distinct().Count() == rules.Operations.Count;

    private static StoredResource<KnowledgeVersionResource> Same(StoredResource<KnowledgeVersionResource> version, string digest) =>
        version.Value.Digest == digest ? version : throw new ResourceConcurrencyException("This Knowledge version already has another publication.");

    private static void RequireEtag(StoredResource<KnowledgeResource> existing, string? etag)
    {
        if (etag is null || existing.ETag != etag) throw new ResourceConcurrencyException("Refresh the Knowledge definition before changing it.");
    }

    private static KnowledgeProjectionException VersionUnavailable() =>
        new("knowledge_version_unavailable", "The exact Knowledge version is unavailable to this scope.");

    private static string VersionName(Guid uid, string version) =>
        "knowledge-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{uid:D}/{version}")));

    private static string Digest(KnowledgeVersionResource publication) =>
        publication.Manifest is not null
            ? "sha256:" + Fingerprint(new
            {
                publication.Knowledge,
                publication.KnowledgeUid,
                publication.Version,
                publication.DisplayName,
                publication.Description,
                publication.Units,
                publication.Manifest,
                publication.Components
            })
            : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { publication.Knowledge, publication.KnowledgeUid, publication.Version, publication.DisplayName, publication.Description, publication.Units },
            JsonSerializerOptions.Web)));

    [GeneratedRegex(@"\A[a-z][a-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex TechnicalKey();
}
