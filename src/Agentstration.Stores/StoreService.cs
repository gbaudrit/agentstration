using System.Text.RegularExpressions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Stores;

public sealed partial class StoreService(
    IResourceStore resources,
    IResourceScopeOperations scopes,
    ISchemaBindingResolver schemaBindings,
    IStorageResolver storages,
    IResourceAccessPolicyService access,
    IStoreProviderValidation provider,
    IEnumerable<IStoreModelFormat> formats,
    TimeProvider clock, IStoreCollectionSchemaValidator? collectionSchemas = null)
{
    public Task<IReadOnlyList<StoredResource<StoreResource>>> ListAsync(int skip, int take, CancellationToken ct)
    {
        if (skip < 0 || take is < 1 or > 101)
            throw new StoreException("store_page_invalid", "The requested page is invalid.");
        return resources.ListVisibleAsync<StoreResource>(scopes.DefaultScopeRef(StoreResourceKinds.Store),
            StoreResourceKinds.Store, skip, take, ct);
    }

    public async Task<StoredResource<StoreResource>> GetAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct) =>
        await resources.GetExactAsync<StoreResource>(Address(scope, ns, name), ct)
        ?? throw new StoreException("store_not_found", "Store not found.", 404);

    public Task<StoredResource<StoreResource>> CreateAsync(CreateStoreRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = request.ScopeRef ?? scopes.DefaultScopeRef(StoreResourceKinds.Store);
        if (request.Name is not { Length: > 0 and <= 128 } || !TechnicalName().IsMatch(request.Name)
            || request.Definition?.DisplayName is not { Length: > 0 and <= 200 }
            || string.IsNullOrWhiteSpace(request.Definition.DisplayName) || request.Definition.Description?.Length > 2000
            || request.Definition.Storage is null)
            throw new StoreException("store_invalid", "An exact Storage and bounded names are required.");
        var resource = new StoreResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreResourceKinds.Store,
            ScopeRef = scope,
            Metadata = new() { Name = request.Name, Namespace = request.Namespace ?? ResourceNamespace.Default },
            Definition = request.Definition,
            Generation = 1,
            Status = new() { ProvisioningState = ProvisioningState.Succeeded }
        };
        ResourceScopePolicy.EnsureAllowed(resource, scope);
        return scopes.WriteAsync(resource, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var storage = await storages.ResolveAsync(resource.Definition.Storage, new(scope, resource.Address), token);
            var collections = await PrepareCollectionsAsync(resource with { Definition = resource.Definition with { Collections = [] } },
                storage, request.Definition.Collections, token);
            return await resources.PutExactAsync(scope,
                resource with { Definition = resource.Definition with { Collections = collections } }, null, ifNoneMatch: true, token);
        }, ct);
    }

    public async Task<StoredResource<StoreResource>> AdoptAsync(
        ResourceScopeRef scope, ResourceNamespace ns, string name,
        AdoptStoreModelRequest request, string? etag, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var existing = await GetAsync(scope, ns, name, ct);
        if (etag is null || existing.ETag != etag)
            throw new StoreException("store_revision_conflict", "Refresh the Store before adoption.", 409);
        SchemaManagementService.ValidatePublicationVersion(request.Version);
        return await scopes.WriteAsync(existing.Value, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var space = existing.Value;
            if (!space.Definition.Enabled)
                throw new StoreException("store_disabled", "The Store is disabled.", 409);
            if (space.ModelRevisions.Count >= 32 || space.ModelRevisions.Any(revision => revision.Version == request.Version))
                throw new StoreException("store_model_version_unavailable", "The revision version is already retained or retention capacity is exhausted.", 409);
            var previous = space.ModelRevisions.LastOrDefault();
            if (previous is not null && request.ExpectedSchemaHash is null)
                throw new StoreException("store_model_preview_required", "Review the changed schema before adopting it.", 409);
            var handler = formats.SingleOrDefault(format => format.Format == request.Format)
                ?? throw new StoreException("store_model_format_unsupported", "The model format is not supported.");
            var model = await schemaBindings.ResolveAsync("/model", request.Model, new(scope, ns, request.Format), token);
            if (request.ExpectedSchemaHash is not null && request.ExpectedSchemaHash != model.DefinitionHash)
                throw new StoreException("store_model_preview_stale", "Review the model again before adopting it.", 409);
            var sets = handler.EntitySets(model, token);
            if (sets is not { Count: > 0 and <= 32 } || sets.Distinct(StringComparer.Ordinal).Count() != sets.Count)
                throw new StoreException("store_entity_sets_invalid", "Choose a model with bounded unique entity sets.");
            if (previous is not null)
            {
                if (previous.Model.Format != model.Format || previous.Model.Dialect != model.Dialect
                    || !previous.EntitySets.All(set => sets.Contains(set.Name, StringComparer.Ordinal)))
                    throw new StoreException("store_model_incompatible", "Existing entity sets and their model dialect must remain available.", 409);
                handler.EnsureAdditive(previous, model, token);
            }
            var values = sets.Select(set => previous?.EntitySets.SingleOrDefault(old => old.Name == set)
                ?? new StoreEntitySet(Guid.NewGuid(), set)).ToArray();
            var revision = new StoreModelRevision(Guid.NewGuid(), request.Version, model, values, clock.GetUtcNow());
            foreach (var set in revision.EntitySets)
                await provider.CheckAsync(new(space, revision, set), new(scope, space.Address), token);

            var desired = space with { Generation = checked(space.Generation + 1), ModelRevisions = [.. space.ModelRevisions, revision] };
            return await resources.PutExactAsync(scope, desired, etag, ifNoneMatch: false, token);
        }, ct);
    }

    public async Task DeleteAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, string? etag, CancellationToken ct)
    {
        var existing = await GetAsync(scope, ns, name, ct);
        if (etag is null || existing.ETag != etag)
            throw new StoreException("store_revision_conflict", "Refresh the Store before deleting it.", 409);
        if (existing.Value.ModelRevisions.Count != 0)
            throw new StoreException("store_adoption_retained", "A Store with retained model adoptions cannot be deleted.", 409);
        var address = Address(scope, ns, name);
        await scopes.WriteAsync(existing.Value, scope, AuthorizationPermissions.ResourcesDelete, async token =>
        {
            await resources.DeleteExactAsync(address, etag, token);
            return true;
        }, ct);
    }

    public async Task<StoreModelTarget> ResolveAsync(StoreReference reference, Guid entitySetId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (reference.Address.Kind != StoreResourceKinds.Store || reference.Uid == Guid.Empty || reference.ModelRevisionUid == Guid.Empty)
            throw new StoreException("store_reference_invalid", "An exact Store and model revision are required.");
        var consumer = scopes.DefaultScopeRef(StoreResourceKinds.Store);
        var address = reference.Address;
        var space = (await GetAsync(address.ScopeRef, address.Namespace, address.Name, ct)).Value;
        if (!space.Definition.Enabled || space.Uid != reference.Uid)
            throw new StoreException("store_unavailable", "The exact Store is disabled or replaced.", 403);
        var authorization = await access.EvaluateAsync(new(space.Uid, address.ScopeRef, address.Namespace,
            StoreResourceKinds.Store, space.Generation), consumer, ResourceAccessAction.Use, ct);
        if (!authorization.Allowed)
            throw new StoreException("store_use_denied", "The Store is unavailable to the current scope.", 403);
        var revision = space.ModelRevisions.SingleOrDefault(candidate => candidate.Uid == reference.ModelRevisionUid)
            ?? throw new StoreException("store_adoption_not_found", "The exact adopted model is unavailable.", 404);
        var entitySet = revision.EntitySets.SingleOrDefault(candidate => candidate.Uid == entitySetId)
            ?? throw new StoreException("store_entity_set_not_found", "The entity set is unavailable in this adoption.", 404);
        return new(space, revision, entitySet);
    }

    private static ScopedResourceAddress Address(ResourceScopeRef scope, ResourceNamespace ns, string name) =>
        new(scope, ns, StoreResourceKinds.Store, name);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex TechnicalName();
}
