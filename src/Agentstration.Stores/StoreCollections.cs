using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Stores;

public sealed partial class StoreService
{
    public async Task<StoreCollectionTarget> ResolveCollectionAsync(StoreDocumentCollectionReference reference,
        StorageResolutionContext consumer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var address = reference.Store;
        if (reference.StoreUid == Guid.Empty || reference.CollectionUid == Guid.Empty || address.Kind != StoreResourceKinds.Store)
            throw new StoreException("store_collection_reference_invalid", "An exact Store and collection are required.");
        var store = (await GetAsync(address.ScopeRef, address.Namespace, address.Name, ct)).Value;
        var decision = await access.EvaluateAsync(new(store.Uid, address.ScopeRef, address.Namespace,
            StoreResourceKinds.Store, store.Generation), consumer.ConsumerScopeRef, ResourceAccessAction.Use, ct);
        if (store.Uid != reference.StoreUid || !store.Definition.Enabled || !decision.Allowed)
            throw new StoreException("store_use_denied", "The exact Store is unavailable to the current scope.", 403);
        var collection = store.Definition.Collections.SingleOrDefault(value => value.Uid == reference.CollectionUid && value.Enabled)
            ?? throw new StoreException("store_collection_unavailable", "The exact Store collection is unavailable.", 403);
        return new(store, collection);
    }

    public async Task<StoredResource<StoreResource>> ReplaceCollectionsAsync(ResourceScopeRef scope, ResourceNamespace ns,
        string name, IReadOnlyList<StoreDocumentCollection> collections, string? etag, CancellationToken ct)
    {
        var existing = await GetAsync(scope, ns, name, ct);
        if (etag is null || existing.ETag != etag)
            throw new StoreException("store_revision_conflict", "Refresh the Store before changing its collections.", 409);
        var store = existing.Value;
        return await scopes.WriteAsync(store, scope, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var storage = await storages.ResolveAsync(store.Definition.Storage, new(scope, store.Address), token);
            var prepared = await PrepareCollectionsAsync(store, storage, collections, token);
            return await resources.PutExactAsync(scope, store with
            {
                Definition = store.Definition with { Collections = prepared },
                Generation = checked(store.Generation + 1)
            }, etag, ifNoneMatch: false, token);
        }, ct);
    }

    private async Task<IReadOnlyList<StoreDocumentCollection>> PrepareCollectionsAsync(StoreResource store,
        ProtectedStorageContext storage, IReadOnlyList<StoreDocumentCollection> collections, CancellationToken ct)
    {
        if (collections is { Count: 0 }) return [];
        if (collections is not { Count: <= 32 } || storage.Documents is not { } supported
            || collections.Any(collection => collection is null)
            || collections.Select(collection => collection.Name).Distinct(StringComparer.Ordinal).Count() != collections.Count
            || collections.Where(collection => collection.Uid != Guid.Empty)
                .GroupBy(collection => collection.Uid).Any(group => group.Count() > 1))
            throw new StoreException("store_collections_invalid", "Collections require a document-capable provider and unique identities.");
        var validator = collectionSchemas
            ?? throw new StoreException("store_collection_schema_unavailable", "The document schema validator is unavailable.");
        var prepared = new List<StoreDocumentCollection>(collections.Count);
        foreach (var collection in collections)
        {
            var prior = collection.Uid == Guid.Empty ? null : store.Definition.Collections.SingleOrDefault(value => value.Uid == collection.Uid);
            var policy = collection.Policy;
            if (collection.Uid != Guid.Empty && prior is null || collection.Name is not { Length: > 0 and <= 128 }
                || !TechnicalName().IsMatch(collection.Name) || string.IsNullOrWhiteSpace(collection.DisplayName)
                || collection.DisplayName.Length > 200 || policy is null || policy.MaximumPageSize is < 1 or int.MaxValue
                || policy.MaximumDocumentBytes < 1 || policy.MaximumResultBytes < policy.MaximumDocumentBytes
                || policy.MaximumResultBytes >= Array.MaxLength || policy.QueryProfiles is not { Count: <= 8 }
                || policy.Query && policy.QueryProfiles.Count == 0
                || policy.QueryProfiles.Any(id => !supported.QueryProfiles.Any(profile => profile.Id == id)))
                throw new StoreException("store_collection_invalid", "The collection has an invalid identity, policy or query profile.");
            var next = collection with { Uid = prior?.Uid ?? Guid.NewGuid(), SchemaSnapshot = null };
            if (collection.SchemaBinding is { } binding)
            {
                var previous = prior?.SchemaSnapshot;
                var unchanged = previous is not null && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(binding),
                    JsonSerializer.SerializeToElement(prior?.SchemaBinding));
                var schema = unchanged ? previous! : await schemaBindings.ResolveAsync($"/collections/{prepared.Count}/schema",
                    binding, new(store.ScopeRef!.Value, store.Namespace, SchemaFormatIds.JsonSchema), ct);
                if (schema.Dialect is { } dialect && dialect != BuiltinJsonSchemaFormatHandler.Draft202012)
                    throw new StoreException("store_collection_schema_incompatible", "The document dialect is unsupported.");
                next = next with { SchemaSnapshot = schema, Schema = JsonSchemaSelection.Select(schema.Content) };
            }
            validator.Validate(next, prepared.Count);
            prepared.Add(next);
        }
        return prepared;
    }
}
