using System.Text.Json;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Infrastructure.Packs;

internal sealed class KnowledgePackResourceHandler(KnowledgeDefinitionService knowledge, IResourceStore resources,
    IResourceScopeOperations scopes) : IPackResourceHandler
{
    public string Kind => KnowledgeKinds.Knowledge;
    public int InstallOrder => 34;

    public Task ValidateAsync(PackResourceDocument resource, IReadOnlyList<PackResourceDocument> allResources, CancellationToken ct)
    {
        var declaration = Read(resource);
        KnowledgeDefinitionService.ValidateDefinition(declaration.Definition);
        if (declaration.Publication is { } version)
            SchemaManagementService.ValidatePublicationVersion(version);
        return Task.CompletedTask;
    }

    public async Task<bool> ExistsAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        await resources.GetExactAsync<KnowledgeResource>(Address(ns, name), ct) is not null;

    public Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace ns,
        string version, CancellationToken ct) => SaveAsync(resource, ns, null, ct);

    public Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack,
        string version, CancellationToken ct) => SaveAsync(resource, current.Namespace, current.VersionToken, ct);

    public async Task<string?> GetVersionTokenAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        (await resources.GetExactAsync<KnowledgeResource>(Address(ns, name), ct))?.ETag;

    public async Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken ct)
    {
        // Definitions retain the stable owner and unit identities of publications and local bindings.
        if (await ExistsAsync(resource.Namespace, resource.Name, ct))
            throw new InvalidOperationException("knowledge_definition_retained");
    }

    private async Task<ManagedPackResource> SaveAsync(PackResourceDocument resource, ResourceNamespace ns,
        string? etag, CancellationToken ct)
    {
        var declaration = Read(resource);
        var address = Address(ns, resource.Name);
        if (etag is not null && declaration.Publication is { } requested)
            await ValidateRetainedPublicationAsync(address, requested, declaration.Definition, ct);
        var saved = etag is null
            ? await knowledge.CreateAsync(new(resource.Name, declaration.Definition, address.ScopeRef, ns), ct)
            : await knowledge.UpdateAsync(address, declaration.Definition, etag, ct);
        if (declaration.Publication is { } version)
            await knowledge.PublishAsync(address, version, saved.ETag, ct);
        return new() { Name = resource.Name, Namespace = ns, Kind = Kind, Path = resource.Path, VersionToken = saved.ETag };
    }

    private async Task ValidateRetainedPublicationAsync(ScopedResourceAddress address, string version,
        KnowledgeDefinition desired, CancellationToken ct)
    {
        try
        {
            var retained = (await knowledge.GetVersionAsync(address, version, ct)).Value;
            var published = new KnowledgeDefinition(retained.DisplayName, retained.Units.Select(unit => unit.Definition).ToArray(),
                retained.Description);
            if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(published), JsonSerializer.SerializeToElement(desired)))
                throw new ResourceConcurrencyException("This Knowledge version already has another publication.");
        }
        catch (KnowledgeProjectionException exception) when (exception.Code == "knowledge_version_unavailable") { }
    }

    private ScopedResourceAddress Address(ResourceNamespace ns, string name) =>
        new(scopes.DefaultScopeRef(Kind), ns, Kind, name);

    private static Declaration Read(PackResourceDocument resource) =>
        resource.Manifest.Deserialize<Declaration>(JsonSerializerOptions.Web)
        ?? throw new PackValidationException("pack_knowledge_invalid", "The Pack Knowledge declaration is invalid.");

    internal sealed record Declaration(KnowledgeDefinition Definition, string? Publication = null);
}
