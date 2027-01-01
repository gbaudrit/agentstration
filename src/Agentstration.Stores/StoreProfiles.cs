using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Stores;

public static class StoreProfileKinds
{
    public const string Definition = "StoreProfileDefinition";
    public const string Version = "StoreProfileVersion";
}

public sealed record StoreTypeVersionReference(string ContributionId, string Version, string Digest);

public sealed record StoreOperationRequirement(string Operation, string? Profile = null, string? ProfileVersion = null);

public enum StoreDeletionGuarantee
{
    None,
    Logical,
    ActiveData
}

public sealed record StoreProfileProperties(string DisplayName, StorageRevisionReference Storage,
    StoreTypeVersionReference StoreType, JsonElement Options, IReadOnlyList<StoreOperationRequirement> Operations)
{
    public string? Description { get; init; }
    public bool Enabled { get; init; } = true;
    public SchemaBinding? ExpectedModel { get; init; }
    public StoreDeletionGuarantee MinimumDeletionGuarantee { get; init; }
}

public sealed record StoreProfileDefinitionResource : Resource
{
    public StoreProfileProperties Definition { get; init; } = null!;
}

public sealed record StoreProfileImplementation(StorageTypeReference StorageType, StorageContributionEvidence? Extension,
    string OptionSchemaDigest, IReadOnlyList<StoreOperationRequirement> Operations,
    StoreDeletionGuarantee DeletionGuarantee = StoreDeletionGuarantee.None);
public sealed record StoreProfileTypeOption(StoreTypeVersionReference Type, string DisplayName, JsonElement OptionSchema,
    IReadOnlyList<StoreOperationRequirement> Operations);

public sealed record StoreProfileSnapshot(StorageRevisionReference Storage, StoreTypeVersionReference StoreType,
    JsonElement Options, StoreProfileImplementation Implementation, SchemaBindingSnapshot? ExpectedModel,
    StoreDeletionGuarantee MinimumDeletionGuarantee);

public sealed record StoreProfileVersionResource : Resource, IImmutableResource
{
    public required ScopedResourceAddress Definition { get; init; }
    public required Guid DefinitionUid { get; init; }
    public required string Version { get; init; }
    public required string Digest { get; init; }
    public required StoreProfileSnapshot Snapshot { get; init; }
    public required DateTimeOffset PublishedAt { get; init; }
}

public sealed record StoreProfileVersionReference(ScopedResourceAddress Address, Guid Uid, string Digest);

public sealed record StoreProfilePublicationProof(ScopedResourceAddress Address, Guid DefinitionUid, long DefinitionGeneration,
    string DefinitionETag, string Version, string Digest);

public sealed record CreateStoreProfileDefinitionRequest(string Name, StoreProfileProperties Definition,
    ResourceScopeRef? ScopeRef = null, ResourceNamespace? Namespace = null);

public interface IStoreProfileImplementationResolver
{
    Task<IReadOnlyList<StoreProfileTypeOption>> ListAsync(ProtectedStorageContext storage, CancellationToken cancellationToken);

    Task<StoreProfileImplementation> ValidateAsync(ProtectedStorageContext storage, StoreTypeVersionReference storeType,
        JsonElement options, IReadOnlyList<StoreOperationRequirement> operations, CancellationToken cancellationToken);
}

public sealed class StoreProfileManagementService(IResourceStore resources, IResourceScopeOperations scopes,
    IResourceAccessPolicyService access, IStorageResolver storages, ISchemaBindingResolver models,
    IStoreProfileImplementationResolver implementations, TimeProvider clock, IResourceLifecycleStore? lifecycle = null)
{
    public async Task<IReadOnlyList<StoreProfileTypeOption>> ListStoreTypesAsync(StorageRevisionReference storage,
        ResourceScopeRef? scope, ResourceNamespace? ns, CancellationToken ct)
    {
        var owner = scope ?? scopes.DefaultScopeRef(StoreProfileKinds.Definition);
        var consumer = new ResourceAddress(ns ?? ResourceNamespace.Default, StoreProfileKinds.Definition, "selection");
        return await implementations.ListAsync(await storages.ResolveAsync(storage, new(owner, consumer), ct), ct);
    }

    public Task<IReadOnlyList<StoredResource<StoreProfileDefinitionResource>>> ListAsync(int skip, int take, CancellationToken ct)
    {
        if (skip < 0 || take is < 1 or > 101)
            throw new StoreException("store_profile_page_invalid", "The requested Store profile page is invalid.");
        var target = scopes.DefaultScopeRef(StoreProfileKinds.Definition);
        return lifecycle.ListPageAsync((offset, limit, token) => resources.ListVisibleAsync<StoreProfileDefinitionResource>(target,
            StoreProfileKinds.Definition, offset, limit, token), skip, take, ct);
    }

    public async Task<StoredResource<StoreProfileDefinitionResource>> GetAsync(
        ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct) =>
        await resources.GetExactAsync<StoreProfileDefinitionResource>(new(scope, ns, StoreProfileKinds.Definition, name), ct)
        ?? throw new StoreException("store_profile_not_found", "The Store profile definition is unavailable.", 404);

    internal async Task<StoreProfileVersionReference> PublishForStoreAsync(ScopedResourceAddress store, StoreProfileProperties settings, CancellationToken ct)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{store.ScopeRef.Value}/{store.Namespace.Value}/{store.Name}"));
        var name = "store-" + Convert.ToHexStringLower(digest);
        var address = new ScopedResourceAddress(store.ScopeRef, store.Namespace, StoreProfileKinds.Definition, name);
        var saved = await resources.GetExactAsync<StoreProfileDefinitionResource>(address, ct);
        if (saved is null)
        {
            try
            {
                saved = await CreateAsync(new(name, settings, store.ScopeRef, store.Namespace), ct);
            }
            catch (ResourceConcurrencyException)
            {
                saved = await GetAsync(store.ScopeRef, store.Namespace, name, ct);
            }
        }
        if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(saved.Value.Definition, JsonSerializerOptions.Web),
                JsonSerializer.SerializeToElement(settings, JsonSerializerOptions.Web)))
            throw new StoreException("store_profile_conflict", "A different profile was already created for this Store.", 409);
        return Reference((await PublishAsync(store.ScopeRef, store.Namespace, name, "1.0.0", saved.ETag, ct)).Value);
    }

    public Task<StoredResource<StoreProfileDefinitionResource>> CreateAsync(CreateStoreProfileDefinitionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = request.ScopeRef ?? scopes.DefaultScopeRef(StoreProfileKinds.Definition);
        var definition = new StoreProfileDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreProfileKinds.Definition,
            Metadata = new() { Name = request.Name, Namespace = request.Namespace ?? ResourceNamespace.Default },
            ScopeRef = scope,
            Generation = 1,
            Definition = request.Definition
        };
        ResourceScopePolicy.EnsureAllowed(definition, scope);
        return scopes.WriteAsync(definition, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            _ = await SnapshotAsync(definition, token);
            return resources is IStoreProfilePersistence persistence
                ? await persistence.PutStoreProfileDefinitionAsync(definition, null, token)
                : await resources.PutExactAsync(scope, definition, null, true, token);
        }, ct);
    }

    public Task<StoreProfileSnapshot> PreviewAsync(CreateStoreProfileDefinitionRequest request, CancellationToken ct)
    {
        var scope = request.ScopeRef ?? scopes.DefaultScopeRef(StoreProfileKinds.Definition);
        var candidate = new StoreProfileDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreProfileKinds.Definition,
            ScopeRef = scope,
            Metadata = new() { Name = request.Name, Namespace = request.Namespace ?? ResourceNamespace.Default },
            Definition = request.Definition
        };
        ResourceScopePolicy.EnsureAllowed(candidate, scope);
        return SnapshotAsync(candidate, ct);
    }

    public async Task<StoredResource<StoreProfileDefinitionResource>> UpdateAsync(ResourceScopeRef scope, ResourceNamespace ns,
        string name, StoreProfileProperties properties, string? etag, CancellationToken ct)
    {
        var existing = await GetAsync(scope, ns, name, ct);
        if (etag is null || existing.ETag != etag)
            throw new StoreException("store_profile_conflict", "Refresh the Store profile before updating it.", 409);
        return await scopes.WriteAsync(existing.Value, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var next = existing.Value with { Definition = properties, Generation = checked(existing.Value.Generation + 1) };
            _ = await SnapshotAsync(next, token);
            return resources is IStoreProfilePersistence persistence
                ? await persistence.PutStoreProfileDefinitionAsync(next, etag, token)
                : await resources.PutExactAsync(scope, next, etag, false, token);
        }, ct);
    }

    public async Task<StoreProfilePublicationProof> PreviewPublicationAsync(ScopedResourceAddress definition, string version, CancellationToken ct)
    {
        SchemaManagementService.ValidatePublicationVersion(version);
        var saved = await GetAsync(definition.ScopeRef, definition.Namespace, definition.Name, ct);
        EnsureEnabled(saved.Value);
        var snapshot = await SnapshotAsync(saved.Value, ct);
        return PublicationProof(saved, definition, version, snapshot);
    }

    public Task<StoredResource<StoreProfileVersionResource>> PublishAsync(ResourceScopeRef scope, ResourceNamespace ns,
        string name, string version, string? etag, CancellationToken ct) =>
        PublishAsync(scope, ns, name, version, etag, null, ct);

    public Task<StoredResource<StoreProfileVersionResource>> PublishApprovedAsync(ScopedResourceAddress definition,
        StoreProfilePublicationProof proof, CancellationToken ct) =>
        PublishAsync(definition.ScopeRef, definition.Namespace, definition.Name, proof.Version, proof.DefinitionETag, proof, ct);

    private async Task<StoredResource<StoreProfileVersionResource>> PublishAsync(ResourceScopeRef scope, ResourceNamespace ns,
        string name, string version, string? etag, StoreProfilePublicationProof? approved, CancellationToken ct)
    {
        SchemaManagementService.ValidatePublicationVersion(version);
        var saved = await GetAsync(scope, ns, name, ct);
        if (etag is null || saved.ETag != etag)
            throw new StoreException("store_profile_conflict", "Refresh the Store profile before publication.", 409);
        var source = saved.Value;
        EnsureEnabled(source);
        if (approved is not null && (source.Governance.IsManaged || source.Uid != approved.DefinitionUid
            || source.Generation != approved.DefinitionGeneration))
            throw new StoreException("store_profile_conflict", "The approved Store profile draft has changed.", 409);
        return await scopes.WriteAsync(source, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var snapshot = await SnapshotAsync(source, token);
            var definitionAddress = new ScopedResourceAddress(scope, ns, StoreProfileKinds.Definition, name);
            var proof = PublicationProof(saved, definitionAddress, version, snapshot);
            if (approved is not null && proof != approved)
                throw new StoreException("store_profile_conflict", "The approved Store profile publication has changed.", 409);
            var address = proof.Address;
            var digest = proof.Digest;
            var current = await GetAsync(scope, ns, name, token);
            if (current.Value.Uid != source.Uid || current.ETag != etag)
                throw new StoreException("store_profile_conflict", "The Store profile changed before publication.", 409);
            if (await resources.GetExactAsync<StoreProfileVersionResource>(address, token) is { } existing)
                return Match(existing, digest);
            var published = new StoreProfileVersionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StoreProfileKinds.Version,
                Metadata = new() { Name = address.Name, Namespace = ns },
                ScopeRef = scope,
                Generation = 1,
                Definition = definitionAddress,
                DefinitionUid = source.Uid,
                Version = version,
                Digest = digest,
                Snapshot = snapshot,
                PublishedAt = clock.GetUtcNow()
            };
            try
            {
                return resources is IStoreProfilePersistence persistence
                    ? await persistence.CreateStoreProfileVersionAsync(saved, published, token)
                    : await resources.CreateImmutableAsync(published, token);
            }
            catch (ResourceConcurrencyException)
            {
                var concurrent = await resources.GetExactAsync<StoreProfileVersionResource>(address, token);
                if (concurrent is null) throw;
                return Match(concurrent, digest);
            }
        }, ct);
    }

    public async Task<StoredResource<StoreProfileVersionResource>> GetVersionAsync(ResourceScopeRef scope,
        ResourceNamespace ns, string name, string version, CancellationToken ct)
    {
        SchemaManagementService.ValidatePublicationVersion(version);
        var source = await GetAsync(scope, ns, name, ct);
        return await resources.GetExactAsync<StoreProfileVersionResource>(new(scope, ns, StoreProfileKinds.Version,
            VersionName(source.Value.Uid, version)), ct) ?? throw Unavailable();
    }

    public Task<StoreProfileVersionResource> ResolveAsync(StoreProfileVersionReference reference,
        StorageResolutionContext consumer, CancellationToken ct) => ResolveAsync(reference, consumer, true, ct);

    internal Task<StoreProfileVersionResource> ResolveForRetirementAsync(StoreProfileVersionReference reference,
        StorageResolutionContext consumer, CancellationToken ct) => ResolveAsync(reference, consumer, false, ct);

    private async Task<StoreProfileVersionResource> ResolveAsync(StoreProfileVersionReference reference,
        StorageResolutionContext consumer, bool requireEnabled, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (reference.Address.Kind != StoreProfileKinds.Version || reference.Uid == Guid.Empty)
            throw Unavailable();
        var version = (await resources.GetExactAsync<StoreProfileVersionResource>(reference.Address, ct))?.Value;
        if (version is null || version.Uid != reference.Uid || version.Digest != reference.Digest
            || version.Digest != Digest(version.DefinitionUid, version.Definition, version.Version, version.Snapshot))
            throw Unavailable();
        var definition = (await resources.GetExactAsync<StoreProfileDefinitionResource>(version.Definition, ct))?.Value;
        if (definition is null || definition.Uid != version.DefinitionUid || requireEnabled && !definition.Definition.Enabled)
            throw Unavailable();
        var permission = await access.EvaluateAsync(new(definition.Uid, version.Definition.ScopeRef, definition.Namespace,
            StoreProfileKinds.Definition, definition.Generation), consumer.ConsumerScopeRef, ResourceAccessAction.Use, ct);
        if (!permission.Allowed) throw Unavailable();
        var snapshot = version.Snapshot;
        var storage = await storages.ResolveAsync(snapshot.Storage, consumer, ct);
        var provider = await implementations.ValidateAsync(storage, snapshot.StoreType, snapshot.Options, snapshot.Implementation.Operations, ct);
        if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(provider), JsonSerializer.SerializeToElement(snapshot.Implementation)))
            throw new StoreException("store_profile_provider_stale", "The published Store implementation has changed.", 409);
        return version;
    }

    private async Task<StoreProfileSnapshot> SnapshotAsync(StoreProfileDefinitionResource source, CancellationToken ct)
    {
        var properties = source.Definition;
        if (properties is null || properties.Storage is null || properties.StoreType is null) throw InvalidDraft();
        ValidateDraftShape(properties.DisplayName, properties.Description, properties.Options, properties.Operations, properties.MinimumDeletionGuarantee);
        var scope = source.ScopeRef!.Value;
        var storage = await storages.ResolveAsync(properties.Storage, new(scope, source.Address), ct);
        // The published bytes feed both the provisioning intent and the ASC configuration digest.
        // Normalize object order once while preserving array order and exact scalar representations.
        var options = JsonSerializer.SerializeToElement(OrderedOptions(properties.Options));
        if (Encoding.UTF8.GetByteCount(options.GetRawText()) > 16_384)
            throw new StoreException("store_profile_options_invalid", "The published Store options exceed the configuration limit.");
        var implementation = await implementations.ValidateAsync(storage, properties.StoreType, options, properties.Operations, ct);
        if (implementation.DeletionGuarantee < properties.MinimumDeletionGuarantee)
            throw new StoreException("store_profile_deletion_guarantee_unavailable", "The selected Store type cannot guarantee the requested deletion.");
        var model = properties.ExpectedModel is { } expected
            ? await models.ResolveAsync("/expectedModel", expected, new(scope, source.Namespace, SchemaFormatIds.CsdlJson), ct)
            : null;
        return new(properties.Storage, properties.StoreType, options, implementation, model, properties.MinimumDeletionGuarantee);
    }

    public static void ValidateDraftShape(string? displayName, string? description, JsonElement options,
        IReadOnlyList<StoreOperationRequirement>? operations, StoreDeletionGuarantee minimumDeletionGuarantee)
    {
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 200
            || description?.Length > 2000 || options.ValueKind != JsonValueKind.Object
            || Encoding.UTF8.GetByteCount(options.GetRawText()) > 16_384 || operations is not { Count: <= 64 }
            || operations.Any(operation => operation is null || string.IsNullOrWhiteSpace(operation.Operation)
                || operation.Operation.Length > 128 || (operation.Profile is null) != (operation.ProfileVersion is null))
            || operations.Distinct().Count() != operations.Count
            || operations.Where(operation => operation.Profile is not null).GroupBy(operation => operation.Profile)
                .Any(group => group.Select(operation => operation.ProfileVersion).Distinct(StringComparer.Ordinal).Skip(1).Any())
            || !Enum.IsDefined(minimumDeletionGuarantee))
            throw InvalidDraft();
    }

    private static StoreException InvalidDraft() => new("store_profile_invalid", "The Store profile requires bounded options and an exact Storage and Store type.");

    private static object OrderedOptions(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().Select(OrderedOptions).ToArray();
        if (value.ValueKind != JsonValueKind.Object) return value;
        var properties = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!properties.TryAdd(property.Name, OrderedOptions(property.Value)))
                throw new StoreException("store_profile_options_invalid", "Store options require unique property names.");
        return properties;
    }

    public static StoreProfileVersionReference Reference(StoreProfileVersionResource version) =>
        new(new(version.ScopeRef!.Value, version.Namespace, version.Kind, version.Name), version.Uid, version.Digest);

    private static void EnsureEnabled(StoreProfileDefinitionResource source)
    {
        if (!source.Definition.Enabled)
            throw new StoreException("store_profile_disabled", "The Store profile is disabled.", 409);
    }

    private static StoreProfilePublicationProof PublicationProof(StoredResource<StoreProfileDefinitionResource> saved,
        ScopedResourceAddress definition, string version, StoreProfileSnapshot snapshot) =>
        new(new(definition.ScopeRef, definition.Namespace, StoreProfileKinds.Version, VersionName(saved.Value.Uid, version)),
            saved.Value.Uid, saved.Value.Generation, saved.ETag, version, Digest(saved.Value.Uid, definition, version, snapshot));

    private static StoredResource<StoreProfileVersionResource> Match(StoredResource<StoreProfileVersionResource> existing, string digest) =>
        existing.Value.Digest == digest ? existing
            : throw new StoreException("store_profile_version_immutable", "This Store profile version already has another publication.", 409);

    private static string Digest(Guid uid, ScopedResourceAddress address, string version, StoreProfileSnapshot snapshot) =>
        StorageDigests.Schema(JsonSerializer.SerializeToElement(new { uid, address, version, snapshot }, JsonSerializerOptions.Web));

    private static string VersionName(Guid uid, string version) =>
        "store-profile-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{uid:D}/{version}")));

    private static StoreException Unavailable() =>
        new("store_profile_version_unavailable", "The exact Store profile publication is unavailable to this scope.", 403);
}
