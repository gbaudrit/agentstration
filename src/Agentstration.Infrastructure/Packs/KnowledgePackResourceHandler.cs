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

    public async Task ValidateAsync(PackResourceDocument resource, PackResourcePlan plan, CancellationToken ct)
    {
        var declaration = Read(resource);
        KnowledgeDefinitionService.ValidateDefinition(declaration.Definition);
        if (declaration.Publication is { } version)
        {
            if (!declaration.Definition.Enabled)
                throw new PackValidationException("knowledge_definition_disabled", "A disabled Knowledge definition cannot be published.");
            SchemaManagementService.ValidatePublicationVersion(version);
            if (plan.Managed && await ExistsAsync(plan.Namespace, resource.Name, ct))
                await ValidateRetainedPublicationAsync(Address(plan.Namespace, resource.Name), version, declaration.Definition, ct);
        }
    }

    public async Task<bool> ExistsAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        await resources.GetExactAsync<KnowledgeResource>(Address(ns, name), ct) is not null;

    public Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace ns,
        string version, CancellationToken ct) => SaveAsync(resource, ns, null, ct);

    public Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack,
        string version, CancellationToken ct) => SaveAsync(resource, current.Namespace, current.VersionToken, ct);

    public async Task<string?> GetVersionTokenAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        (await resources.GetExactAsync<KnowledgeResource>(Address(ns, name), ct))?.ETag;

    public async Task ValidateRemovalAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken ct)
    {
        var address = Address(resource.Namespace, resource.Name);
        var existing = await resources.GetExactAsync<KnowledgeResource>(address, ct);
        if (existing is null) return;
        const int pageSize = 100;
        for (var skip = 0; ; skip += pageSize)
        {
            var page = await resources.ListExactAsync<KnowledgeVersionResource>(address.ScopeRef, KnowledgeKinds.Version, skip, pageSize, ct);
            if (page.Any(version => version.Value.KnowledgeUid == existing.Value.Uid))
                throw new PackValidationException("knowledge_definition_retained", "Published versions must retain their definition.");
            if (page.Count < pageSize) return;
        }
    }

    public async Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken ct)
    {
        await ValidateRemovalAsync(resource, options, ct);
        await resources.DeleteExactAsync(Address(resource.Namespace, resource.Name), resource.VersionToken, ct);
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
        return new() { Name = resource.Name, Namespace = ns, Kind = Kind, Path = resource.Path, VersionToken = saved.ETag };
    }

    public async Task PublishAsync(PackResourceDocument resource, ManagedPackResource saved, CancellationToken ct)
    {
        if (Read(resource).Publication is { } version)
            await knowledge.PublishAsync(Address(saved.Namespace, saved.Name), version, saved.VersionToken, ct);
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
        ResourceManifestSerializer.FromJson<Declaration>(resource.Manifest.GetRawText());

    internal sealed record Declaration(KnowledgeDefinition Definition, string? Publication = null);
}
