using System.Text.Json;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class KnowledgeDefinitionBootstrapResourceHandler(KnowledgeDefinitionService definitions,
    IResourceStore resources) : IBootstrapResourceHandler
{
    public string Kind => KnowledgeKinds.Knowledge;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        var declaration = Parse(resource);
        var address = Address(operation, resource.Metadata);
        var existing = await resources.GetExactAsync<KnowledgeResource>(address, ct);
        var disposition = await CheckAsync(address, declaration, existing?.Value, ct);
        if (disposition == BootstrapResourceDisposition.Conflict) return new(disposition);
        if (disposition == BootstrapResourceDisposition.Skip)
        {
            planning.Register(Kind, resource.Metadata.Name, resource.Metadata.Namespace.Value, resource);
            return new(BootstrapResourceDisposition.Skip);
        }
        return WorkspaceBootstrapResource.Created(planning, Kind, resource.Metadata.Name, resource.Metadata.Namespace, resource);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var declaration = Parse(resource);
        var address = Address(operation, resource.Metadata);
        var existing = await resources.GetExactAsync<KnowledgeResource>(address, ct);
        var disposition = await CheckAsync(address, declaration, existing?.Value, ct);
        if (disposition == BootstrapResourceDisposition.Conflict) return BootstrapResourceApplyResult.Conflict;
        if (disposition == BootstrapResourceDisposition.Skip) return BootstrapResourceApplyResult.Skipped;
        var saved = existing ?? await definitions.CreateAsync(new(address.Name, declaration.Content, address.ScopeRef, address.Namespace), ct);
        if (declaration.Publish is { } version)
            await definitions.PublishAsync(address, version, saved.ETag, ct);
        return BootstrapResourceApplyResult.Created;
    }

    private async Task<BootstrapResourceDisposition> CheckAsync(ScopedResourceAddress address, Declaration declaration,
        KnowledgeResource? existing, CancellationToken ct)
    {
        if (existing is not null && !Same(existing.Definition, declaration.Content))
        {
            // Reapplying an exact published release must not roll back a later published draft or accept local drift.
            if (declaration.Publish is not { } requested || declaration.Content.Manifest is null ||
                existing.Definition is not { Enabled: true, Manifest: not null })
                return BootstrapResourceDisposition.Conflict;
            var retained = await definitions.ListVersionsAsync(address, 0, int.MaxValue, ct);
            return retained.Any(item => item.Version == requested &&
                    KnowledgeDefinitionService.MatchesDefinition(item, declaration.Content)) &&
                retained.Any(item => item.Version != requested &&
                    KnowledgeDefinitionService.MatchesDefinition(item, existing.Definition))
                ? BootstrapResourceDisposition.Skip : BootstrapResourceDisposition.Conflict;
        }
        var published = declaration.Publish is { } version
            ? await definitions.ValidatePublicationAsync(address, version, declaration.Content, ct)
            : existing is not null;
        return published ? BootstrapResourceDisposition.Skip : BootstrapResourceDisposition.Create;
    }

    private static ScopedResourceAddress Address(BootstrapResourceOperationContext operation, ResourceMetadata metadata) =>
        new(DataSourceProfileBootstrapResourceHandler.TargetScope(operation), metadata.Namespace, KnowledgeKinds.Knowledge, metadata.Name);

    private static Declaration Parse(BootstrapResourceDocument resource)
    {
        var declaration = ResourceManifestSerializer.FromJson<Declaration>(resource.Definition.GetRawText());
        KnowledgeDefinitionService.ValidateDefinition(declaration.Content);
        if (declaration.Publish is { } version)
        {
            if (!declaration.Content.Enabled) throw new InvalidOperationException("bootstrap_knowledge_definition_disabled");
            SchemaManagementService.ValidatePublicationVersion(version);
        }
        return declaration;
    }

    private static bool Same(KnowledgeDefinition first, KnowledgeDefinition second) =>
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(first), JsonSerializer.SerializeToElement(second));

    internal sealed record Declaration(KnowledgeDefinition Content, string? Publish = null);
}
