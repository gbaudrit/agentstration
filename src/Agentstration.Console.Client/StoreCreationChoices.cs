using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Web.Console;

public sealed record StoreCreationChoice(Guid Id, string StorageName, StorageRevisionReference Storage, StoreProfileTypeOption Type)
{
    public StoreProfileProperties Profile(string displayName) =>
        new(displayName, Storage, Type.Type, JsonSerializer.SerializeToElement(new { }), Type.Operations);
}

public sealed record StoreCreationCatalog(IReadOnlyList<StoreCreationChoice> Choices, bool HasUnavailableStorage);

public static class StoreCreationChoices
{
    public static async Task<StoreCreationCatalog> StoreCreationChoicesAsync(this IStoresClient client,
        IReadOnlyList<StorageResource> storages, ResourceScopeRef scope, CancellationToken ct)
    {
        var choices = new List<StoreCreationChoice>();
        var unavailable = false;
        foreach (var storage in storages)
        {
            if (!storage.Definition.Enabled || storage.ScopeRef is not { } owner) continue;
            if (storage.ObservedState is { Availability: not StorageAvailability.Ready })
            {
                unavailable = true;
                continue;
            }
            var reference = new StorageRevisionReference(new(owner, storage.Namespace, storage.Kind, storage.Name),
                storage.Uid, storage.Generation, StorageDigests.Binding(storage.Definition));
            IReadOnlyList<StoreProfileTypeOption> options;
            try { options = await client.ListCompatibleTypesAsync(reference, scope, ct); }
            catch (AgentstrationApiException exception) when (IsUnavailable(exception))
            {
                unavailable = true;
                continue;
            }
            foreach (var option in options)
            {
                var selection = SHA256.HashData(Encoding.UTF8.GetBytes($"{storage.Uid:D}/{option.Type.ContributionId}/{option.Type.Version}/{option.Type.Digest}"));
                choices.Add(new(new(selection.AsSpan(0, 16)), storage.Definition.DisplayName, reference, option));
            }
        }
        return new(choices, unavailable);
    }

    private static bool IsUnavailable(AgentstrationApiException exception) =>
        (exception.StatusCode, exception.ProblemCode ?? exception.ProblemTitle) is
            (HttpStatusCode.NotFound, "storage_not_found")
            or (HttpStatusCode.Conflict, "storage_revision_stale" or "storage_disabled" or "storage_type_stale"
                or "storage_type_unavailable" or "storage_provider_unavailable" or "storage_service_stale" or "storage_service_unavailable"
                or "storage_exports_stale" or "storage_export_stale" or "store_profile_storage_stale" or "store_profile_provider_stale");
}
