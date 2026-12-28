using System.Runtime.CompilerServices;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Stores;

public sealed class StoreSystemGraphContributor(IResourceStore resources, IResourceIdentityCatalog identities) : ISystemGraphContributor
{
    public string Family => "stores";
    public SystemGraphContributorCoverage Coverage => new(Family, ["exact-store-profile-and-storage", "store-schema-pins", "producer-bindings"],
        ["provider-locators", "resolution-keys", "store-content"]);

    public async IAsyncEnumerable<SystemGraphContribution> ReadAsync(ResourceScopeRef scope, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var stored in ResourceSystemGraph.ReadAsync<StoreResource>(resources, scope, StoreResourceKinds.Store, ct))
        {
            var value = stored.Value;
            var node = ResourceSystemGraph.Node(value) with { DisplayName = value.Definition.DisplayName };
            var builder = new SystemGraphContributionBuilder(node, identities);
            var storage = value.Definition.Storage;
            await builder.PinAsync(storage.StorageUid, "definition.storage", ct, storage.Generation, address: storage.Storage);
            if (value.Definition.ProfileVersion is { } profile)
                await builder.PinAsync(profile.Uid, "definition.profileVersion", ct, expectedHash: profile.Digest, address: profile.Address);
            foreach (var revision in value.ModelRevisions)
                if (revision.Model is { SchemaUid: { } uid, Source: { } source })
                    await builder.PinAsync(uid, $"modelRevisions[{revision.Uid:D}].schema", ct, version: source.Version,
                        targetField: source.SchemaPath, expectedHash: revision.Model.DefinitionHash, parentHash: revision.Model.ParentDefinitionHash);
            foreach (var collection in value.Definition.Collections)
                if (collection.SchemaSnapshot is { SchemaUid: { } uid, Source: { } source })
                    await builder.PinAsync(uid, $"definition.collections[{collection.Uid:D}].schema", ct, version: source.Version,
                        targetField: source.SchemaPath, expectedHash: collection.SchemaSnapshot.DefinitionHash, parentHash: collection.SchemaSnapshot.ParentDefinitionHash);
            foreach (var producer in value.Producers)
                await builder.PinAsync(producer.Configuration.Producer.Uid, $"producers[{producer.Uid:D}]", ct,
                    producer.Configuration.Producer.Generation, kind: "store-producer", address: producer.Configuration.Producer.Address);
            yield return builder.Build();
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<StoreProfileDefinitionResource>(resources, scope, StoreProfileKinds.Definition, ct))
        {
            var value = stored.Value;
            var node = ResourceSystemGraph.Node(value) with { DisplayName = value.Definition.DisplayName };
            var builder = new SystemGraphContributionBuilder(node, identities);
            var storage = value.Definition.Storage;
            await builder.PinAsync(storage.StorageUid, "definition.storage", ct, storage.Generation, address: storage.Storage);
            yield return builder.Build();
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<StoreProfileVersionResource>(resources, scope, StoreProfileKinds.Version, ct))
        {
            var value = stored.Value;
            var node = ResourceSystemGraph.Node(value, state: "publication", publication: value.Version, hash: value.Digest)
                with
            { DisplayName = $"{value.Definition.Name} · {value.Version}" };
            var builder = new SystemGraphContributionBuilder(node, identities);
            builder.PublicationOf(value.DefinitionUid);
            var storage = value.Snapshot.Storage;
            await builder.PinAsync(storage.StorageUid, "snapshot.storage", ct, storage.Generation, address: storage.Storage);
            var type = value.Snapshot.Implementation.StorageType;
            await builder.PinAsync(type.TypeUid, "snapshot.implementation.storageType", ct, version: type.Version, expectedHash: type.ContractDigest);
            yield return builder.Build();
        }
    }
}
