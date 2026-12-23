using System.Text.Json;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed record BootstrapResourceName(string Name, ResourceNamespace? Namespace = null, ResourceScopeRef? ScopeRef = null)
{
    internal ScopedResourceAddress Address(string kind, ResourceScopeRef scope, ResourceNamespace ns) =>
        new(ScopeRef ?? scope, Namespace ?? ns, kind, Name);
}

internal sealed record BootstrapMaterializationName(string Name, string Version, ResourceNamespace? Namespace = null, ResourceScopeRef? ScopeRef = null)
{
    internal ScopedResourceAddress Address(ResourceScopeRef scope, ResourceNamespace ns) =>
        new(ScopeRef ?? scope, Namespace ?? ns, DataMaterializationKinds.DataMaterialization, Name);
}

internal sealed class DataMaterializationBootstrapResourceHandler(DataMaterializationService service, ISchemaBindingResolver bindings)
    : IBootstrapResourceHandler
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    public string Kind => DataMaterializationKinds.DataMaterialization;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        var declared = Parse(resource);
        var scope = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        var ns = resource.Metadata.Namespace;
        if (await FindVersionAsync(declared, scope, ns, resource.Metadata.Name, ct) is { } existing)
        {
            RegisterTarget(planning, resource, declared.Version, existing.Target, existing.Mapping.TargetEntitySet);
            return new(BootstrapResourceDisposition.Skip);
        }
        var resolver = new BootstrapPlannedSchemaBindings(bindings, planning, operation);
        var result = declared.Effective is { } effective
            ? await service.PreviewEffectiveAsync(effective, scope, ns, resolver, ct)
            : await service.PreviewAsync(new(declared.Draft!, scope, ns), resolver, ct);
        if (result.Fingerprint is null || result.Mapping is null || result.Target is null)
            return new(BootstrapResourceDisposition.Invalid, result.Diagnostics.Select(issue => new BootstrapResourcePlanDetail(
                Kind, resource.Metadata.Name, BootstrapResourceDisposition.Invalid, $"{issue.SchemaPointer} {issue.Code}: {issue.Message}")).ToArray());
        _ = WorkspaceBootstrapResource.Created(planning, Kind, resource.Metadata.Name, ns, resource);
        RegisterTarget(planning, resource, declared.Version, result.Target, result.Mapping.TargetEntitySet);
        return new(BootstrapResourceDisposition.Create, [new(Kind, resource.Metadata.Name, BootstrapResourceDisposition.Create,
            JsonSerializer.Serialize(new { declared.Version, Model = result.Target.Content, result.Mapping, result.Fingerprint }, Json))]);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var declared = Parse(resource);
        var scope = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        var ns = resource.Metadata.Namespace;
        if (await FindVersionAsync(declared, scope, ns, resource.Metadata.Name, ct) is not null)
            return BootstrapResourceApplyResult.Skipped;
        var existing = await service.FindAsync(scope, ns, resource.Metadata.Name, ct);
        if (declared.Effective is { } effective)
        {
            await service.PublishEffectiveAsync(resource.Metadata.Name, declared.DisplayName, declared.Version, effective,
                scope, ns, existing?.ETag, null, ct);
            return BootstrapResourceApplyResult.Created;
        }
        var design = new DataMaterializationPreviewRequest(declared.Draft!, scope, ns);
        var preview = await service.PreviewAsync(design, ct);
        if (preview.Fingerprint is null)
            throw new InvalidOperationException("bootstrap_materialization_invalid");
        await service.PublishAsync(new(resource.Metadata.Name, declared.DisplayName, declared.Version, design, preview.Fingerprint, existing?.ETag), ct);
        return BootstrapResourceApplyResult.Created;
    }

    private async Task<DataMaterializationVersion?> FindVersionAsync(Declaration declared, ResourceScopeRef scope, ResourceNamespace ns,
        string name, CancellationToken ct)
    {
        var resource = await service.FindAsync(scope, ns, name, ct);
        var version = resource?.Value.Versions.SingleOrDefault(value => value.Version == declared.Version);
        if (version is not null && version.AuthoringDigest != (declared.Effective is { } effective
            ? DataMaterializationService.AuthoringDigest(effective) : DataMaterializationService.AuthoringDigest(declared.Draft)))
            throw new InvalidOperationException("bootstrap_materialization_version_conflict");
        return version;
    }

    private static Declaration Parse(BootstrapResourceDocument resource)
    {
        var declaration = resource.Definition.Deserialize<Declaration>(Json);
        return declaration is not null && (declaration.Draft is null) != (declaration.Effective is null)
            ? declaration : throw new InvalidOperationException("bootstrap_materialization_required");
    }

    private static void RegisterTarget(BootstrapPlanningContext planning, BootstrapResourceDocument document, string version,
        SchemaBindingSnapshot model, string entitySet)
    {
        planning.Register(Publication(version), document.Metadata.Name, document.Metadata.Namespace.Value, document with
        { Definition = JsonSerializer.SerializeToElement(new TargetEvidence(model, entitySet), Json) });
    }

    internal static TargetEvidence? PlannedTarget(BootstrapPlanningContext? planning, ScopedResourceAddress address, string version,
        ResourceScopeRef owner) =>
        address.ScopeRef == owner && planning is not null
        && planning.TryGetDocument(Publication(version), address.Name, address.Namespace.Value, out var document)
            ? document.Definition.Deserialize<TargetEvidence>(Json) : null;

    private static string Publication(string version) => $"{DataMaterializationKinds.DataMaterialization}:Published:{version}";

    internal sealed record TargetEvidence(SchemaBindingSnapshot Model, string EntitySet);

    internal sealed record Declaration(string DisplayName, string Version,
        DataMaterializationDraft? Draft = null, DataMaterializationEffectiveDefinition? Effective = null);
}

internal sealed class StoreBootstrapResourceHandler(StoreService spaces, DataMaterializationService materializations,
    DataMaterializationBindingService bindings, StorageManagementService storages,
    ISchemaBindingResolver schemaBindings, StoreProfileManagementService profiles, StoreBindingService allocation) : IBootstrapResourceHandler
{
    public string Kind => StoreResourceKinds.Store;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        var declared = Parse(resource);
        var scope = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        var ns = resource.Metadata.Namespace;
        if (declared.StoreProfile is { } profile)
        {
            var existing = await FindAsync(scope, ns, resource.Metadata.Name, ct);
            var selected = await ReadProfileAsync(profile, scope, ns, planning, ct);
            if (existing is not null)
                return selected is not null && existing.Definition.ProfileVersion == StoreProfileManagementService.Reference(selected)
                    && MatchesCollections(existing, declared, selected.Snapshot.Storage.Storage)
                    ? PlanExisting(existing, resource, planning) : new(BootstrapResourceDisposition.Conflict);
            return WorkspaceBootstrapResource.Created(planning, Kind, resource.Metadata.Name, ns, resource);
        }
        var storage = declared.Storage!.Address(StorageResourceKinds.Storage, scope, ns);
        var configured = (await storages.GetExactAsync(storage.ScopeRef, storage.Namespace, storage.Name, ct))?.Value;
        if (configured is null && !Planned(planning, storage, scope))
            throw new InvalidOperationException("bootstrap_store_storage_unavailable");
        var previous = await FindAsync(scope, ns, resource.Metadata.Name, ct);
        if (configured is not null)
        {
            var reference = new StorageRevisionReference(storage, configured.Uid, configured.Generation,
                StorageDigests.Binding(configured.Definition));
            var selected = await ChooseTypeAsync(reference, scope, ns, declared.StoreType!, ct);
            if (previous is not null)
            {
                if (previous.Definition.Storage != reference || previous.Definition.ProfileVersion is not { } exact)
                    throw new InvalidOperationException("bootstrap_store_binding_conflict");
                var published = (await profiles.ResolveAsync(exact, new(scope, previous.Address), ct)).Snapshot;
                if (published.StoreType != selected.Type || declared.PinMaterializationModel && published.ExpectedModel is null)
                    throw new InvalidOperationException("bootstrap_store_binding_conflict");
            }
        }
        if (declared.Materialization is null)
        {
            var resolver = new BootstrapPlannedSchemaBindings(schemaBindings, planning, operation);
            foreach (var collection in declared.Collections ?? [])
                if (collection.SchemaBinding is { } binding)
                    _ = await resolver.ResolveAsync($"/collections/{collection.Name}/schema", binding,
                        new(scope, ns, SchemaFormatIds.JsonSchema), ct);
            if (previous is not null)
                return MatchesCollections(previous, declared, storage)
                    ? PlanExisting(previous, resource, planning) : new(BootstrapResourceDisposition.Conflict);
            return WorkspaceBootstrapResource.Created(planning, Kind, resource.Metadata.Name, ns, resource);
        }
        var model = declared.Materialization.Address(scope, ns);
        var definition = await materializations.FindAsync(model.ScopeRef, model.Namespace, model.Name, ct);
        var version = definition?.Value.Versions.SingleOrDefault(candidate => candidate.Version == declared.Materialization.Version);
        if (version is null && !Planned(planning, model, scope))
            throw new InvalidOperationException("bootstrap_store_materialization_unavailable");
        var revision = previous?.ModelRevisions.SingleOrDefault(candidate => candidate.Version == declared.ModelVersion);
        if (revision is not null)
        {
            if (version is null || !DataMaterializationService.SameDefinition(revision.Model, version.Target)
                || !MatchesCollections(previous!, declared, storage))
                return new(BootstrapResourceDisposition.Conflict);
            return new(BootstrapResourceDisposition.Skip);
        }
        if (previous is { ModelRevisions.Count: > 0 })
            return new(BootstrapResourceDisposition.Conflict);
        _ = WorkspaceBootstrapResource.Created(planning, Kind, resource.Metadata.Name, ns, resource);
        return new(BootstrapResourceDisposition.Create, [new(Kind, resource.Metadata.Name, BootstrapResourceDisposition.Create,
            $"Adopt {model.Name} {declared.Materialization.Version} as {declared.ModelVersion} on {storage.Name}.")]);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var declared = Parse(resource);
        var scope = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        var ns = resource.Metadata.Namespace;
        if (declared.StoreProfile is { } profile)
        {
            var selected = await ReadProfileAsync(profile, scope, ns, null, ct)
                ?? throw new InvalidOperationException("bootstrap_store_profile_version_unavailable");
            var profileReference = StoreProfileManagementService.Reference(selected);
            var existing = await FindAsync(scope, ns, resource.Metadata.Name, ct);
            if (existing is not null && (existing.Definition.ProfileVersion != profileReference
                || !MatchesCollections(existing, declared, selected.Snapshot.Storage.Storage)))
                return BootstrapResourceApplyResult.Conflict;
            var stored = existing is null
                ? await spaces.CreateAsync(new(resource.Metadata.Name, declared.DisplayName, scope, ns,
                    declared.Description, declared.Collections, ProfileVersion: profileReference), ct)
                : await spaces.GetAsync(scope, ns, resource.Metadata.Name, ct);
            return await FinishProvisioningAsync(stored, existing, ct);
        }
        var storage = declared.Storage!.Address(StorageResourceKinds.Storage, scope, ns);
        var physical = (await storages.GetExactAsync(storage.ScopeRef, storage.Namespace, storage.Name, ct))?.Value
            ?? throw new InvalidOperationException("bootstrap_store_storage_unavailable");
        var reference = new StorageRevisionReference(storage, physical.Uid, physical.Generation, StorageDigests.Binding(physical.Definition));
        var previous = await FindAsync(scope, ns, resource.Metadata.Name, ct);
        var choice = await ChooseTypeAsync(reference, scope, ns, declared.StoreType!, ct);
        var create = new CreateStoreRequest(resource.Metadata.Name, declared.DisplayName, scope, ns, declared.Description,
            declared.Collections, NewProfile: new(declared.DisplayName, reference, choice.Type,
                JsonSerializer.SerializeToElement(new { }), choice.Operations));
        if (declared.Materialization is null)
        {
            if (previous is not null && (!MatchesCollections(previous, declared, storage) || previous.Definition.Storage != reference
                || previous.Definition.ProfileVersion is not { } exact
                || (await profiles.ResolveAsync(exact, new(scope, previous.Address), ct)).Snapshot.StoreType != choice.Type))
                return BootstrapResourceApplyResult.Conflict;
            var stored = previous is null ? await spaces.CreateAsync(create, ct)
                : await spaces.GetAsync(scope, ns, resource.Metadata.Name, ct);
            return await FinishProvisioningAsync(stored, previous, ct);
        }
        var materialization = await ResolveReferenceAsync(materializations, declared.Materialization, scope, ns, ct);
        if (declared.PinMaterializationModel)
        {
            var version = await materializations.ResolveAsync(materialization, scope, ct);
            create = create with { NewProfile = create.NewProfile! with { ExpectedModel = DataMaterializationService.Binding(version.Target) } };
        }
        await bindings.BindAsync(new(materialization, NewSpace: create, ModelVersion: declared.ModelVersion!,
            SharedSchema: declared.SharedSchema), ct);
        return previous?.ModelRevisions.Any(version => version.Version == declared.ModelVersion) == true
            ? BootstrapResourceApplyResult.Skipped : BootstrapResourceApplyResult.Created;
    }

    private BootstrapResourcePlanResult PlanExisting(StoreResource existing, BootstrapResourceDocument resource, BootstrapPlanningContext planning) =>
        existing.Status.ProvisioningState == ProvisioningState.Succeeded
            ? new(BootstrapResourceDisposition.Skip)
            : WorkspaceBootstrapResource.Created(planning, Kind, resource.Metadata.Name, resource.Metadata.Namespace, resource);

    private async Task<BootstrapResourceApplyResult> FinishProvisioningAsync(StoredResource<StoreResource> stored, StoreResource? previous, CancellationToken ct)
    {
        var ready = await allocation.ReconcileManualAsync(stored, ct);
        if (ready.Value.Status.ProvisioningState != ProvisioningState.Succeeded)
            throw new InvalidOperationException("bootstrap_store_provisioning_not_ready");
        return previous?.Status.ProvisioningState == ProvisioningState.Succeeded ? BootstrapResourceApplyResult.Skipped : BootstrapResourceApplyResult.Created;
    }

    private async Task<StoreProfileTypeOption> ChooseTypeAsync(StorageRevisionReference reference, ResourceScopeRef scope, ResourceNamespace ns,
        StoreTypeSelection choice, CancellationToken ct) =>
        await ChooseTypeAsync(profiles, reference, scope, ns, choice, ct);

    private static async Task<StoreProfileTypeOption> ChooseTypeAsync(StoreProfileManagementService profiles,
        StorageRevisionReference reference, ResourceScopeRef scope, ResourceNamespace ns, StoreTypeSelection choice, CancellationToken ct)
    {
        var choices = await profiles.ListStoreTypesAsync(reference, scope, ns, ct);
        return choices.SingleOrDefault(option => option.Type.ContributionId == choice.Id && option.Type.Version == choice.Version)
            ?? throw new InvalidOperationException("bootstrap_store_type_unavailable");
    }

    internal static async Task<DataMaterializationReference> ResolveReferenceAsync(DataMaterializationService materializations,
        BootstrapMaterializationName reference, ResourceScopeRef scope, ResourceNamespace ns, CancellationToken ct)
    {
        var address = reference.Address(scope, ns);
        var definition = (await materializations.FindAsync(address.ScopeRef, address.Namespace, address.Name, ct))?.Value
            ?? throw new InvalidOperationException("bootstrap_materialization_unavailable");
        var version = definition.Versions.SingleOrDefault(candidate => candidate.Version == reference.Version)
            ?? throw new InvalidOperationException("bootstrap_materialization_version_unavailable");
        return DataMaterializationService.Reference(definition, version);
    }

    internal static bool Planned(BootstrapPlanningContext planning, ScopedResourceAddress address, ResourceScopeRef scope) =>
        address.ScopeRef == scope && WorkspaceBootstrapResource.IsAvailable(planning, address.Kind, address.Name, address.Namespace);

    internal static (ScopedResourceAddress Address, string Version)? PlannedProfile(BootstrapResourceDocument resource, ResourceScopeRef scope) =>
        Parse(resource).StoreProfile is { } profile
            ? (new(profile.ScopeRef ?? scope, profile.Namespace ?? resource.Metadata.Namespace, StoreProfileKinds.Definition, profile.Name), profile.Version)
            : null;

    internal static async Task<(IReadOnlyList<StoreOperationRequirement> Operations, bool Local)?> PlannedInlineOperationsAsync(
        BootstrapResourceDocument resource, ResourceScopeRef scope, BootstrapPlanningContext planning, IResourceStore resources,
        StoreProfileManagementService profiles, CancellationToken ct)
    {
        var declaration = Parse(resource);
        var ns = resource.Metadata.Namespace;
        var address = declaration.Storage!.Address(StorageResourceKinds.Storage, scope, ns);
        var choice = declaration.StoreType!;
        if ((await resources.GetExactAsync<StorageResource>(address, ct))?.Value is { } storage)
        {
            var revision = new StorageRevisionReference(address, storage.Uid, storage.Generation, StorageDigests.Binding(storage.Definition));
            var selected = await ChooseTypeAsync(profiles, revision, scope, ns, choice, ct);
            return (selected.Operations, selected.Type == StoreProfileImplementationResolver.Local
                || selected.Type == StoreProfileImplementationResolver.RetirableLocal);
        }
        if (address.ScopeRef == scope && planning.TryGetDocument(address.Kind, address.Name, address.Namespace.Value, out var document)
            && StoreProfileBootstrapResourceHandler.IsPlannedLocalStorage(document.Definition))
            return (StoreProfileImplementationResolver.PlannedLocalOperations(choice.Id, choice.Version,
                document.Definition.TryGetProperty("envelope", out var envelope) ? envelope : default), true);
        return null;
    }

    private async Task<StoreResource?> FindAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct)
    {
        try { return (await spaces.GetAsync(scope, ns, name, ct)).Value; }
        catch (StoreException error) when (error.Code == "store_not_found") { return null; }
    }

    private async Task<StoreProfileVersionResource?> ReadProfileAsync(ProfileSelection profile, ResourceScopeRef scope,
        ResourceNamespace ns, BootstrapPlanningContext? planned, CancellationToken ct)
    {
        var address = new ScopedResourceAddress(profile.ScopeRef ?? scope, profile.Namespace ?? ns, StoreProfileKinds.Definition, profile.Name);
        try { return (await profiles.GetVersionAsync(address.ScopeRef, address.Namespace, address.Name, profile.Version, ct)).Value; }
        catch (StoreException error) when (planned is not null
            && error.Code is "store_profile_not_found" or "store_profile_version_unavailable")
        {
            if (address.ScopeRef == scope && planned.TryGetDocument(address.Kind, address.Name, address.Namespace.Value, out var document)
                && ResourceManifestSerializer.FromJson<StoreProfileBootstrapResourceHandler.Declaration>(document.Definition.GetRawText()).Publish == profile.Version)
                return null;
            throw;
        }
    }

    private static Declaration Parse(BootstrapResourceDocument resource)
    {
        var definition = ResourceManifestSerializer.FromJson<Declaration>(resource.Definition.GetRawText());
        if (definition.PinMaterializationModel && (definition.Materialization is null || definition.SharedSchema is not null))
            throw new InvalidOperationException("bootstrap_store_pin_requires_materialization_model");
        if (definition is { StoreProfile: not null, Storage: null, StoreType: null, Materialization: null })
        {
            SchemaManagementService.ValidatePublicationVersion(definition.StoreProfile.Version);
            return definition;
        }
        if (definition is { StoreProfile: null, Storage: not null, StoreType: not null }
            && !string.IsNullOrWhiteSpace(definition.StoreType.Id) && !string.IsNullOrWhiteSpace(definition.StoreType.Version))
            return definition;
        throw new InvalidOperationException("bootstrap_store_type_required");
    }

    private static bool MatchesCollections(StoreResource previous, Declaration declared, ScopedResourceAddress storage)
    {
        var expected = declared.Collections ?? [];
        return previous.Definition.Storage.Storage == storage
            && previous.Definition.Collections.Count == expected.Count && expected.All(item =>
                previous.Definition.Collections.SingleOrDefault(value => value.Name == item.Name) is { } actual
                && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(item.SchemaBinding), JsonSerializer.SerializeToElement(actual.SchemaBinding))
                && (item.SchemaBinding is not null || JsonElement.DeepEquals(item.Schema, actual.Schema))
                && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(item.Policy), JsonSerializer.SerializeToElement(actual.Policy)));
    }

    private sealed record StoreTypeSelection(string Id, string Version);
    private sealed record ProfileSelection(string Name, string Version, ResourceNamespace? Namespace = null, ResourceScopeRef? ScopeRef = null);

    private sealed record Declaration(string DisplayName, BootstrapResourceName? Storage, StoreTypeSelection? StoreType, BootstrapMaterializationName? Materialization = null,
        string? ModelVersion = null, string? Description = null, CreateMaterializationSchema? SharedSchema = null,
        IReadOnlyList<StoreDocumentCollection>? Collections = null, ProfileSelection? StoreProfile = null, bool PinMaterializationModel = false);
}
