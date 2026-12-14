using System.Text.Json;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Packs;

internal sealed class ProjectionPackResourceHandler(ProjectionManagementService projections, IResourceStore resources,
    IResourceScopeOperations scopes) : IPackResourceHandler
{
    public string Kind => ProjectionKinds.Projection;
    public int InstallOrder => 54;

    public Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken ct)
    {
        _ = Read(resource);
        return Task.CompletedTask;
    }

    public async Task<bool> ExistsAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        await resources.GetExactAsync<ProjectionResource>(Address(ns, name), ct) is not null;

    public Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace ns,
        string version, CancellationToken ct) => SaveAsync(resource, ns, null, ct);

    public Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack,
        string version, CancellationToken ct) => SaveAsync(resource, current.Namespace, current.VersionToken, ct);

    public async Task<string?> GetVersionTokenAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        (await resources.GetExactAsync<ProjectionResource>(Address(ns, name), ct))?.ETag;

    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken ct) =>
        resources.DeleteExactAsync(Address(resource.Namespace, resource.Name), resource.VersionToken, ct);

    private async Task<ManagedPackResource> SaveAsync(PackResourceDocument resource, ResourceNamespace ns, string? etag, CancellationToken ct)
    {
        var address = Address(ns, resource.Name);
        var definition = Read(resource);
        var saved = etag is null
            ? await projections.CreateAsync(new(resource.Name, definition, address.ScopeRef, ns), ct)
            : await projections.UpdateAsync(address, definition, etag, ct);
        return new() { Name = resource.Name, Namespace = ns, Kind = Kind, Path = resource.Path, VersionToken = saved.ETag };
    }

    internal static bool IsPortable(ProjectionDefinition definition) =>
        definition is { Output: null, StructuredOutput: null, Orchestration: null, Transformations.Count: 0, Compositions.Count: 0 }
        && definition.DataSources.All(source => source is { AcquisitionTarget: null, Transformations.Count: 0 });

    private static ProjectionDefinition Read(PackResourceDocument resource)
    {
        if (resource.Manifest.TryGetProperty("definition", out var raw)
            && raw.Deserialize<ProjectionDefinition>(JsonSerializerOptions.Web) is { } definition && IsPortable(definition))
            return definition;
        throw new PackValidationException("pack_projection_invalid", "Choose a portable direct-result Projection with named source and Flow dependencies.");
    }

    private ScopedResourceAddress Address(ResourceNamespace ns, string name) => new(scopes.DefaultScopeRef(Kind), ns, Kind, name);
}
