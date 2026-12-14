using System.Text.Json;
using Agentstration.Stores;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;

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
        if (await FindVersionAsync(declared, scope, ns, resource.Metadata.Name, ct) is not null)
            return new(BootstrapResourceDisposition.Skip);
        var resolver = new BootstrapPlannedSchemaBindings(bindings, planning, operation);
        var result = declared.Effective is { } effective
            ? await service.PreviewEffectiveAsync(effective, scope, ns, resolver, ct)
            : await service.PreviewAsync(new(declared.Draft!, scope, ns), resolver, ct);
        if (result.Fingerprint is null || result.Mapping is null || result.Target is null)
            return new(BootstrapResourceDisposition.Invalid, result.Diagnostics.Select(issue => new BootstrapResourcePlanDetail(
                Kind, resource.Metadata.Name, BootstrapResourceDisposition.Invalid, $"{issue.SchemaPointer} {issue.Code}: {issue.Message}")).ToArray());
        _ = WorkspaceBootstrapResource.Created(planning, Kind, resource.Metadata.Name, ns, resource);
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

    internal sealed record Declaration(string DisplayName, string Version,
        DataMaterializationDraft? Draft = null, DataMaterializationEffectiveDefinition? Effective = null);
}

internal sealed class StoreBootstrapResourceHandler(StoreService spaces, DataMaterializationService materializations,
    DataMaterializationBindingService bindings, StorageManagementService storages,
    ISchemaBindingResolver schemaBindings, StoreProfileManagementService profiles) : IBootstrapResourceHandler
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
        var storage = declared.Storage.Address(StorageResourceKinds.Storage, scope, ns);
        if (await storages.GetExactAsync(storage.ScopeRef, storage.Namespace, storage.Name, ct) is null && !Planned(planning, storage, scope))
            throw new InvalidOperationException("bootstrap_store_storage_unavailable");
        var previous = await FindAsync(scope, ns, resource.Metadata.Name, ct);
        if (declared.Materialization is null)
        {
            var resolver = new BootstrapPlannedSchemaBindings(schemaBindings, planning, operation);
            foreach (var collection in declared.Collections ?? [])
                if (collection.SchemaBinding is { } binding)
                    _ = await resolver.ResolveAsync($"/collections/{collection.Name}/schema", binding,
                        new(scope, ns, SchemaFormatIds.JsonSchema), ct);
            if (previous is not null)
                return new(MatchesCollections(previous, declared, storage) ? BootstrapResourceDisposition.Skip : BootstrapResourceDisposition.Conflict);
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
        var storage = declared.Storage.Address(StorageResourceKinds.Storage, scope, ns);
        var physical = (await storages.GetExactAsync(storage.ScopeRef, storage.Namespace, storage.Name, ct))?.Value
            ?? throw new InvalidOperationException("bootstrap_store_storage_unavailable");
        var reference = new StorageRevisionReference(storage, physical.Uid, physical.Generation, StorageDigests.Binding(physical.Definition));
        var previous = await FindAsync(scope, ns, resource.Metadata.Name, ct);
        var choices = await profiles.ListStoreTypesAsync(reference, scope, ns, ct);
        var choice = choices.SingleOrDefault(option => option.Type.ContributionId == declared.StoreType.Id
            && option.Type.Version == declared.StoreType.Version)
            ?? throw new InvalidOperationException("bootstrap_store_type_unavailable");
        var create = new CreateStoreRequest(resource.Metadata.Name, declared.DisplayName, scope, ns, declared.Description,
            declared.Collections, NewProfile: new(declared.DisplayName, reference, choice.Type,
                JsonSerializer.SerializeToElement(new { }), choice.Operations));
        if (declared.Materialization is null)
        {
            if (previous is not null)
            {
                if (!MatchesCollections(previous, declared, storage) || previous.Definition.Storage != reference)
                    throw new InvalidOperationException("bootstrap_store_binding_conflict");
                return BootstrapResourceApplyResult.Skipped;
            }
            await spaces.CreateAsync(create, ct);
            return BootstrapResourceApplyResult.Created;
        }
        var materialization = await ResolveReferenceAsync(materializations, declared.Materialization, scope, ns, ct);
        await bindings.BindAsync(new(materialization, NewSpace: create, ModelVersion: declared.ModelVersion!,
            SharedSchema: declared.SharedSchema), ct);
        return previous?.ModelRevisions.Any(version => version.Version == declared.ModelVersion) == true
            ? BootstrapResourceApplyResult.Skipped : BootstrapResourceApplyResult.Created;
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

    private async Task<StoreResource?> FindAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct)
    {
        try { return (await spaces.GetAsync(scope, ns, name, ct)).Value; }
        catch (StoreException error) when (error.Code == "store_not_found") { return null; }
    }

    private static Declaration Parse(BootstrapResourceDocument resource) =>
        resource.Definition.Deserialize<Declaration>(JsonSerializerOptions.Web) is { StoreType: not null } definition
            && !string.IsNullOrWhiteSpace(definition.StoreType.Id) && !string.IsNullOrWhiteSpace(definition.StoreType.Version)
        ? definition : throw new InvalidOperationException("bootstrap_store_type_required");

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

    private sealed record Declaration(string DisplayName, BootstrapResourceName Storage, StoreTypeSelection StoreType, BootstrapMaterializationName? Materialization = null,
        string? ModelVersion = null, string? Description = null, CreateMaterializationSchema? SharedSchema = null,
        IReadOnlyList<StoreDocumentCollection>? Collections = null);
}
