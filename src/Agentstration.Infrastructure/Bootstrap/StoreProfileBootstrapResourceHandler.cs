using System.Text.Json;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class StoreProfileBootstrapResourceHandler(StoreProfileManagementService profiles, StorageManagementService storages,
    IResourceStore resources) : IBootstrapResourceHandler
{
    public string Kind => StoreProfileKinds.Definition;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        var declaration = Parse(resource);
        var address = Address(operation, resource.Metadata);
        var dependency = declaration.Storage.Resolve(address.Namespace, StorageResourceKinds.Storage);
        var storage = new ScopedResourceAddress(declaration.Storage.ScopeRef ?? address.ScopeRef, dependency.Namespace, dependency.Kind, dependency.Name);
        var configured = await ConfigureAsync(address, storage, declaration, ct);
        IReadOnlyList<BootstrapResourcePlanDetail>? details = null;
        if (configured is null)
        {
            if (!StoreBootstrapResourceHandler.Planned(planning, storage, address.ScopeRef)
                || !planning.TryGetDocument(storage.Kind, storage.Name, storage.Namespace.Value, out var document))
                throw new InvalidOperationException("bootstrap_store_storage_unavailable");
            if (IsPlannedLocalStorage(document.Definition))
                StoreProfileImplementationResolver.ValidatePlannedLocal(declaration.StoreType, declaration.StoreTypeVersion,
                    declaration.Options, declaration.Operations, declaration.MinimumDeletionGuarantee,
                    document.Definition.TryGetProperty("envelope", out var envelope) ? envelope : default);
            else
                details = [new(storage.Kind, storage.Name, BootstrapResourceDisposition.Create, "bootstrap_store_provider_contract_pending")];
        }
        var existing = await resources.GetExactAsync<StoreProfileDefinitionResource>(address, ct);
        if (existing is not null && (configured is null || !Same(existing.Value.Definition, configured)))
            return new(BootstrapResourceDisposition.Conflict);
        planning.Register(Kind, address.Name, address.Namespace.Value, resource);
        if (existing is null || declaration.Publish is { } version && !await PublishedAsync(address, version, configured!, ct))
            return new(BootstrapResourceDisposition.Create, details);
        return new(BootstrapResourceDisposition.Skip);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var declaration = Parse(resource);
        var address = Address(operation, resource.Metadata);
        var dependency = declaration.Storage.Resolve(address.Namespace, StorageResourceKinds.Storage);
        var storage = new ScopedResourceAddress(declaration.Storage.ScopeRef ?? address.ScopeRef, dependency.Namespace, dependency.Kind, dependency.Name);
        var configured = await ConfigureAsync(address, storage, declaration, ct)
            ?? throw new InvalidOperationException("bootstrap_store_storage_unavailable");
        var existing = await resources.GetExactAsync<StoreProfileDefinitionResource>(address, ct);
        if (existing is not null && !Same(existing.Value.Definition, configured))
            return BootstrapResourceApplyResult.Conflict;
        if (existing is not null && (declaration.Publish is not { } expected || await PublishedAsync(address, expected, configured, ct)))
            return BootstrapResourceApplyResult.Skipped;
        var draft = existing ?? await profiles.CreateAsync(new(address.Name, configured, address.ScopeRef, address.Namespace), ct);
        if (declaration.Publish is { } version)
            await profiles.PublishAsync(address.ScopeRef, address.Namespace, address.Name, version, draft.ETag, ct);
        return BootstrapResourceApplyResult.Created;
    }

    private async Task<StoreProfileProperties?> ConfigureAsync(ScopedResourceAddress owner, ScopedResourceAddress target,
        Declaration declaration, CancellationToken ct)
    {
        var backend = await storages.GetExactAsync(target.ScopeRef, target.Namespace, target.Name, ct);
        if (backend is null) return null;
        return (await PreviewAsync(profiles, owner, target, backend.Value, declaration, ct)).Definition;
    }

    internal static async Task<(StoreProfileProperties Definition, StoreProfileImplementation Implementation)> PreviewAsync(
        StoreProfileManagementService profiles, ScopedResourceAddress owner, ScopedResourceAddress target, StorageResource backend,
        Declaration declaration, CancellationToken ct)
    {
        var reference = new StorageRevisionReference(target, backend.Uid, backend.Generation,
            StorageDigests.Binding(backend.Definition));
        var options = await profiles.ListStoreTypesAsync(reference, owner.ScopeRef, owner.Namespace, ct);
        var match = options.Where(option => option.Type.ContributionId == declaration.StoreType
            && option.Type.Version == declaration.StoreTypeVersion).Take(2).ToArray();
        if (match is not [var proved]) throw new InvalidOperationException("bootstrap_store_type_unavailable");
        var definition = new StoreProfileProperties(declaration.DisplayName, reference, proved.Type, declaration.Options, declaration.Operations)
        {
            Description = declaration.Description,
            MinimumDeletionGuarantee = declaration.MinimumDeletionGuarantee
        };
        var snapshot = await profiles.PreviewAsync(new(owner.Name, definition, owner.ScopeRef, owner.Namespace), ct);
        return (definition, snapshot.Implementation);
    }

    private async Task<bool> PublishedAsync(ScopedResourceAddress address, string version, StoreProfileProperties desired, CancellationToken ct)
    {
        try
        {
            var actual = (await profiles.GetVersionAsync(address.ScopeRef, address.Namespace, address.Name, version, ct)).Value;
            var expected = await profiles.PreviewAsync(new(address.Name, desired, address.ScopeRef, address.Namespace), ct);
            if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(actual.Snapshot), JsonSerializer.SerializeToElement(expected)))
                throw new ResourceConcurrencyException("This Store profile version already has another publication.");
            return true;
        }
        catch (StoreException exception) when (exception.Code == "store_profile_version_unavailable") { return false; }
    }

    internal static bool CanValidateDraftWithPlannedStorage(BootstrapResourceDocument resource,
        ScopedResourceAddress draft, BootstrapPlanningContext planning)
    {
        var declaration = Parse(resource);
        if (declaration.Publish is not null) return false;
        var reference = declaration.Storage.Resolve(draft.Namespace, StorageResourceKinds.Storage);
        var storage = new ScopedResourceAddress(declaration.Storage.ScopeRef ?? draft.ScopeRef,
            reference.Namespace, reference.Kind, reference.Name);
        return StoreBootstrapResourceHandler.Planned(planning, storage, draft.ScopeRef)
            && planning.TryGetDocument(storage.Kind, storage.Name, storage.Namespace.Value, out var document)
            && IsPlannedLocalStorage(document.Definition);
    }

    internal static bool IsPlannedLocalStorage(JsonElement definition)
    {
        if (!definition.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.Object)
            return false;
        if ((!type.TryGetProperty("resourceRef", out var reference) && !type.TryGetProperty("type", out reference))
            || reference.ValueKind != JsonValueKind.Object || !reference.TryGetProperty("name", out var name)
            || name.ValueKind != JsonValueKind.String || name.GetString() != StoragePlatformResourceProvisioner.LocalTypeName)
            return false;
        return (!reference.TryGetProperty("scopeRef", out var scope)
                || scope.ValueKind == JsonValueKind.String && scope.GetString() == ResourceScopeRef.Instance.ToString())
            && (!reference.TryGetProperty("namespace", out var resourceNamespace)
                || resourceNamespace.ValueKind == JsonValueKind.String && resourceNamespace.GetString() == ResourceNamespace.Default.Value);
    }

    private static ScopedResourceAddress Address(BootstrapResourceOperationContext operation, ResourceMetadata metadata) =>
        new(DataSourceProfileBootstrapResourceHandler.TargetScope(operation), metadata.Namespace, StoreProfileKinds.Definition, metadata.Name);

    private static Declaration Parse(BootstrapResourceDocument resource)
    {
        var declaration = ResourceManifestSerializer.FromJson<Declaration>(resource.Definition.GetRawText());
        if (declaration is not { Storage: not null, Options.ValueKind: JsonValueKind.Object } || declaration.Operations is null
            || string.IsNullOrWhiteSpace(declaration.StoreType) || string.IsNullOrWhiteSpace(declaration.StoreTypeVersion))
            throw new InvalidOperationException("bootstrap_store_profile_definition_invalid");
        if (declaration.Publish is { } version) SchemaManagementService.ValidatePublicationVersion(version);
        return declaration;
    }

    private static bool Same(StoreProfileProperties first, StoreProfileProperties second) =>
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(first), JsonSerializer.SerializeToElement(second));

    internal sealed record Declaration(string DisplayName, ResourceReference Storage, string StoreType, string StoreTypeVersion,
        JsonElement Options, IReadOnlyList<StoreOperationRequirement> Operations, string? Publish = null, string? Description = null,
        StoreDeletionGuarantee MinimumDeletionGuarantee = StoreDeletionGuarantee.None);
}
