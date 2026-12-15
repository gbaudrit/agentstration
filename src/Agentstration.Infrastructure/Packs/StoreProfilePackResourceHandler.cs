using System.Text.Json;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Packs;

internal sealed class StoreProfilePackResourceHandler(StoreProfileManagementService profiles, StorageManagementService storages,
    IResourceScopeOperations scopes, IResourceStore resources) : IPackResourceHandler
{
    public string Kind => StoreProfileKinds.Definition;
    public int InstallOrder => 33;

    public async Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken ct)
    {
        var declaration = Read(resource);
        var archiveEntry = allResources.Single(item => item.Path == resource.Path);
        if (!archiveEntry.Manifest.TryGetProperty("definition", out var definition)
            || !definition.TryGetProperty("storage", out var selector)
            || selector.ValueKind != JsonValueKind.Object || !selector.TryGetProperty("binding", out _))
            throw Invalid("The Pack must declare an operator-selected Storage binding.");
        if (declaration.Publication is { } version) SchemaManagementService.ValidatePublicationVersion(version);
        if (declaration.Definition.Options.ValueKind != JsonValueKind.Object)
            throw Invalid("A Store profile requires an object of provider options.");
        if (declaration.Definition.Storage.ScopeRef is null && declaration.Definition.Storage.Name.StartsWith("binding-", StringComparison.Ordinal))
            return; // The Pack preview reports the unresolved required operator selection.
        var scope = scopes.DefaultScopeRef(Kind);
        await ResolveAsync(declaration, scope, resource.Name, ResourceNamespace.Default, ct);
    }

    public async Task<bool> ExistsAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        await resources.GetExactAsync<StoreProfileDefinitionResource>(Address(ns, name), ct) is not null;

    public Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace ns,
        string version, CancellationToken ct) => SaveAsync(resource, ns, null, ct);

    public Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack,
        string version, CancellationToken ct) => SaveAsync(resource, current.Namespace, current.VersionToken, ct);

    public async Task<string?> GetVersionTokenAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        (await resources.GetExactAsync<StoreProfileDefinitionResource>(Address(ns, name), ct))?.ETag;

    public async Task ValidateRemovalAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken ct)
    {
        var address = Address(resource.Namespace, resource.Name);
        var existing = await resources.GetExactAsync<StoreProfileDefinitionResource>(address, ct);
        if (existing is null) return;
        const int pageSize = 100;
        for (var skip = 0; ; skip += pageSize)
        {
            var page = await resources.ListExactAsync<StoreProfileVersionResource>(address.ScopeRef, StoreProfileKinds.Version, skip, pageSize, ct);
            if (page.Any(version => version.Value.DefinitionUid == existing.Value.Uid))
                throw new PackValidationException("store_profile_definition_retained", "Published versions must retain their definition.");
            if (page.Count < pageSize) return;
        }
    }

    public async Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken ct)
    {
        await ValidateRemovalAsync(resource, options, ct);
        await resources.DeleteExactAsync(Address(resource.Namespace, resource.Name), resource.VersionToken, ct);
    }

    private async Task<ManagedPackResource> SaveAsync(PackResourceDocument resource, ResourceNamespace ns,
        string? etag, CancellationToken ct)
    {
        var declaration = Read(resource);
        var scope = scopes.DefaultScopeRef(Kind);
        var (configured, snapshot) = await ResolveAsync(declaration, scope, resource.Name, ns, ct);
        if (etag is not null && declaration.Publication is { } requested)
            await ValidateRetainedPublicationAsync(scope, ns, resource.Name, requested, snapshot, ct);
        var saved = etag is null
            ? await profiles.CreateAsync(new(resource.Name, configured, scope, ns), ct)
            : await profiles.UpdateAsync(scope, ns, resource.Name, configured, etag, ct);
        if (declaration.Publication is { } version)
            await profiles.PublishAsync(scope, ns, resource.Name, version, saved.ETag, ct);
        return new() { Name = resource.Name, Namespace = ns, Kind = Kind, Path = resource.Path, VersionToken = saved.ETag };
    }

    private async Task<(StoreProfileProperties Definition, StoreProfileSnapshot Snapshot)> ResolveAsync(
        Declaration declaration, ResourceScopeRef scope, string name, ResourceNamespace ns, CancellationToken ct)
    {
        var portable = declaration.Definition;
        var storage = portable.Storage;
        if (storage.ScopeRef is not { } target) throw Invalid("Select an exact authorized Storage.");
        var storageNamespace = storage.Namespace ?? ResourceNamespace.Default;
        var stored = await storages.GetExactAsync(target, storageNamespace, storage.Name, ct)
            ?? throw Invalid("The selected Storage is unavailable.");
        var definition = new StoreProfileProperties(portable.DisplayName,
            new(new(target, storageNamespace, StorageResourceKinds.Storage, storage.Name), stored.Value.Uid, stored.Value.Generation,
                StorageDigests.Binding(stored.Value.Definition)), portable.StoreType, portable.Options, portable.Operations)
        {
            Description = portable.Description,
            Enabled = portable.Enabled,
            MinimumDeletionGuarantee = portable.MinimumDeletionGuarantee
        };
        var snapshot = await profiles.PreviewAsync(new(name, definition, scope, ns), ct);
        return (definition, snapshot);
    }

    private async Task ValidateRetainedPublicationAsync(ResourceScopeRef scope, ResourceNamespace ns, string name,
        string version, StoreProfileSnapshot desired, CancellationToken ct)
    {
        try
        {
            var retained = (await profiles.GetVersionAsync(scope, ns, name, version, ct)).Value;
            if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(retained.Snapshot), JsonSerializer.SerializeToElement(desired)))
                throw new ResourceConcurrencyException("This Store profile version already has another publication.");
        }
        catch (StoreException exception) when (exception.Code == "store_profile_version_unavailable") { }
    }

    private ScopedResourceAddress Address(ResourceNamespace ns, string name) =>
        new(scopes.DefaultScopeRef(Kind), ns, Kind, name);

    private static Declaration Read(PackResourceDocument resource) =>
        ResourceManifestSerializer.FromJson<Declaration>(resource.Manifest.GetRawText()) is { Definition.Storage: not null } declaration ? declaration
            : throw Invalid("A Store profile requires a named Storage binding and provider options.");

    private static PackValidationException Invalid(string message) => new("pack_store_profile_invalid", message);

    internal sealed record Declaration(PortableStoreProfile Definition, string? Publication = null);
    internal sealed record PortableStoreProfile(string DisplayName, ResourceReference Storage, StoreTypeVersionReference StoreType,
        JsonElement Options, IReadOnlyList<StoreOperationRequirement> Operations, string? Description = null, bool Enabled = true,
        StoreDeletionGuarantee MinimumDeletionGuarantee = StoreDeletionGuarantee.None);
}
