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
    TimeProvider clock, IStoreCollectionSchemaValidator? collectionSchemas = null,
    StoreProfileManagementService? profiles = null, IResourceLifecycleStore? lifecycle = null)
{
    public Task<IReadOnlyList<StoredResource<StoreResource>>> ListAsync(int skip, int take, CancellationToken ct)
        => ListAsync(skip, take, false, ct);

    public Task<IReadOnlyList<StoredResource<StoreResource>>> ListAsync(int skip, int take, bool selectable, CancellationToken ct)
    {
        if (skip < 0 || take is < 1 or > 101)
            throw new StoreException("store_page_invalid", "The requested page is invalid.");
        var target = scopes.DefaultScopeRef(StoreResourceKinds.Store);
        return lifecycle.ListPageAsync((offset, limit, token) => resources.ListVisibleAsync<StoreResource>(target,
            StoreResourceKinds.Store, offset, limit, token), skip, take, selectable ? ProjectSelectableModelsAsync : null, ct);

        Task<IReadOnlyList<StoredResource<StoreResource>>> ProjectSelectableModelsAsync(
            IReadOnlyList<StoredResource<StoreResource>> candidates, CancellationToken token) =>
            lifecycle.ProjectListedVersionsAsync(candidates, ResourceLifecycleKinds.StoreModelRevision,
                store => (store.ModelRevisions.LastOrDefault()?.Version ?? "", store.ModelRevisions),
                revision => (revision.Version, false), (store, _, listed) => store with { ModelRevisions = listed }, token);
    }

    public async Task<StoredResource<StoreResource>> GetAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct) =>
        await resources.GetExactAsync<StoreResource>(Address(scope, ns, name), ct)
        ?? throw new StoreException("store_not_found", "Store not found.", 404);

    public Task<StoredResource<StoreResource>> CreateAsync(CreateStoreRequest request, CancellationToken ct) =>
        CreateAsync(request, null, null, ct);

    internal async Task<StoredResource<StoreResource>> CreateAsync(CreateStoreRequest request,
        InstanceResolutionKey? key, StoreBindingPolicy? policy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = request.ScopeRef ?? scopes.DefaultScopeRef(StoreResourceKinds.Store);
        var ns = request.Namespace ?? ResourceNamespace.Default;
        var address = Address(scope, ns, request.Name);
        var reference = await ResolveCreationProfileAsync(address, request, ct);
        var version = await ProfileManagement.ResolveAsync(reference, new(scope, address.Address), ct);
        var snapshot = version.Snapshot;
        var definition = new StoreDefinition(request.DisplayName, snapshot.Storage, request.Description)
        {
            ProfileVersion = reference,
            Collections = request.Collections ?? []
        };
        var intent = new StoreProvisioningIntent(StorageDigests.Schema(snapshot.Options), RequiresEnsure(snapshot))
        { ResolutionKey = key, Policy = policy };
        var resource = new StoreResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreResourceKinds.Store,
            ScopeRef = scope,
            Metadata = new() { Name = request.Name, Namespace = ns },
            Definition = definition,
            Generation = 1,
            Provisioning = intent,
            Status = new()
            {
                ProvisioningState = intent.RequiresEnsure
                ? ProvisioningState.Accepted : ProvisioningState.Succeeded
            }
        };
        ResourceScopePolicy.EnsureAllowed(resource, scope);
        return await scopes.WriteAsync(resource, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var storage = await storages.ResolveAsync(resource.Definition.Storage, new(scope, resource.Address), token);
            var collections = await PrepareCollectionsAsync(resource with { Definition = resource.Definition with { Collections = [] } },
                storage, definition.Collections, token);
            return await resources.PutExactAsync(scope,
                resource with { Definition = resource.Definition with { Collections = collections } }, null, ifNoneMatch: true, token);
        }, ct);
    }

    internal async Task<StoreProfileVersionReference> ResolveCreationProfileAsync(ScopedResourceAddress address,
        CreateStoreRequest request, CancellationToken ct)
    {
        if (request.Name is not { Length: > 0 and <= 128 } || !TechnicalName().IsMatch(request.Name)
            || request.DisplayName is not { Length: > 0 and <= 200 } || string.IsNullOrWhiteSpace(request.DisplayName)
            || request.Description?.Length > 2000 || (request.ProfileVersion is null) == (request.NewProfile is null))
            throw new StoreException("store_invalid", "Specify bounded Store names and either an exact publication or a new profile.");
        return request.ProfileVersion ?? await ProfileManagement.PublishForStoreAsync(address, request.NewProfile!, ct);
    }

    public Task<StoreModelAdoptionPreview> PreviewAdoptionAsync(ResourceScopeRef scope, ResourceNamespace ns, string name,
        AdoptStoreModelRequest request, string? etag, CancellationToken ct) =>
        WithCheckedModelAsync(scope, ns, name, request, etag, static (space, revision, changes, _) =>
            Task.FromResult(new StoreModelAdoptionPreview(space.ModelRevisions.LastOrDefault()?.Version,
                revision.Version, revision.Model.DefinitionHash, changes.Take(StoreModelAdoptionPreview.MaximumChanges).ToArray(),
                space.Producers.Count,
                space.Producers.Count(item => item.Configuration.Materialization is not null),
                space.Producers.Count(item => item.Publication is not null),
                changes.Count > StoreModelAdoptionPreview.MaximumChanges)), ct);

    public Task<StoredResource<StoreResource>> AdoptAsync(ResourceScopeRef scope, ResourceNamespace ns, string name,
        AdoptStoreModelRequest request, string? etag, CancellationToken ct) =>
        WithCheckedModelAsync(scope, ns, name, request, etag, (space, revision, _, token) =>
        {
            var desired = space with { Generation = checked(space.Generation + 1), ModelRevisions = [.. space.ModelRevisions, revision] };
            return resources.PutExactAsync(scope, desired, etag, ifNoneMatch: false, token);
        }, ct);

    private async Task<T> WithCheckedModelAsync<T>(ResourceScopeRef scope, ResourceNamespace ns, string name,
        AdoptStoreModelRequest request, string? etag,
        Func<StoreResource, StoreModelRevision, IReadOnlyList<StoreModelChange>, CancellationToken, Task<T>> complete,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var existing = await GetAsync(scope, ns, name, ct);
        if (etag is null || existing.ETag != etag)
            throw new StoreException("store_revision_conflict", "Refresh the Store before adoption.", 409);
        SchemaManagementService.ValidatePublicationVersion(request.Version);
        return await scopes.WriteAsync(existing.Value, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var space = existing.Value;
            if (!IsUsable(space))
                throw new StoreException("store_unavailable", "The Store is disabled or its allocation is unavailable.", 409);
            if (space.ModelRevisions.Count >= 32 || space.ModelRevisions.Any(revision => revision.Version == request.Version))
                throw new StoreException("store_model_version_unavailable", "The revision version is already retained or retention capacity is exhausted.", 409);
            var previous = space.ModelRevisions.LastOrDefault();
            if (previous is not null && request.ExpectedSchemaHash is null)
                throw new StoreException("store_model_preview_required", "Review the changed schema before adopting it.", 409);
            var handler = formats.SingleOrDefault(format => format.Format == request.Format)
                ?? throw new StoreException("store_model_format_unsupported", "The model format is not supported.");
            var model = await schemaBindings.ResolveAsync("/model", request.Model, new(scope, ns, request.Format), token);
            if (space.Definition.ProfileVersion is { } profile)
            {
                var published = await ProfileManagement.ResolveAsync(profile, new(scope, space.Address), token);
                CheckExpectedModel(published.Snapshot.ExpectedModel, model);
            }
            if (request.ExpectedSchemaHash is not null && request.ExpectedSchemaHash != model.DefinitionHash)
                throw new StoreException("store_model_preview_stale", "Review the model again before adopting it.", 409);
            var sets = handler.EntitySets(model, token);
            if (sets is not { Count: > 0 and <= 32 } || sets.Distinct(StringComparer.Ordinal).Count() != sets.Count)
                throw new StoreException("store_entity_sets_invalid", "Choose a model with bounded unique entity sets.");
            var changes = new List<StoreModelChange>();
            if (previous is not null)
            {
                if (previous.Model.Format != model.Format || previous.Model.Dialect != model.Dialect
                    || !previous.EntitySets.All(set => sets.Contains(set.Name, StringComparer.Ordinal)))
                    throw new StoreException("store_model_incompatible", "Existing entity sets and their model dialect must remain available.", 409);
                changes.AddRange(handler.CompareAdditive(previous, model, token));
            }
            foreach (var set in sets.Where(name => previous is null || !previous.EntitySets.Any(old => old.Name == name)))
                changes.Add(new(set, null, Added: true));
            var values = sets.Select(set => previous?.EntitySets.SingleOrDefault(old => old.Name == set)
                ?? new StoreEntitySet(Guid.NewGuid(), set)).ToArray();
            var revision = new StoreModelRevision(Guid.NewGuid(), request.Version, model, values, clock.GetUtcNow());
            foreach (var set in revision.EntitySets)
                await provider.CheckAsync(new(space, revision, set), new(scope, space.Address), token);

            return await complete(space, revision, changes, token);
        }, ct);
    }

    public async Task<StoredResource<StoreResource>> AdoptProfileAsync(ResourceScopeRef scope, ResourceNamespace ns, string name,
        StoreProfileVersionReference reference, string? etag, CancellationToken ct)
    {
        var existing = await GetAsync(scope, ns, name, ct);
        if (etag is null || existing.ETag != etag)
            throw new StoreException("store_revision_conflict", "Refresh the Store before adoption.", 409);
        return await scopes.WriteAsync(existing.Value, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var store = existing.Value;
            if (!store.Definition.Enabled || store.Definition.ProfileVersion is not { } current
                || store.Status.ProvisioningState != ProvisioningState.Succeeded)
                throw new StoreException("store_profile_adoption_unavailable", "The Store must have an active profile before adoption.", 409);
            var consumer = new StorageResolutionContext(scope, store.Address);
            var previous = (await ProfileManagement.ResolveAsync(current, consumer, token)).Snapshot;
            var next = (await ProfileManagement.ResolveAsync(reference, consumer, token)).Snapshot;
            if (previous.Storage != next.Storage || previous.StoreType != next.StoreType
                || StorageDigests.Schema(next.Options) != store.Provisioning?.ExpectedConfigurationDigest
                || previous.Implementation.DeletionGuarantee > next.Implementation.DeletionGuarantee
                || !previous.Implementation.Operations.All(next.Implementation.Operations.Contains)
                || RequiresEnsure(previous) != RequiresEnsure(next))
                throw new StoreException("store_profile_adoption_incompatible", "Adoption must preserve the allocation and existing guarantees.", 409);
            CheckExpectedModel(next.ExpectedModel, store.ModelRevisions.LastOrDefault()?.Model);
            if (current == reference) return existing;
            return await resources.PutExactAsync(scope, store with
            {
                Definition = store.Definition with { ProfileVersion = reference },
                Generation = checked(store.Generation + 1)
            }, etag, ifNoneMatch: false, token);
        }, ct);
    }

    private StoreProfileManagementService ProfileManagement => profiles
        ?? throw new StoreException("store_profile_unavailable", "Store profiles are unavailable.");

    private static bool RequiresEnsure(StoreProfileSnapshot profile) => profile.Implementation.Operations.Any(requirement =>
        requirement.Profile == "asc.store/1" && requirement.Operation == "store.ensure");

    private static void CheckExpectedModel(SchemaBindingSnapshot? expected, SchemaBindingSnapshot? actual)
    {
        if (expected is not null && (actual is null || expected.DefinitionHash != actual.DefinitionHash
            || expected.Source != actual.Source || expected.SchemaUid != actual.SchemaUid))
            throw new StoreException("store_profile_model_incompatible", "The profile requires an exact model publication.", 409);
    }

    public async Task DeleteAsync(ResourceScopeRef scope, ResourceNamespace ns, string name, string? etag, CancellationToken ct)
    {
        var existing = await GetAsync(scope, ns, name, ct);
        if (etag is null || existing.ETag != etag)
            throw new StoreException("store_revision_conflict", "Refresh the Store before deleting it.", 409);
        if (existing.Value.Provisioning?.RequiresEnsure == true)
            throw new StoreException("store_retirement_required", "A managed Store requires retirement and provider confirmation.", 409);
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
        if (!IsUsable(space) || space.Uid != reference.Uid)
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

    private static bool IsUsable(StoreResource store) => store.Definition.Enabled
        && (store.Provisioning?.RequiresEnsure != true || store.Status.ProvisioningState == ProvisioningState.Succeeded);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex TechnicalName();
}
