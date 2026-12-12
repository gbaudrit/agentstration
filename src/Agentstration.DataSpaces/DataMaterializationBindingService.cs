using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using static Agentstration.DataSpaces.DataMaterializationService;

namespace Agentstration.DataSpaces;

/// <summary>Applies an exact reviewed definition to a destination and resumes completed steps on retry.</summary>
public sealed class DataMaterializationBindingService(DataMaterializationService materializations, DataSpaceService spaces,
    SchemaManagementService schemas, IResourceScopeOperations scopes)
{
    public async Task<StructuredIngestionDesign> ConfirmAsync(ConfirmDataMaterializationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureChoice(request.ExistingSpace, request.EntitySetUid, request.NewSpace, request.ModelVersion, request.SharedSchema);
        await spaces.EnsureWriteAsync(DataSpacePermissions.PublishMaterialization, request.Publication.Design.ScopeRef, ct);
        await EnsureBindingPermissionsAsync(request.NewSpace, request.SharedSchema, ct);
        var prior = await materializations.FindExactAsync(request.Publication.Design.ScopeRef, request.Publication.Design.Namespace,
            request.Publication.Name, ct);
        if (prior?.Value.Versions.SingleOrDefault(version => version.Version == request.Publication.Version) is not { } exact
            || exact.Fingerprint != request.Publication.ExpectedFingerprint)
        {
            var review = await materializations.PreviewAsync(request.Publication.Design, ct);
            if (review.Fingerprint is null || review.Fingerprint != request.Publication.ExpectedFingerprint || review.Target is null || review.Mapping is null)
                throw Error("data_materialization_preview_stale", "Review a valid materialization preview before confirming.", 409);
            if (request.ExistingSpace is { } destination && request.EntitySetUid is { } set)
                await ResolveTargetAsync(destination, set, review.Target, review.Mapping.TargetEntitySet, ct);
        }
        var reference = await materializations.PublishAsync(request.Publication, ct);
        return await BindAsync(new(reference, request.ExistingSpace, request.EntitySetUid, request.NewSpace, request.ModelVersion,
            request.TechnicalAdaptation, request.SharedSchema), ct);
    }

    public async Task<StructuredIngestionDesign> BindAsync(BindDataMaterializationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureChoice(request.ExistingSpace, request.EntitySetUid, request.NewSpace, request.ModelVersion, request.SharedSchema);
        await EnsureBindingPermissionsAsync(request.NewSpace, request.SharedSchema, ct);
        var consumer = scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace);
        var version = await materializations.ResolveAsync(request.Materialization, consumer, ct);
        DataSpaceModelTarget target;
        if (request.ExistingSpace is { } existing && request.EntitySetUid is { } set)
            target = await ResolveTargetAsync(existing, set, version.Target, version.Mapping.TargetEntitySet, ct);
        else
        {
            var create = request.NewSpace!;
            var scope = create.ScopeRef ?? consumer;
            var ns = create.Namespace ?? ResourceNamespace.Default;
            var binding = request.SharedSchema is { } shared
                ? await ShareAsync(shared, scope, ns, version, ct)
                : Binding(version.Target);
            var space = await FindSpaceAsync(scope, ns, create.Name, ct);
            if (space is null)
            {
                try { space = await spaces.CreateAsync(create, ct); }
                catch (ResourceConcurrencyException)
                {
                    space = await FindSpaceAsync(scope, ns, create.Name, ct);
                    if (space is null) throw;
                }
            }
            if (space.Value.Definition != create.Definition)
                throw Error("data_materialization_destination_conflict", "The named DataSpace has a different configuration.", 409);

            var modelVersion = request.ModelVersion!;
            var revision = space.Value.ModelRevisions.SingleOrDefault(item => item.Version == modelVersion);
            if (revision is null)
            {
                if (space.Value.ModelRevisions.Count != 0)
                    throw Error("data_materialization_destination_conflict", "Choose the existing DataSpace and its exact model revision.", 409);
                var expectedHash = request.SharedSchema is null ? version.Target.DefinitionHash : JsonSchemaSelection.DefinitionHash(
                    version.Target.Format, version.Target.Dialect, version.Target.Content, published: true);
                space = await spaces.AdoptAsync(scope, ns, create.Name,
                    new(modelVersion, version.Target.Format, binding, expectedHash), space.ETag, ct);
                revision = space.Value.ModelRevisions.Single(item => item.Version == modelVersion);
            }
            var adoptedSet = revision.EntitySets.SingleOrDefault(item => item.Name == version.Mapping.TargetEntitySet)
                ?? throw Error("data_materialization_target_invalid", "The adopted model does not expose the reviewed entity set.");
            target = await ResolveTargetAsync(new(new(scope, ns, space.Value.Kind, space.Value.Name), space.Value.Uid, revision.Uid), adoptedSet.Uid,
                version.Target, version.Mapping.TargetEntitySet, ct);
        }
        return new(new(new(target.Space.ScopeRef!.Value, target.Space.Namespace, target.Space.Kind, target.Space.Name), target.Space.Uid, target.Revision.Uid), target.EntitySet.Uid,
            TechnicalAdaptation: request.TechnicalAdaptation)
        { Materialization = request.Materialization };
    }

    private async Task EnsureBindingPermissionsAsync(CreateDataSpaceRequest? newSpace, CreateMaterializationSchema? sharedSchema, CancellationToken ct)
    {
        var consumer = scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace);
        await spaces.EnsureAsync(DataSpacePermissions.BindMaterialization, consumer, ct);
        if (newSpace is null) return;
        var owner = newSpace.ScopeRef ?? consumer;
        await spaces.EnsureWriteAsync(DataSpacePermissions.Create, owner, ct);
        await spaces.EnsureWriteAsync(DataSpacePermissions.AdoptModel, owner, ct);
        if (sharedSchema is null) return;
        await spaces.EnsureWriteAsync(SchemaManagementService.CreatePermission, owner, ct);
        await spaces.EnsureWriteAsync(SchemaManagementService.PublishPermission, owner, ct);
    }

    private async Task<DataSpaceModelTarget> ResolveTargetAsync(DataSpaceReference reference, Guid entitySet,
        SchemaBindingSnapshot model, string name, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(reference, entitySet, ct);
        if (!SameDefinition(model, target.Revision.Model) || target.EntitySet.Name != name)
            throw Error("data_materialization_destination_incompatible", "The selected adoption and entity set must match the published materialization.", 409);
        return target;
    }

    private async Task<SchemaBinding> ShareAsync(CreateMaterializationSchema request, ResourceScopeRef scope,
        ResourceNamespace ns, DataMaterializationVersion version, CancellationToken ct)
    {
        SchemaManagementService.ValidatePublicationVersion(request.Version);
        var parent = await schemas.GetExactAsync(scope, ns, request.Name, ct);
        if (parent is null)
        {
            try
            {
                parent = await schemas.CreateAsync(new SchemaResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = SchemaResourceKinds.Schema,
                    ScopeRef = scope,
                    Metadata = new() { Name = request.Name, Namespace = ns },
                    Definition = new()
                    {
                        DisplayName = request.DisplayName,
                        Format = version.Target.Format,
                        Dialect = version.Target.Dialect,
                        Content = version.Target.Content
                    }
                }, ct);
            }
            catch (ResourceConcurrencyException)
            {
                parent = await schemas.GetExactAsync(scope, ns, request.Name, ct);
                if (parent is null) throw;
            }
        }
        var existing = await schemas.GetVersionAsync(scope, ns, request.Name, request.Version, ct);
        var effective = existing?.Value is { } published ? new SchemaBindingSnapshot("/target", published.Format, published.Dialect,
            published.Content, published.DefinitionHash) : new("/target", parent.Value.Definition.Format, parent.Value.Definition.Dialect,
            parent.Value.Definition.Content, "");
        if (!SameDefinition(version.Target, effective))
            throw Error("data_materialization_schema_conflict", "The shared Schema has a different definition.", 409);
        if (existing is null)
            await schemas.PublishAsync(scope, ns, request.Name, request.Version, ct, parent.Value.Uid, parent.Value.Generation);
        return new() { Reference = new() { Name = request.Name, Version = request.Version, ScopeRef = scope, Namespace = ns } };
    }

    private async Task<StoredResource<DataSpaceResource>?> FindSpaceAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct)
    {
        try { return await spaces.GetExactAsync(scope, ns, name, ct); }
        catch (DataSpaceException exception) when (exception.Code == "data_space_not_found") { return null; }
    }

    private static void EnsureChoice(DataSpaceReference? existing, Guid? set, CreateDataSpaceRequest? create, string? version, CreateMaterializationSchema? shared)
    {
        if (existing is not null && set is { } uid && uid != Guid.Empty && create is null && shared is null)
            return;
        if (existing is null && set is null && create is not null && !string.IsNullOrWhiteSpace(version))
        {
            SchemaManagementService.ValidatePublicationVersion(version);
            return;
        }
        throw Error("data_materialization_destination_required", "Choose an existing adoption or confirm a new DataSpace and model version.");
    }
}
