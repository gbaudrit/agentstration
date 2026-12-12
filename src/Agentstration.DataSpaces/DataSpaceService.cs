using System.Text.RegularExpressions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSpaces;

public sealed partial class DataSpaceService(
    IResourceStore resources,
    IResourceScopeOperations scopes,
    ISchemaBindingResolver schemaBindings,
    IStorageResolver storages,
    IResourceAccessPolicyService access,
    IDataSpaceProviderValidation provider,
    ICurrentRequestContext current,
    IScopedAuthorizationService authorization,
    IEnumerable<IDataSpaceModelFormat> formats,
    TimeProvider clock)
{
    public async Task<IReadOnlyList<StoredResource<DataSpaceResource>>> ListAsync(int skip, int take, CancellationToken ct)
    {
        if (skip < 0 || take is < 1 or > 101)
            throw new DataSpaceException("data_space_page_invalid", "The requested page is invalid.");
        var scope = scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace);
        await EnsureAsync(DataSpacePermissions.List, scope, ct);
        return await resources.ListVisibleAsync<DataSpaceResource>(scope, DataSpaceResourceKinds.DataSpace, skip, take, ct);
    }

    public async Task<StoredResource<DataSpaceResource>> GetAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct)
    {
        await EnsureAsync(DataSpacePermissions.Read, scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace), ct);
        return await GetExactAsync(scope, ns, name, ct);
    }

    internal async Task<StoredResource<DataSpaceResource>> GetExactAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct) =>
        await resources.GetExactAsync<DataSpaceResource>(Address(scope, ns, name), ct)
        ?? throw new DataSpaceException("data_space_not_found", "DataSpace not found.", 404);

    public Task<StoredResource<DataSpaceResource>> CreateAsync(CreateDataSpaceRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = request.ScopeRef ?? scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace);
        if (request.Name is not { Length: > 0 and <= 128 } || !TechnicalName().IsMatch(request.Name)
            || request.Definition?.DisplayName is not { Length: > 0 and <= 200 }
            || string.IsNullOrWhiteSpace(request.Definition.DisplayName) || request.Definition.Description?.Length > 2000
            || request.Definition.Storage is null)
            throw new DataSpaceException("data_space_invalid", "An exact Storage and bounded names are required.");
        var resource = new DataSpaceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSpaceResourceKinds.DataSpace,
            ScopeRef = scope,
            Metadata = new() { Name = request.Name, Namespace = request.Namespace ?? ResourceNamespace.Default },
            Definition = request.Definition,
            Generation = 1,
            Status = new() { ProvisioningState = ProvisioningState.Succeeded }
        };
        ResourceScopePolicy.EnsureAllowed(resource, scope);
        return scopes.WriteAsync(resource, scope, DataSpacePermissions.Create, async token =>
        {
            var storage = await storages.ResolveAsync(resource.Definition.Storage, new(scope, resource.Address), token);
            if (storage.Documents?.Structured is not { Count: > 0 })
                throw new DataSpaceException("data_space_provider_unavailable", "The Storage has no structured model capability.");
            return await resources.PutExactAsync(scope, resource, null, ifNoneMatch: true, token);
        }, ct);
    }

    public async Task<StoredResource<DataSpaceResource>> AdoptAsync(
        ResourceScopeRef scope, ResourceNamespace ns, string name,
        AdoptDataSpaceModelRequest request, string? etag, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnsureWriteAsync(DataSpacePermissions.AdoptModel, scope, ct);
        var existing = await GetExactAsync(scope, ns, name, ct);
        if (etag is null || existing.ETag != etag)
            throw new DataSpaceException("data_space_revision_conflict", "Refresh the DataSpace before adoption.", 409);
        SchemaManagementService.ValidatePublicationVersion(request.Version);
        return await scopes.WriteAsync(existing.Value, scope, DataSpacePermissions.AdoptModel, async token =>
        {
            var space = existing.Value;
            if (!space.Definition.Enabled)
                throw new DataSpaceException("data_space_disabled", "The DataSpace is disabled.", 409);
            if (space.ModelRevisions.Count >= 32 || space.ModelRevisions.Any(revision => revision.Version == request.Version))
                throw new DataSpaceException("data_space_model_version_unavailable", "The revision version is already retained or retention capacity is exhausted.", 409);
            var previous = space.ModelRevisions.LastOrDefault();
            if (previous is not null && request.ExpectedSchemaHash is null)
                throw new DataSpaceException("data_space_model_preview_required", "Review the changed schema before adopting it.", 409);
            var handler = formats.SingleOrDefault(format => format.Format == request.Format)
                ?? throw new DataSpaceException("data_space_model_format_unsupported", "The model format is not supported.");
            var model = await schemaBindings.ResolveAsync("/model", request.Model, new(scope, ns, request.Format), token);
            if (request.ExpectedSchemaHash is not null && request.ExpectedSchemaHash != model.DefinitionHash)
                throw new DataSpaceException("data_space_model_preview_stale", "Review the model again before adopting it.", 409);
            var sets = handler.EntitySets(model, token);
            if (sets is not { Count: > 0 and <= 32 } || sets.Distinct(StringComparer.Ordinal).Count() != sets.Count)
                throw new DataSpaceException("data_space_entity_sets_invalid", "Choose a model with bounded unique entity sets.");
            if (previous is not null)
            {
                if (previous.Model.Format != model.Format || previous.Model.Dialect != model.Dialect
                    || !previous.EntitySets.All(set => sets.Contains(set.Name, StringComparer.Ordinal)))
                    throw new DataSpaceException("data_space_model_incompatible", "Existing entity sets and their model dialect must remain available.", 409);
                handler.EnsureAdditive(previous, model, token);
            }
            var values = sets.Select(set => previous?.EntitySets.SingleOrDefault(old => old.Name == set)
                ?? new DataSpaceEntitySet(Guid.NewGuid(), set)).ToArray();
            var revision = new DataSpaceModelRevision(Guid.NewGuid(), request.Version, model, values, clock.GetUtcNow());
            foreach (var set in revision.EntitySets)
                await provider.CheckAsync(new(space, revision, set), new(scope, space.Address), token);

            var desired = space with { Generation = checked(space.Generation + 1), ModelRevisions = [.. space.ModelRevisions, revision] };
            return await resources.PutExactAsync(scope, desired, etag, ifNoneMatch: false, token);
        }, ct);
    }

    public async Task DeleteAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, string? etag, CancellationToken ct)
    {
        await EnsureWriteAsync(DataSpacePermissions.Delete, scope, ct);
        var existing = await GetExactAsync(scope, ns, name, ct);
        if (etag is null || existing.ETag != etag)
            throw new DataSpaceException("data_space_revision_conflict", "Refresh the DataSpace before deleting it.", 409);
        if (existing.Value.ModelRevisions.Count != 0)
            throw new DataSpaceException("data_space_adoption_retained", "A DataSpace with retained model adoptions cannot be deleted.", 409);
        var address = Address(scope, ns, name);
        await scopes.WriteAsync(existing.Value, scope, DataSpacePermissions.Delete, async token =>
        {
            await resources.DeleteExactAsync(address, etag, token);
            return true;
        }, ct);
    }

    public async Task<DataSpaceModelTarget> ResolveAsync(DataSpaceReference reference, Guid entitySetId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (reference.Address.Kind != DataSpaceResourceKinds.DataSpace || reference.Uid == Guid.Empty || reference.ModelRevisionUid == Guid.Empty)
            throw new DataSpaceException("data_space_reference_invalid", "An exact DataSpace and model revision are required.");
        var consumer = scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace);
        var address = reference.Address;
        var space = (await GetExactAsync(address.ScopeRef, address.Namespace, address.Name, ct)).Value;
        if (!space.Definition.Enabled || space.Uid != reference.Uid)
            throw new DataSpaceException("data_space_unavailable", "The exact DataSpace is disabled or replaced.", 403);
        var authorization = await access.EvaluateAsync(new(space.Uid, address.ScopeRef, address.Namespace,
            DataSpaceResourceKinds.DataSpace, space.Generation), consumer, ResourceAccessAction.Use, ct);
        if (!authorization.Allowed)
            throw new DataSpaceException("data_space_use_denied", "The DataSpace is unavailable to the current scope.", 403);
        var revision = space.ModelRevisions.SingleOrDefault(candidate => candidate.Uid == reference.ModelRevisionUid)
            ?? throw new DataSpaceException("data_space_adoption_not_found", "The exact adopted model is unavailable.", 404);
        var entitySet = revision.EntitySets.SingleOrDefault(candidate => candidate.Uid == entitySetId)
            ?? throw new DataSpaceException("data_space_entity_set_not_found", "The entity set is unavailable in this adoption.", 404);
        return new(space, revision, entitySet);
    }

    private static ScopedResourceAddress Address(ResourceScopeRef scope, ResourceNamespace ns, string name) =>
        new(scope, ns, DataSpaceResourceKinds.DataSpace, name);

    internal Task EnsureAsync(string permission, ResourceScopeRef scope, CancellationToken ct) =>
        current.AccessMode == ControlPlaneAccessMode.System ? Task.CompletedTask : authorization.EnsureAsync(permission, scope, ct);

    internal Task EnsureWriteAsync(string permission, ResourceScopeRef scope, CancellationToken ct)
    {
        if (current.AccessMode != ControlPlaneAccessMode.System && scope != scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace))
            throw new ResourceScopeAccessDeniedException(scope);
        return EnsureAsync(permission, scope, ct);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex TechnicalName();
}
