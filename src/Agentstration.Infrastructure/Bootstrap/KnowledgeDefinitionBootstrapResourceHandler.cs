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
        if (existing is not null && !Same(existing.Value.Definition, declaration.Content))
            return new(BootstrapResourceDisposition.Conflict);
        if (existing is not null && await PublishedAsync(address, declaration, ct))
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
        if (existing is not null && !Same(existing.Value.Definition, declaration.Content))
            return BootstrapResourceApplyResult.Conflict;
        if (existing is not null && await PublishedAsync(address, declaration, ct))
            return BootstrapResourceApplyResult.Skipped;
        var saved = existing ?? await definitions.CreateAsync(new(address.Name, declaration.Content, address.ScopeRef, address.Namespace), ct);
        if (declaration.Publish is { } version)
            await definitions.PublishAsync(address, version, saved.ETag, ct);
        return BootstrapResourceApplyResult.Created;
    }

    private async Task<bool> PublishedAsync(ScopedResourceAddress address, Declaration declaration, CancellationToken ct)
    {
        if (declaration.Publish is not { } version) return true;
        try
        {
            var read = (await definitions.GetVersionAsync(address, version, ct)).Value;
            if (!Same(new(read.DisplayName, read.Units.Select(unit => unit.Definition).ToArray(), read.Description), declaration.Content))
                throw new ResourceConcurrencyException("This Knowledge version already has another publication.");
            return true;
        }
        catch (KnowledgeProjectionException exception) when (exception.Code == "knowledge_version_unavailable") { return false; }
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
