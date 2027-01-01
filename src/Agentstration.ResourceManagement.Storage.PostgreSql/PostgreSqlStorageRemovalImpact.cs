using System.Text.Json;
using Agentstration.Artifacts.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

public sealed partial class PostgreSqlResourceStore : IPackDefinitionRemovalImpactStore
{
    private static readonly PackDefinitionRemovalImpact UnknownStorageRemovalImpact = new(false, false, []);
    private static readonly PackDefinitionRemovalImpact UnusedStorageRemovalImpact = new(true, false, []);
    private static readonly PackDefinitionRemovalImpact UsedStorageRemovalImpact = new(true, true, []);

    public async Task<PackDefinitionRemovalImpact> ReadDefinitionRemovalImpactAsync(ResourceIdentitySnapshot target,
        CancellationToken cancellationToken)
    {
        if (target.ScopeRef.Kind != ResourceScopeKind.Workspace || target.Version is not null
            || target.Kind is not (StorageResourceKinds.Storage or StoreProfileKinds.Definition))
            return UnknownStorageRemovalImpact;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var scope = await RequireScopeAsync(context, target.ScopeRef, cancellationToken);
        await EnsureCanReadInventoryAsync(context, scope, cancellationToken);
        var definition = await context.Documents.AsNoTracking().SingleOrDefaultAsync(row => row.ScopeId == scope.Id
            && row.Kind == target.Kind && row.Uid == target.Uid && row.ETag == target.ETag
            && row.Namespace == target.Namespace.Value && row.Name == target.Name, cancellationToken);
        return definition is null ? UnknownStorageRemovalImpact
            : await InspectStorageRemovalAsync(context, scope.Id, definition, target, cancellationToken);
    }

    private static async Task<PackDefinitionRemovalImpact> InspectStorageRemovalAsync(ResourceManagementDbContext context, long scopeId,
        ControlPlaneDocument definition, ResourceIdentitySnapshot target, CancellationToken cancellationToken)
    {
        if (target.Kind == StoreProfileKinds.Definition)
        {
            var profile = DeserializeValue<StoreProfileDefinitionResource>(definition);
            if (profile.Generation != target.Generation) return UnknownStorageRemovalImpact;
            var publications = context.Documents.AsNoTracking().Where(row => row.ScopeId == scopeId && row.Kind == StoreProfileKinds.Version)
                .AsAsyncEnumerable();
            var address = new ScopedResourceAddress(target.ScopeRef, target.Namespace, target.Kind, target.Name);
            await foreach (var row in publications.WithCancellation(cancellationToken))
            {
                var publication = DeserializeValue<StoreProfileVersionResource>(row);
                if (publication.DefinitionUid == target.Uid || publication.Definition == address) return UsedStorageRemovalImpact;
            }
            return UnusedStorageRemovalImpact;
        }

        var storage = DeserializeValue<StorageResource>(definition);
        if (storage.Generation != target.Generation || !await IsNonContentLocalStorageAsync(context, storage, cancellationToken))
            return UnknownStorageRemovalImpact;

        var consumers = new List<ResourceIdentitySnapshot>();
        var targetAddress = new ScopedResourceAddress(target.ScopeRef, target.Namespace, target.Kind, target.Name);
        var targetUid = target.Uid.ToString("D");
        // Storage pins are serialized as exact revisions throughout the Control Plane. The durable Artifact
        // catalogue can also hold one in an encoded reference. Scan the native rows of this exact Workspace.
        var candidates = context.Documents.AsNoTracking().Where(row => row.ScopeId == scopeId && row.Uid != target.Uid
            && (row.Kind == ArtifactResourceKinds.FlowRunArtifact || row.Payload.Contains(targetUid)
                || row.Payload.Contains(target.Name))).AsAsyncEnumerable();
        await foreach (var row in candidates.WithCancellation(cancellationToken))
        {
            if (row.Kind == ArtifactResourceKinds.FlowRunArtifact)
            {
                try
                {
                    if (ArtifactStoragePin(DeserializeValue<FlowRunArtifactResource>(row)) is { } pin && Matches(pin))
                        return UsedStorageRemovalImpact;
                }
                catch (Exception error) when (error is ArtifactValidationException or JsonException or FormatException or InvalidOperationException)
                {
                    return UnknownStorageRemovalImpact;
                }
            }

            using var payload = JsonDocument.Parse(row.Payload);
            if (!HasStoragePin(payload.RootElement, targetAddress, target.Uid)) continue;
            if (row.Kind != StoreProfileKinds.Definition) return UsedStorageRemovalImpact;
            var profile = DeserializeValue<StoreProfileDefinitionResource>(row);
            if (!Matches(profile.Definition.Storage) || profile.ScopeRef != target.ScopeRef || profile.Generation < 1
                || consumers.Count == 512)
                return UnknownStorageRemovalImpact;
            consumers.Add(new ResourceIdentitySnapshot(row.Uid, target.ScopeRef, profile.Namespace, row.Kind, row.Name,
                profile.Generation, null, row.ETag));
        }
        return new(true, false, consumers.OrderBy(resource => resource.Namespace.Value, StringComparer.Ordinal)
            .ThenBy(resource => resource.Name, StringComparer.Ordinal).ToArray());

        bool Matches(StorageRevisionReference pin) => pin.StorageUid == target.Uid || pin.Storage == targetAddress;
    }

    private static async Task<bool> IsNonContentLocalStorageAsync(ResourceManagementDbContext context, StorageResource storage,
        CancellationToken cancellationToken)
    {
        var definition = storage.Definition;
        var pin = definition.Type;
        // A technical configuration or envelope change raises Generation. Restrict proof to the original
        // revision of the built-in filesystem type with every content operation denied.
        if (storage.Generation != 1 || !definition.Enabled || definition.ConnectedService is not null || definition.ConnectedServiceType is not null
            || definition.Bindings.Count != 0 || definition.Configuration.ValueKind != JsonValueKind.Object
            || definition.Configuration.EnumerateObject().Any()
            || pin.Type.ScopeRef != ResourceScopeRef.Instance || pin.Type.Namespace != ResourceNamespace.Default
            || pin.Type.Name != "local" || pin.Version != "1.0.0" || definition.Envelope.ValueKind != JsonValueKind.Object
            || definition.Envelope.Deserialize<StorageContentPolicy>(JsonOptions) is not { List: false, Stat: false, Read: false, Write: false })
            return false;
        var instance = await RequireScopeAsync(context, ResourceScopeRef.Instance, cancellationToken);
        var type = await context.Documents.AsNoTracking().SingleOrDefaultAsync(row => row.ScopeId == instance.Id
            && row.Kind == StorageResourceKinds.StorageType && row.Uid == pin.TypeUid && row.Name == "local"
            && row.Namespace == ResourceNamespace.Default.Value, cancellationToken);
        return type is not null && DeserializeValue<StorageTypeResource>(type) is { } resource
            && resource.Governance.ManagedBy is { Kind: ResourceManagementAuthorityKind.Core, Reference: "storage.local" }
            && resource.Definition.Versions.SingleOrDefault(version => version.Version == pin.Version) is
                { Contribution: null, Asc: null, Documents: null } version
            && version.SchemaDigest == pin.SchemaDigest && version.ContractDigest == pin.ContractDigest;
    }

    private static StorageRevisionReference? ArtifactStoragePin(FlowRunArtifactResource artifact)
    {
        if (artifact.Receipt.Materialization is { } saved) return saved.Target.Storage;
        var reference = artifact.Receipt.OpaqueReference;
        if (ArtifactStorageReferences.Parse(reference) is { } materialization) return materialization.Target.Storage;
        const string legacy = "storage-v1.";
        if (!reference.StartsWith(legacy, StringComparison.Ordinal)) return null;
        if (reference.Length > 8192) throw new FormatException("Invalid legacy Artifact reference.");
        using var decoded = JsonDocument.Parse(Convert.FromBase64String(reference[legacy.Length..]));
        return decoded.RootElement.ValueKind == JsonValueKind.Object
            && decoded.RootElement.TryGetProperty("storage", out var pin)
            ? pin.Deserialize<StorageRevisionReference>(JsonOptions)
            : throw new FormatException("Invalid legacy Artifact reference.");
    }

    private static bool HasStoragePin(JsonElement value, ScopedResourceAddress address, Guid uid)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Any(item => HasStoragePin(item, address, uid));
        if (value.ValueKind != JsonValueKind.Object) return false;
        if (value.TryGetProperty("storageUid", out var pin) && pin.ValueKind == JsonValueKind.String
            && value.TryGetProperty("storage", out var storage) && storage.ValueKind == JsonValueKind.Object
            && (pin.TryGetGuid(out var recorded) && recorded == uid || AddressMatches(storage)))
            return true;
        return value.EnumerateObject().Any(item => HasStoragePin(item.Value, address, uid));

        bool AddressMatches(JsonElement storage) => TextEquals(storage, "kind", address.Kind)
            && TextEquals(storage, "name", address.Name) && TextEquals(storage, "namespace", address.Namespace.Value)
            && TextEquals(storage, "scopeRef", address.ScopeRef.Value);
    }

    private static bool TextEquals(JsonElement value, string name, string expected) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String && property.ValueEquals(expected);
}
