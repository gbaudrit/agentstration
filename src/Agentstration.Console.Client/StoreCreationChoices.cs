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

public static class StoreCreationChoices
{
    public static async Task<IReadOnlyList<StoreCreationChoice>> StoreCreationChoicesAsync(this IStoresClient client,
        IReadOnlyList<StorageResource> storages, ResourceScopeRef scope, CancellationToken ct)
    {
        var choices = new List<StoreCreationChoice>();
        foreach (var storage in storages)
        {
            if (!storage.Definition.Enabled || storage.ScopeRef is not { } owner) continue;
            var reference = new StorageRevisionReference(new(owner, storage.Namespace, storage.Kind, storage.Name),
                storage.Uid, storage.Generation, StorageDigests.Binding(storage.Definition));
            var options = await client.ListCompatibleTypesAsync(reference, scope, ct);
            foreach (var option in options)
            {
                var selection = SHA256.HashData(Encoding.UTF8.GetBytes($"{storage.Uid:D}/{option.Type.ContributionId}/{option.Type.Version}/{option.Type.Digest}"));
                choices.Add(new(new(selection.AsSpan(0, 16)), storage.Definition.DisplayName, reference, option));
            }
        }
        return choices;
    }
}
