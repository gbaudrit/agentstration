using System.Text.Json;
using Agentstration.DataSpaces;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Packs;

/// <summary>Installs the same portable, frozen definition supported by Bootstrap.</summary>
internal sealed class DataMaterializationPackResourceHandler(DataMaterializationService service, IResourceScopeOperations scopes,
    IResourceStore resources) : IPackResourceHandler
{
    public string Kind => DataMaterializationKinds.DataMaterialization;
    public int InstallOrder => 51;
    private ResourceScopeRef Scope => scopes.DefaultScopeRef(Kind);

    public async Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken ct)
    {
        var manifest = Parse(resource);
        var definition = manifest.Definition;
        await service.PreviewEffectiveAsync(definition.Effective!, Scope, manifest.Metadata.Namespace, null, ct);
    }

    public async Task<bool> ExistsAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        await service.FindAsync(Scope, ns, name, ct) is not null;

    public Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace ns,
        string packVersion, CancellationToken ct) => SaveAsync(resource, ns, null, ct);

    public Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack,
        string packVersion, CancellationToken ct) => SaveAsync(resource, current.Namespace, current.VersionToken, ct);

    public async Task<string?> GetVersionTokenAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        (await service.FindAsync(Scope, ns, name, ct))?.ETag;

    public async Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken ct)
    {
        // Published versions can be pinned in another scope or in a protected Tool relay.
        // Keep their identities and snapshots when removing a Pack with retained resources.
        if (await service.FindAsync(Scope, resource.Namespace, resource.Name, ct) is { Value.Versions.Count: > 0 })
            throw new InvalidOperationException("data_materialization_publication_retained");
        await resources.DeleteExactAsync(new(Scope, resource.Namespace, Kind, resource.Name), resource.VersionToken, ct);
    }

    private async Task<ManagedPackResource> SaveAsync(PackResourceDocument resource, ResourceNamespace ns, string? etag, CancellationToken ct)
    {
        var definition = Parse(resource).Definition;
        var reference = await service.PublishEffectiveAsync(resource.Name, definition.DisplayName, definition.Version, definition.Effective!,
            Scope, ns, etag, null, ct);
        var saved = await service.FindAsync(reference.Address.ScopeRef, ns, resource.Name, ct)
            ?? throw new InvalidOperationException("data_materialization_unavailable");
        return new() { Name = resource.Name, Namespace = ns, Kind = Kind, Path = resource.Path, VersionToken = saved.ETag };
    }

    private static Envelope Parse(PackResourceDocument resource)
    {
        var value = resource.Manifest.Deserialize<Envelope>(JsonSerializerOptions.Web);
        return value is { Definition: { Draft: null, Effective: not null } } ? value
            : throw new InvalidOperationException("pack_materialization_effective_definition_required");
    }

    private sealed record Envelope(ResourceMetadata Metadata, DataMaterializationBootstrapResourceHandler.Declaration Definition);
}
